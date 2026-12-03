using System.Net;
using System.Net.Sockets;
using Backdafuckup.Agent.Protocol;
using Backdafuckup.Core.Operations;
using Backdafuckup.Core.Proxies;
using Backdafuckup.Core.Repository;
using Backdafuckup.Server.Agents;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Proxies;

namespace Backdafuckup.Server.Computers;

/// <summary>
/// Whether a computer's agent sends a disk's chunks straight to the proxy that holds the repository (spec 2026-12-03-1937),
/// and with what: the proxy's data port addresses (those in one of the computer's subnets first), its TLS key, and a
/// one-time token that lets one connection store chunk records into the restore point being written. The server keeps the
/// offers, the disk index and the commit; only the chunk records skip it.
/// </summary>
public sealed class MachineDirectPaths(ProxyAgents proxies, AgentRegistry registry)
{
    /// <summary>Whether the agent cuts and offers the content of a folder backup itself (and may then send it directly too).</summary>
    public bool CutsTreeChunks(AgentEntity agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        return registry.HasCapability(agent.Id, MachineProtocol.TreeChunksCapability);
    }

    /// <summary>
    /// The grant for one disk, or null when its chunks go through the server: a repository on this server, an agent or a
    /// proxy that cannot do it, or a data port that is not open. Says why once per run in <paramref name="log"/> (not for a
    /// repository on this server, where there is nothing to skip).
    /// </summary>
    public async Task<MachineDirectGrant?> GrantAsync(AgentEntity agent, IRepositoryWriter writer, IOperationLog log, Action<string> once, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(once);
        if (writer is not IProxyHostedWriter hosted)
        {
            return null;
        }

        var holder = proxies.Connected().FirstOrDefault(p => p.Id == hosted.HostProxyId);
        var proxyName = holder?.Name ?? hosted.HostName;
        string? refusal = null;
        if (!registry.HasCapability(agent.Id, MachineProtocol.DirectCapability))
        {
            refusal = $"its agent ({(agent.AgentVersion is { Length: > 0 } version ? version : "an older version")}) cannot send to the proxy directly; update it";
        }
        else if (holder is null)
        {
            refusal = $"proxy {proxyName} is not connected";
        }
        else if (!holder.Capabilities.Contains(ProxyCapabilities.AgentUpload, StringComparer.Ordinal))
        {
            refusal = $"the agent of proxy {proxyName} cannot take data from computers yet; update it";
        }

        (IReadOnlyList<string> Endpoints, string Pin)? port = null;
        if (refusal is null)
        {
            port = proxies.DataPort(hosted.HostProxyId, out var why);
            if (port is null)
            {
                refusal = $"the data port of proxy {proxyName} is not available: {why}";
            }
        }

        var endpoints = port is { } open ? Order(open.Endpoints, holder!.Interfaces, Addresses(agent)) : [];
        if (refusal is null && endpoints.Count == 0)
        {
            refusal = $"proxy {proxyName} reported only link-local addresses for its data port";
        }

        if (refusal is not null)
        {
            once($"The backup data goes to proxy {proxyName} through the backup server, not directly: {refusal}.");
            return null;
        }

        ProxyWriterGrant grant;
        try
        {
            grant = await hosted.GrantAsync(null, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            log.Warning($"Proxy {proxyName} gave no token for the direct path ({ex.Message}); this disk's data goes through the backup server.");
            return null;
        }

        return new MachineDirectGrant(
            new MachineDirect { ProxyName = proxyName, Endpoints = [.. endpoints], Pin = port!.Value.Pin, Token = grant.Token },
            hosted.HostProxyId);
    }

    /// <summary>The computer's own addresses as its agent reported them, and the one the server sees its requests from.</summary>
    private static List<string> Addresses(AgentEntity agent) =>
        [.. (agent.IpAddresses ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Append(agent.RemoteAddress ?? string.Empty).Where(a => a.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// The data port's endpoints for a computer: those whose address lies in a subnet with one of the computer's addresses
    /// first, then the others in the proxy's order; link-local addresses (useless without their interface) are left out.
    /// </summary>
    internal static List<string> Order(IReadOnlyList<string> endpoints, IReadOnlyList<HostInterface>? proxyInterfaces, IReadOnlyList<string> computerAddresses)
    {
        var interfaces = proxyInterfaces?.Select(n => n with { DefaultRoute = false }).ToList();
        var near = new HashSet<IPAddress>();
        foreach (var address in computerAddresses)
        {
            if (IPAddress.TryParse(address.Split('/')[0], out var ip) && HostInterfaces.For(interfaces, ip) is { } shared && IPAddress.TryParse(shared.Address, out var own))
            {
                near.Add(own);
            }
        }

        return [.. endpoints
            .Select(e => (Endpoint: e, Address: IPAddress.TryParse(HostInterfaces.HostOf(e), out var ip) ? ip : null))
            .Where(e => e.Address is null || !(e.Address.IsIPv6LinkLocal || LinkLocalV4(e.Address)))
            .OrderBy(e => e.Address is not null && near.Contains(e.Address) ? 0 : 1)
            .Select(e => e.Endpoint)];
    }

    private static bool LinkLocalV4(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetwork && address.GetAddressBytes() is [169, 254, ..];
}

/// <summary>A disk's direct path as the agent gets it, and the proxy it leads to.</summary>
public sealed record MachineDirectGrant(MachineDirect Direct, Guid ProxyId);
