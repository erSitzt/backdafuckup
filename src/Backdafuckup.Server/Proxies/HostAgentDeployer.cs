using System.Net.Sockets;
using System.Text.Json;
using Backdafuckup.Core.HyperV;
using Backdafuckup.Core.Operations;
using Backdafuckup.Core.Proxies;
using Backdafuckup.Proxy;
using Backdafuckup.Proxy.Windows;
using Backdafuckup.Server.Agents;
using Backdafuckup.Server.Data;
using Backdafuckup.Smb;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Backdafuckup.Server.Proxies;

/// <summary>
/// Installs the proxy agent on a Hyper-V host over SMB 445 with a Windows administrator account, so nothing is run on
/// the host by hand. The host gets a proxy (named after it; an offline one of that name gets a new install token), the
/// program goes to C$\Program Files\backdafuckup Proxy, the install token to C$\ProgramData\backdafuckup-proxy\enroll.json,
/// and the service backdafuckup-proxy (Local System, automatic) starts. The service spends the token, protects its
/// folder and connects; as a host agent it leaves the SAN policy alone. A host with the agent connected is left as it is.
/// </summary>
public sealed class HostAgentDeployer(
    IDbContextFactory<AppDbContext> dbFactory,
    CredentialProtector protector,
    ProxyAgents proxies,
    ProxyPackage package,
    AgentSettingsStore settings,
    IRemoteWindowsConnector connector,
    IOptions<AgentOptions> options,
    TimeProvider time)
{
    public const string ProgramFolder = @"Program Files\backdafuckup Proxy";

    public const string DataFolder = @"ProgramData\backdafuckup-proxy";

    /// <summary>How long the installed agent has to connect with the Hyper-V capability.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>
    /// A connected host agent that answers for <paramref name="address"/> (the host, or a node of the cluster it names), if
    /// any. An IP address matches the one agent that reports it or connects from it (none when several share it, such as
    /// the gateway address of a NAT switch on every node).
    /// </summary>
    public HyperVHostAgent? Connected(string address)
    {
        var hosts = proxies.Hosts();
        if (hosts.FirstOrDefault(h => h.Host.Answers(address)) is { } named)
        {
            return named;
        }

        if (!System.Net.IPAddress.TryParse(address.Trim(), out var ip))
        {
            return null;
        }

        var text = ip.ToString();
        var owners = proxies.Connected().Where(p => (p.Addresses ?? []).Contains(text) || p.RemoteAddress == text).Select(p => p.Id).ToHashSet();
        return owners.Count == 1 ? hosts.FirstOrDefault(h => owners.Contains(h.ProxyId)) : null;
    }

    /// <summary>The nodes of <paramref name="agent"/>'s cluster that have no host agent connected, by DNS name (node plus the cluster's domain).</summary>
    public IReadOnlyList<string> NodesWithoutAgent(HyperVHostAgent agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        if (agent.Host.Cluster is not { } cluster)
        {
            return [];
        }

        var connected = proxies.Hosts().Select(h => h.Host.ComputerName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var domain = Domain(cluster.Fqdn) ?? Domain(agent.Host.Fqdn);
        return [.. cluster.Nodes.Where(n => !connected.Contains(n)).Select(n => domain is null ? n : $"{n}.{domain}")];
    }

    /// <summary>
    /// Installs (or repairs) the agent on <paramref name="host"/> and waits until it is connected as a host agent; throws
    /// with a description naming host and port when that fails.
    /// </summary>
    public async Task<HyperVHostAgent> InstallAsync(string host, Guid credentialId, IOperationLog log, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ArgumentNullException.ThrowIfNull(log);
        host = host.Trim();
        if (Connected(host) is { } present)
        {
            log.Info($"{present.Host.ComputerName} ({host}) has its host agent connected already: proxy {present.ProxyName}.");
            return present;
        }

        var program = package.Program(ProxyPlatforms.Windows)
            ?? throw new InvalidOperationException($"This server has no Windows proxy agent ({ProxySelfUpdate.WindowsProgramName}) in {package.Directory}; build it with scripts/build-proxy.sh.");
        var url = await settings.GetServerUrlAsync(cancellationToken).ConfigureAwait(false) is { Length: > 0 } configured
            ? configured.TrimEnd('/') + "/"
            : throw new InvalidOperationException("Set the address under which agents reach this server first (Guest agents → Settings → server address).");
        var (user, password) = await CredentialAsync(credentialId, cancellationToken).ConfigureAwait(false);

        // Connect before a proxy is created or renewed: a wrong password or a closed port 445 leaves nothing behind.
        using var remote = Connect(host, user, password);
        log.Info($"Host agent installation on {host}: connected to {remote.Target}:445 as {user}.");
        if (!remote.HasShare("C$"))
        {
            throw new InvalidOperationException($"{host} offers no administrative share C$ to {user}: the host agent is installed to C:\\{ProgramFolder}.");
        }

        var (proxyId, proxyName, token) = await ProxyForAsync(host, cancellationToken).ConfigureAwait(false);
        var enrollment = new PushedEnrollment(url, proxyId, token, settings.ServerPins(), PrepareSan: false);
        using var services = remote.Services();
        await Task.Run(() =>
        {
            if (services.Query(WindowsSetup.ServiceName) is { } existing)
            {
                log.Info($"Stopping the existing agent service {WindowsSetup.ServiceName} on {host} ({existing.StateName}); it is replaced.");
                RemoteServiceControl.Stop(services, WindowsSetup.ServiceName, options.Value.ServicePollInterval, cancellationToken);
            }

            remote.CreateDirectory("C$", ProgramFolder);
            using (var stream = File.OpenRead(program.Path))
            {
                remote.WriteFile("C$", $@"{ProgramFolder}\{ProxySelfUpdate.WindowsProgramName}", stream);
            }

            // Last: the install token only lands next to a complete program.
            remote.CreateDirectory("C$", DataFolder);
            remote.WriteFile("C$", $@"{DataFolder}\{ProxyAgentProtocol.PushedEnrollmentFile}", new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(enrollment, ProxyAgentProtocol.Json)));
            log.Info($"Copied the proxy agent{(program.Version is { } v ? $" {v}" : null)} to \\\\{remote.Target}\\C$\\{ProgramFolder} and its install token (proxy {proxyName}) to \\\\{remote.Target}\\C$\\{DataFolder}.");
            if (services.Query(WindowsSetup.ServiceName) is null)
            {
                services.Create(WindowsSetup.ServiceName, WindowsSetup.DisplayName, $"\"C:\\{ProgramFolder}\\{ProxySelfUpdate.WindowsProgramName}\" run");
            }

            var (running, status) = RemoteServiceControl.StartAndWatch(services, WindowsSetup.ServiceName, options.Value.ServiceStableTime, options.Value.ServicePollInterval, cancellationToken);
            if (!running)
            {
                throw new InvalidOperationException($"The service {WindowsSetup.ServiceName} does not keep running on {host} ({status}); see C:\\{DataFolder}\\proxy.log and the Windows event log there.");
            }
        }, cancellationToken).ConfigureAwait(false);

        log.Info($"The service {WindowsSetup.ServiceName} runs on {host}; waiting for it to connect to {url} as proxy {proxyName}.");
        var agent = await WaitForHostAgentAsync(proxyId, cancellationToken).ConfigureAwait(false);
        if (agent is not null)
        {
            log.Info($"The host agent on {agent.Host.ComputerName} is connected: Windows {agent.Host.OsVersion}" +
                     (agent.Host.Cluster is { } cluster ? $", node of the failover cluster {cluster.Name} ({cluster.Fqdn})." : ", a standalone Hyper-V host."));
            return agent;
        }

        if (proxies.Connected().FirstOrDefault(p => p.Id == proxyId) is { } plain)
        {
            throw new InvalidOperationException(
                $"The agent on {host} ({plain.HostName}) is connected but reports no Hyper-V: is the Hyper-V role installed there? (Install-WindowsFeature Hyper-V -IncludeManagementTools)");
        }

        throw new InvalidOperationException(
            $"The agent runs on {host} but did not connect within {ConnectTimeout.TotalMinutes:0} minutes: can {host} reach {url} (port {new Uri(url).Port})? Its log: C:\\{DataFolder}\\proxy.log.");
    }

    private async Task<(string User, string Password)> CredentialAsync(Guid credentialId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var credential = await db.Credentials.AsNoTracking().FirstOrDefaultAsync(c => c.Id == credentialId && c.Kind == CredentialKind.Windows, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The Windows credentials no longer exist.");
        return (credential.Username, protector.Unprotect(credential.ProtectedSecret));
    }

    private IRemoteWindows Connect(string host, string user, string password)
    {
        try
        {
            return connector.Connect(host, user, password, TimeSpan.FromSeconds(20));
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new InvalidOperationException(ex.Message, ex);
        }
        catch (Exception ex) when ((ex as SocketException ?? ex.InnerException as SocketException) is { SocketErrorCode: SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData })
        {
            throw new InvalidOperationException(
                $"{host} does not resolve on this server ({ex.Message}): add it to the DNS the server uses, then install the host agents again (Virtualization → Install host agents).", ex);
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            throw new InvalidOperationException($"{host} accepts no SMB connection on port 445 from this server: {ex.Message}", ex);
        }
    }

    /// <summary>The host's proxy and a fresh install token: a new one, or the offline one named after the host.</summary>
    private async Task<(Guid Id, string Name, string Token)> ProxyForAsync(string host, CancellationToken cancellationToken)
    {
        var name = ProxyName(host);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var existing = await db.Proxies.AsNoTracking().FirstOrDefaultAsync(p => p.Name == name, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            var created = await proxies.CreateAsync(name, cancellationToken).ConfigureAwait(false);
            return (created.Proxy.Id, name, created.InstallToken);
        }

        if (proxies.Connected().FirstOrDefault(p => p.Id == existing.Id) is { } online)
        {
            if (online.Capabilities.Contains(ProxyCapabilities.HyperV))
            {
                throw new InvalidOperationException(
                    $"The proxy {name} is connected from {online.HostName ?? online.RemoteAddress} as a host agent, but {host} is none of that host's names. " +
                    "Give the host's computer name or DNS name, or the cluster's name.");
            }

            throw new InvalidOperationException(
                $"The proxy {name} is connected from {online.HostName ?? online.RemoteAddress} without Hyper-V. If that is {host}, install the Hyper-V role there; " +
                "otherwise rename that proxy, so this host's agent gets the name.");
        }

        var renewed = await proxies.RenewInstallAsync(existing.Id, cancellationToken).ConfigureAwait(false);
        return (existing.Id, name, renewed.InstallToken);
    }

    private async Task<HyperVHostAgent?> WaitForHostAgentAsync(Guid proxyId, CancellationToken cancellationToken)
    {
        var until = time.GetUtcNow() + ConnectTimeout;
        while (true)
        {
            if (proxies.Hosts().FirstOrDefault(h => h.ProxyId == proxyId) is { } agent)
            {
                return agent;
            }

            if (time.GetUtcNow() >= until)
            {
                return null;
            }

            await Task.Delay(options.Value.ServicePollInterval, time, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The proxy's name: the host's first label (or the address), in lower case.</summary>
    internal static string ProxyName(string host) =>
        System.Net.IPAddress.TryParse(host, out _) ? host : host.Split('.')[0].ToLowerInvariant();

    private static string? Domain(string fqdn) => fqdn.IndexOf('.', StringComparison.Ordinal) is var dot and > 0 && dot < fqdn.Length - 1 ? fqdn[(dot + 1)..] : null;
}
