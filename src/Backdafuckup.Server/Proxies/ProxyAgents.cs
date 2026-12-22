using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using Backdafuckup.Contracts;
using Backdafuckup.Core.DataMover;
using Backdafuckup.Core.Proxies;
using Backdafuckup.Nbd;
using Backdafuckup.Proxy;
using Backdafuckup.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Proxies;

/// <summary>A request about proxies that cannot be done; the message says why.</summary>
public sealed class ProxyRequestException(string message, int statusCode = StatusCodes.Status400BadRequest) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>
/// The backup proxies: their records (install token and key only as hashes), their live control connections, the
/// tunnels the server asks them to open, and the disks the providers attach through them (<see cref="IProxyPool"/>).
/// </summary>
public sealed class ProxyAgents(
    IDbContextFactory<AppDbContext> dbFactory, Agents.AgentSettingsStore settings, TimeProvider time, ILogger<ProxyAgents> logger, System.Diagnostics.Metrics.IMeterFactory meters,
    ProxyPackage package, Tape.ProxyTapeChannels tapeChannels, ProxyRepositoryChannels repositoryChannels) : IProxyPool, Core.HyperV.IHyperVHosts
{
    private readonly System.Diagnostics.Metrics.Meter _meter = meters.Create(Telemetry.BackupMetrics.MeterName);
    private readonly ConcurrentDictionary<Guid, string> _seen = new();
    private int _gauges;

    private static readonly TimeSpan InstallTokenLifetime = TimeSpan.FromHours(24);
    private static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TunnelTimeout = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<Guid, ProxyConnection> _connections = new();
    private readonly ConcurrentDictionary<Guid, PendingTunnel> _tunnels = new();

    /// <summary>How long a proxy waits for an attached disk to appear (tests shorten it).</summary>
    internal TimeSpan DeviceWait { get; set; } = TimeSpan.FromSeconds(60);

    public async Task<IReadOnlyList<ProxyDto>> ListAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return [.. (await db.Proxies.AsNoTracking().OrderBy(p => p.Name).ToListAsync(cancellationToken).ConfigureAwait(false)).Select(ToDto)];
    }

    /// <summary>A new proxy with a one-time install token (24 hours).</summary>
    public async Task<ProxyInstallDto> CreateAsync(string name, CancellationToken cancellationToken)
    {
        name = name?.Trim() ?? string.Empty;
        if (name.Length is 0 or > 100)
        {
            throw new ProxyRequestException("The name must have 1 to 100 characters.");
        }

        var url = await ServerUrlAsync(cancellationToken).ConfigureAwait(false);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        if (await db.Proxies.AnyAsync(p => p.Name == name, cancellationToken).ConfigureAwait(false))
        {
            throw new ProxyRequestException($"A proxy named '{name}' exists already.", StatusCodes.Status409Conflict);
        }

        var token = NewSecret("bdfupi_");
        var proxy = new ProxyEntity
        {
            Name = name,
            CreatedUtc = time.GetUtcNow(),
            InstallTokenHash = Hash(token),
            InstallTokenExpiresUtc = time.GetUtcNow() + InstallTokenLifetime,
        };
        db.Proxies.Add(proxy);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        logger.LogInformation("Proxy {Proxy} ({Id}) created; its install token is valid until {Expiry:u}.", name, proxy.Id, proxy.InstallTokenExpiresUtc);
        return Install(proxy, url, token);
    }

    /// <summary>
    /// The record of a managed proxy VM, state deploying, left out of automatic selection (runs get it from the broker):
    /// its id and the Linux install command for the VM's seed, the only place its one-time token goes.
    /// </summary>
    internal async Task<(Guid ProxyId, string Name, string InstallCommand)> CreateManagedAsync(
        string namePrefix, Guid connectionId, string computeResourceId, string? address, string imageVersion, CancellationToken cancellationToken)
    {
        var url = await ServerUrlAsync(cancellationToken).ConfigureAwait(false);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var proxy = new ProxyEntity
        {
            Name = string.Empty,
            CreatedUtc = time.GetUtcNow(),
            InstallTokenExpiresUtc = time.GetUtcNow() + InstallTokenLifetime,
            ExcludeFromAutomatic = true,
            ManagedConnectionId = connectionId,
            ManagedComputeResourceId = computeResourceId,
            ManagedState = ManagedProxyStates.Deploying,
            ManagedAddress = address,
            ManagedImageVersion = imageVersion,
        };

        // The name is the VM's and the guest's host name: the prefix and the id's last hex digits (unique, DNS-safe).
        proxy.Name = $"{namePrefix}-{proxy.Id.ToString("N")[^6..]}".ToLowerInvariant().Replace('_', '-');
        var token = NewSecret("bdfupi_");
        proxy.InstallTokenHash = Hash(token);
        if (Script(proxy, url, token) is null)
        {
            throw new ProxyRequestException("The server has no Linux proxy agent package, so a managed proxy VM cannot install its agent.", StatusCodes.Status409Conflict);
        }

        db.Proxies.Add(proxy);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        logger.LogInformation("Managed proxy {Proxy} ({Id}) created for connection {Connection}, cluster {Cluster}.", proxy.Name, proxy.Id, connectionId, computeResourceId);
        return (proxy.Id, proxy.Name, ProxyInstallScript.OneLiner(url, proxy.Id, token, settings.ServerPins()));
    }

    /// <summary>Disk handles a running session holds on the proxy.</summary>
    internal int OpenHandles(Guid proxyId) => _liveHandles.Count(h => h.Value == proxyId);

    /// <summary>
    /// The handles sessions of this server hold open on proxies, by proxy. They outlive a reconnect of the proxy (the
    /// agent keeps them open), but not a restart of the server: an agent that reports others in its hello is told to
    /// release them.
    /// </summary>
    private readonly ConcurrentDictionary<string, Guid> _liveHandles = new(StringComparer.Ordinal);

    /// <summary>Raised after a proxy with the Hyper-V module connected (its leftovers can be cleaned up now).</summary>
    public event Action? HyperVHostConnected;

    /// <summary>Forgets a handle as a restart of the server does (tests).</summary>
    internal bool ForgetHandle(string handle) => _liveHandles.TryRemove(handle, out _);

    /// <summary>Ends the proxy's control connection as a network failure does (tests); the agent connects again.</summary>
    internal async Task DropAsync(Guid proxyId)
    {
        if (_connections.TryGetValue(proxyId, out var connection))
        {
            await connection.Stop.CancelAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The proxy's connection now (a disk opened before a reconnect is released through the new one).</summary>
    private ProxyConnection Current(ProxyConnection connection) => _connections.GetValueOrDefault(connection.ProxyId) ?? connection;

    /// <summary>An update is offered only after what the agent held for ended sessions is released (it refuses while disks are open).</summary>
    private async Task ReleaseThenOfferUpdateAsync(ProxyConnection connection, CancellationToken cancellationToken)
    {
        await ReleaseStaleHandlesAsync(connection, cancellationToken).ConfigureAwait(false);
        await OfferUpdateAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Releases what the agent holds open for no session of this server (disks of sessions a server restart ended).</summary>
    private async Task ReleaseStaleHandlesAsync(ProxyConnection connection, CancellationToken cancellationToken)
    {
        var stale = (connection.Hello.OpenHandles ?? []).Where(h => !_liveHandles.ContainsKey(h)).ToList();
        if (stale.Count == 0)
        {
            return;
        }

        var released = 0;
        foreach (var handle in stale)
        {
            try
            {
                await connection.CommandAsync(new ProxyAgentMessage { Type = ProxyMessageTypes.Release, Handle = handle, DeleteDevice = false }, TimeSpan.FromSeconds(60), cancellationToken)
                    .ConfigureAwait(false);
                released++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return; // the connection ended; the next hello names them again
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Proxy {Proxy}: releasing the disk {Handle} left open by an ended session failed: {Error}", connection.Name, handle, ex.Message);
            }
        }

        logger.LogInformation(
            "Proxy {Proxy}: released {Released} of {Count} disk(s) its agent still had open for sessions that ended (the server restarted while they ran).",
            connection.Name, released, stale.Count);
    }

    /// <summary>A new install token: the proxy enrolls again (e.g. after its machine was rebuilt); its old key stops working.</summary>
    public async Task<ProxyInstallDto> RenewInstallAsync(Guid proxyId, CancellationToken cancellationToken)
    {
        var url = await ServerUrlAsync(cancellationToken).ConfigureAwait(false);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var proxy = await db.Proxies.FirstOrDefaultAsync(p => p.Id == proxyId, cancellationToken).ConfigureAwait(false)
            ?? throw new ProxyRequestException($"Proxy {proxyId} does not exist.", StatusCodes.Status404NotFound);
        var token = NewSecret("bdfupi_");
        proxy.InstallTokenHash = Hash(token);
        proxy.InstallTokenExpiresUtc = time.GetUtcNow() + InstallTokenLifetime;
        proxy.KeyHash = null;
        proxy.EnrolledUtc = null;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        // The old key is void: every connection made with it ends (control, tape, repository).
        Disconnect(proxyId);
        tapeChannels.Disconnect(proxyId);
        await repositoryChannels.DisconnectAsync(proxyId).ConfigureAwait(false);
        return Install(proxy, url, token);
    }

    public async Task DeleteAsync(Guid proxyId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var proxy = await db.Proxies.FirstOrDefaultAsync(p => p.Id == proxyId, cancellationToken).ConfigureAwait(false)
            ?? throw new ProxyRequestException($"Proxy {proxyId} does not exist.", StatusCodes.Status404NotFound);
        if (OpenHandles(proxyId) is var open && open > 0)
        {
            throw new ProxyRequestException($"Proxy {proxy.Name} has {open} disk(s) open for a running session; remove it after the session.", StatusCodes.Status409Conflict);
        }

        var host = TapeHostIds.Proxy(proxyId);
        if (await db.TapeLibraries.Where(l => l.Host == host).Select(l => l.Name).ToListAsync(cancellationToken).ConfigureAwait(false) is { Count: > 0 } libraries)
        {
            throw new ProxyRequestException($"The libraries {string.Join(", ", libraries)} use the tape devices of proxy {proxy.Name}; remove them first.", StatusCodes.Status409Conflict);
        }

        if (await db.Repositories.Where(r => r.HostProxyId == proxyId).Select(r => r.Name).ToListAsync(cancellationToken).ConfigureAwait(false) is { Count: > 0 } held)
        {
            throw new ProxyRequestException($"Proxy {proxy.Name} holds the repositories {string.Join(", ", held)}; remove them first.", StatusCodes.Status409Conflict);
        }

        db.Proxies.Remove(proxy);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        Disconnect(proxyId);
        tapeChannels.Disconnect(proxyId);
    }

    /// <summary>The agent's enrollment: a valid, unexpired install token gives it its own key (shown only now).</summary>
    public async Task<EnrollProxyResponseDto> EnrollAsync(EnrollProxyRequestDto request, string remote, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var proxy = await db.Proxies.FirstOrDefaultAsync(p => p.Id == request.ProxyId, cancellationToken).ConfigureAwait(false);
        if (proxy?.InstallTokenHash is not { } expected || !CryptographicOperations.FixedTimeEquals(expected, Hash(request.Token ?? string.Empty)))
        {
            logger.LogWarning("Proxy enrollment from {Remote} for {Proxy} refused: unknown proxy or wrong install token.", remote, request.ProxyId);
            throw new ProxyRequestException("Unknown proxy or wrong install token (create a new one under Backup Infrastructure → Backup Proxies).", StatusCodes.Status401Unauthorized);
        }

        if (proxy.InstallTokenExpiresUtc is { } expiry && expiry < time.GetUtcNow())
        {
            throw new ProxyRequestException($"The install token of proxy {proxy.Name} expired at {expiry:u}; renew it under Backup Infrastructure → Backup Proxies.", StatusCodes.Status401Unauthorized);
        }

        var key = NewSecret("bdfupk_");
        proxy.KeyHash = Hash(key);
        proxy.InstallTokenHash = null;
        proxy.InstallTokenExpiresUtc = null;
        proxy.EnrolledUtc = time.GetUtcNow();
        proxy.HostName = request.HostName ?? proxy.HostName;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        logger.LogInformation("Proxy {Proxy} enrolled from {Remote} (host {Host}).", proxy.Name, remote, request.HostName);
        return new EnrollProxyResponseDto(key);
    }

    /// <summary>The proxy whose key the request carries, or null.</summary>
    internal async Task<ProxyEntity?> AuthenticateAsync(Guid proxyId, string? authorization, CancellationToken cancellationToken)
    {
        if (Bearer(authorization) is not { } presented)
        {
            return null;
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var proxy = await db.Proxies.AsNoTracking().FirstOrDefaultAsync(p => p.Id == proxyId, cancellationToken).ConfigureAwait(false);
        return proxy?.KeyHash is { } expected && CryptographicOperations.FixedTimeEquals(expected, Hash(presented)) ? proxy : null;
    }

    /// <summary>The proxy's control connection, until it closes.</summary>
    /// <param name="addresses">The proxy's address and this server's, as the connection shows them (for the data path's interfaces).</param>
    internal async Task RunControlAsync(ProxyEntity proxy, WebSocket socket, string remote, CancellationToken cancellationToken, (string? Proxy, string? Server) addresses = default)
    {
        ProxyAgentMessage? hello;
        try
        {
            using var first = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            first.CancelAfter(HelloTimeout);
            hello = await ProxyAgentProtocol.ReceiveAsync(socket, first.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or InvalidDataException or System.Text.Json.JsonException)
        {
            logger.LogWarning("Proxy {Proxy} from {Remote} sent no valid hello: {Error}", proxy.Name, remote, ex.Message);
            return;
        }

        if (hello is not { Type: ProxyMessageTypes.Hello } || hello.ProtocolVersion != ProxyAgentProtocol.Version)
        {
            var reason = hello is { Type: ProxyMessageTypes.Hello }
                ? $"protocol {hello.ProtocolVersion} is not {ProxyAgentProtocol.Version}: update the proxy agent and the server to the same version"
                : "a hello comes first";
            await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, reason, CancellationToken.None).ConfigureAwait(false);
            logger.LogWarning("Proxy {Proxy} from {Remote} refused: {Reason}.", proxy.Name, remote, reason);
            return;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var connection = new ProxyConnection(proxy.Id, proxy.Name, socket, hello, stop)
        {
            Automatic = !proxy.ExcludeFromAutomatic, Managed = proxy.ManagedConnectionId is not null, RemoteAddress = addresses.Proxy, ServerAddress = addresses.Server,
        };
        if (_connections.TryGetValue(proxy.Id, out var older))
        {
            await older.Stop.CancelAsync().ConfigureAwait(false);
        }

        _connections[proxy.Id] = connection;
        _seen[proxy.Id] = proxy.Name;
        RegisterGauges();
        await RecordAsync(proxy.Id, hello, remote).ConfigureAwait(false);
        logger.LogInformation(
            "Proxy {Proxy} connected from {Remote} (host {Host}, version {Version}) with {Devices} device(s).",
            proxy.Name, remote, hello.HostName, hello.AgentVersion, hello.Devices?.Count ?? 0);
        // Replies arrive once the connection runs (below): the release and the offer go alongside it, the release first.
        var offer = ReleaseThenOfferUpdateAsync(connection, stop.Token);
        if (hello.Capabilities?.Contains(ProxyAgentProtocol.CapabilityHyperV) == true)
        {
            HyperVHostConnected?.Invoke();
        }

        // Tape on or off after every hello: an agent that missed a change while away follows it now. The same for the
        // repository connection, on while the proxy holds repositories.
        var tape = SendTapeAsync(connection, proxy.TapeEnabled, stop.Token);
        var holds = await HostsRepositoriesAsync(proxy.Id, stop.Token).ConfigureAwait(false);
        var repositories = SendRepositoriesAsync(connection, holds, stop.Token, listen: holds, afterHello: true);
        var disks = WatchDisksAsync(connection, stop.Token);
        var network = WatchNetworkAsync(connection, stop.Token);
        try
        {
            await connection.RunAsync(stop.Token).ConfigureAwait(false);
        }
        finally
        {
            _connections.TryRemove(new KeyValuePair<Guid, ProxyConnection>(proxy.Id, connection));
            await stop.CancelAsync().ConfigureAwait(false);
            await offer.ConfigureAwait(false);
            await tape.ConfigureAwait(false);
            await repositories.ConfigureAwait(false);
            await disks.ConfigureAwait(false);
            await network.ConfigureAwait(false);
            await RecordAsync(proxy.Id, null, null).ConfigureAwait(false);
            logger.LogInformation("Proxy {Proxy} ({Remote}) disconnected.", proxy.Name, remote);
        }
    }

    /// <summary>How often an update an agent refused (e.g. a repository on it was in use) is offered again while it stays connected.</summary>
    public TimeSpan UpdateRetryInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// When the agent's program differs from the server's package, it is offered the update right after its hello (no disk
    /// is open then). The agent downloads it, swaps it in and restarts. An agent that refuses (disks open for a session, a
    /// repository on it in use) keeps running as it is and is offered the update again every <see cref="UpdateRetryInterval"/>
    /// while connected, so it takes it once it is idle.
    /// </summary>
    private async Task OfferUpdateAsync(ProxyConnection connection, CancellationToken cancellationToken)
    {
        await Task.Yield(); // the package's hash is computed off the connection's start
        // The build of the agent's own platform: a Windows agent never gets the Linux file, nor the other way round.
        var platform = ProxyPlatforms.Of(connection.Hello.Platform);
        for (var attempt = 1; ; attempt++)
        {
            if (connection.Hello.FilesHash is not { Length: > 0 } current || package.Program(platform) is not { } program
                || string.Equals(current, program.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (attempt == 1)
            {
                logger.LogInformation(
                    "Proxy {Proxy}: its agent ({Version}, {Current}) differs from this server's package ({Offered}, {Sha256}); offering the update.",
                    connection.Name, connection.Hello.AgentVersion, current[..12], program.Version, program.Sha256[..12]);
            }

            try
            {
                await connection.CommandAsync(
                    new ProxyAgentMessage
                    {
                        Type = ProxyMessageTypes.Update, AgentVersion = program.Version, Sha256 = program.Sha256, SizeBytes = program.SizeBytes,
                        Path = ProxyAgentProtocol.ProgramPath(connection.ProxyId, platform),
                    },
                    TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
                if (attempt > 1)
                {
                    logger.LogInformation("Proxy {Proxy}: its agent took the update on offer {Attempt}.", connection.Name, attempt);
                }

                return;
            }
            catch (OperationCanceledException)
            {
                return; // Disconnected meanwhile (e.g. it restarted with the update).
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (attempt == 1)
                {
                    logger.LogWarning(
                        "Proxy {Proxy} did not take the agent update: {Error}. It is offered again every {Minutes} minute(s) while the proxy stays connected.",
                        connection.Name, ex.Message, UpdateRetryInterval.TotalMinutes);
                }
                else
                {
                    logger.LogDebug("Proxy {Proxy} did not take the agent update (offer {Attempt}): {Error}", connection.Name, attempt, ex.Message);
                }
            }

            try
            {
                await Task.Delay(UpdateRetryInterval, time, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Turns tape on or off for the proxy: on, its agent opens its tape channel and the proxy is a tape host; off, the
    /// channel closes (refused while libraries use the proxy). The agent touches no tape device until a host scan or a
    /// library asks for one.
    /// </summary>
    /// <summary>Lets the proxy prepare repository disks, or not (off: nothing prepared already is changed).</summary>
    public async Task<ProxyDto> SetRepositoryDisksAsync(Guid proxyId, bool enabled, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var proxy = await db.Proxies.FirstOrDefaultAsync(p => p.Id == proxyId, cancellationToken).ConfigureAwait(false)
            ?? throw new ProxyRequestException($"Proxy {proxyId} does not exist.", StatusCodes.Status404NotFound);
        proxy.RepositoryDisksEnabled = enabled;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        logger.LogInformation("Proxy {Proxy}: preparing repository disks turned {State}.", proxy.Name, enabled ? "on" : "off");
        return ToDto(proxy);
    }

    /// <summary>
    /// Leaves the proxy out of automatic proxy selection, or not: jobs and restores that choose automatically no longer
    /// pick it (those that name it still use it); repositories and tape it holds are served as before.
    /// </summary>
    public async Task<ProxyDto> SetAutomaticAsync(Guid proxyId, bool exclude, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var proxy = await db.Proxies.FirstOrDefaultAsync(p => p.Id == proxyId, cancellationToken).ConfigureAwait(false)
            ?? throw new ProxyRequestException($"Proxy {proxyId} does not exist.", StatusCodes.Status404NotFound);
        proxy.ExcludeFromAutomatic = exclude;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        if (_connections.TryGetValue(proxyId, out var connection))
        {
            connection.Automatic = !exclude;
        }

        logger.LogInformation("Proxy {Proxy}: automatic selection {State}.", proxy.Name, exclude ? "leaves it out" : "may pick it");
        return ToDto(proxy);
    }

    /// <summary>
    /// Restarts the proxy's agent: it ends, and its service manager starts it again, which then connects anew and reports
    /// itself (addresses, devices, disks) afresh. Refused while sessions have disks open on it or a repository on it is in use.
    /// </summary>
    public async Task<ProxyDto> RestartAsync(Guid proxyId, CancellationToken cancellationToken)
    {
        ProxyEntity proxy;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            proxy = await db.Proxies.AsNoTracking().FirstOrDefaultAsync(p => p.Id == proxyId, cancellationToken).ConfigureAwait(false)
                ?? throw new ProxyRequestException($"Proxy {proxyId} does not exist.", StatusCodes.Status404NotFound);
        }

        if (!_connections.TryGetValue(proxyId, out var connection))
        {
            throw new ProxyRequestException($"Proxy {proxy.Name} is not connected: its agent can only be restarted on the machine.", StatusCodes.Status409Conflict);
        }

        if (OpenHandles(connection.ProxyId) is var open && open > 0)
        {
            throw new ProxyRequestException(
                $"Proxy {proxy.Name} has {open} disk(s) open for sessions; restart its agent when they have ended.", StatusCodes.Status409Conflict);
        }

        try
        {
            await connection.CommandAsync(new ProxyAgentMessage { Type = ProxyMessageTypes.Restart }, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        }
        catch (IOException ex) when (ex.Message.Contains($"unknown command '{ProxyMessageTypes.Restart}'", StringComparison.Ordinal))
        {
            throw new ProxyRequestException(
                $"The agent of proxy {proxy.Name} ({connection.Hello.AgentVersion}) cannot restart itself yet; it gets that with its next update.", StatusCodes.Status409Conflict);
        }
        catch (IOException ex)
        {
            throw new ProxyRequestException(ex.Message, StatusCodes.Status409Conflict);
        }
        catch (TimeoutException ex)
        {
            throw new ProxyRequestException(ex.Message, StatusCodes.Status504GatewayTimeout);
        }

        logger.LogInformation("Proxy {Proxy}: its agent restarts, as asked in the console.", proxy.Name);
        return ToDto(proxy);
    }

    /// <summary>The proxy's repository disks and their state now (asked from its agent).</summary>
    public async Task<IReadOnlyList<ProxyRepositoryDiskDto>> ListDisksAsync(Guid proxyId, CancellationToken cancellationToken)
    {
        var (_, connection) = await DisksConnectionAsync(proxyId, requireEnabled: false, cancellationToken).ConfigureAwait(false);
        var reply = await DiskCommandAsync(connection, new ProxyAgentMessage { Type = ProxyMessageTypes.DiskList }, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        connection.RepositoryDisks = reply.RepositoryDisks ?? [];
        return [.. connection.RepositoryDisks.Select(ToDto)];
    }

    /// <summary>Logs the proxy in to the target and lists its LUNs, each with why it cannot become a repository disk.</summary>
    public async Task<IReadOnlyList<ProxyDiskCandidateDto>> ScanDisksAsync(Guid proxyId, ScanProxyDisksDto request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (proxy, connection) = await DisksConnectionAsync(proxyId, requireEnabled: true, cancellationToken).ConfigureAwait(false);
        var (target, portals) = TargetOf(request.TargetIqn, request.Portals);
        logger.LogInformation("Proxy {Proxy}: listing the LUNs of {Target} at {Portals} for repository disks.", proxy.Name, target, string.Join(", ", portals));
        var reply = await DiskCommandAsync(connection, new ProxyAgentMessage { Type = ProxyMessageTypes.DiskScan, TargetIqn = target, Portals = portals }, TimeSpan.FromMinutes(2), cancellationToken)
            .ConfigureAwait(false);
        return [.. (reply.DiskCandidates ?? []).Select(c => new ProxyDiskCandidateDto(c.Device, c.Serial, c.SizeBytes, c.Model, c.Refusal))];
    }

    /// <summary>
    /// Makes a LUN a repository disk on the proxy (or shows what that would do). The admin confirms with the last 6
    /// characters of its serial; the agent checks the LUN again before it writes, and restarts afterwards.
    /// </summary>
    public async Task<PrepareProxyDiskResultDto> PrepareDiskAsync(Guid proxyId, PrepareProxyDiskDto request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (proxy, connection) = await DisksConnectionAsync(proxyId, requireEnabled: true, cancellationToken).ConfigureAwait(false);
        var (target, portals) = TargetOf(request.TargetIqn, request.Portals);
        var serial = DeviceSerials.Normalize(request.Serial ?? string.Empty);
        if (serial.Length < 6 || request.SizeBytes <= 0)
        {
            throw new ProxyRequestException("Name the LUN by its serial and size, as the scan showed them.", StatusCodes.Status400BadRequest);
        }

        if (!request.DryRun && !string.Equals(DeviceSerials.Normalize(request.ConfirmSerial ?? string.Empty), serial[^6..], StringComparison.Ordinal))
        {
            throw new ProxyRequestException($"To prepare LUN {serial}, type the last 6 characters of its serial to confirm.", StatusCodes.Status400BadRequest);
        }

        if (!request.DryRun)
        {
            logger.LogWarning("Proxy {Proxy}: preparing LUN {Serial} of {Target} as repository disk {Name} (partition, format, mount).", proxy.Name, serial, target, request.Name);
        }

        var reply = await DiskCommandAsync(connection, new ProxyAgentMessage
        {
            Type = ProxyMessageTypes.DiskPrepare, DiskName = request.Name?.Trim(), TargetIqn = target, Portals = portals, Serial = serial, SizeBytes = request.SizeBytes, DryRun = request.DryRun,
        }, TimeSpan.FromMinutes(5), cancellationToken).ConfigureAwait(false);
        var disk = reply.RepositoryDisks?.FirstOrDefault();
        if (!request.DryRun && reply.Succeeded is true && disk is not null)
        {
            // The list in the console without waiting for the next hello (a Windows agent does not restart).
            connection.RepositoryDisks = [.. (connection.RepositoryDisks ?? []).Where(d => d.Name != disk.Name), disk];
        }

        if (!request.DryRun)
        {
            logger.LogInformation("Proxy {Proxy}: repository disk {Name}: {Outcome}", proxy.Name, request.Name, reply.Succeeded is true ? $"ready at {disk?.MountPath}" : reply.Output?.LastOrDefault());
        }

        return new PrepareProxyDiskResultDto(reply.Succeeded is true, reply.Output ?? [], disk is null ? null : ToDto(disk));
    }

    /// <summary>
    /// Takes a repository disk out of use on the proxy (or lists how); refused while a repository of the catalog lies on it,
    /// and confirmed by its name. The data stays on the LUN.
    /// </summary>
    public async Task<PrepareProxyDiskResultDto> RemoveDiskAsync(Guid proxyId, string name, RemoveProxyDiskDto request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (proxy, connection) = await DisksConnectionAsync(proxyId, requireEnabled: true, cancellationToken).ConfigureAwait(false);
        var disk = connection.RepositoryDisks?.FirstOrDefault(d => d.Name == name)
                   ?? throw new ProxyRequestException($"Proxy {proxy.Name} has no repository disk named {name}.", StatusCodes.Status404NotFound);
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            var on = (await db.Repositories.Where(r => r.HostProxyId == proxyId).Select(r => new { r.Name, r.Path }).ToListAsync(cancellationToken).ConfigureAwait(false))
                .Where(r => OnDisk(r.Path, disk.MountPath)).ToList();
            if (on.Count > 0)
            {
                throw new ProxyRequestException(
                    $"Repository {string.Join(", ", on.Select(r => $"{r.Name} ({r.Path})"))} lies on repository disk {name}: remove it under Repositories first.", StatusCodes.Status409Conflict);
            }
        }

        if (!request.DryRun && !string.Equals(request.ConfirmName?.Trim(), name, StringComparison.Ordinal))
        {
            throw new ProxyRequestException($"To remove repository disk {name}, type its name to confirm.", StatusCodes.Status400BadRequest);
        }

        if (!request.DryRun)
        {
            logger.LogWarning("Proxy {Proxy}: removing repository disk {Name} ({Path}, LUN {Serial}); its data stays on the LUN.", proxy.Name, name, disk.MountPath, disk.Serial);
        }

        var reply = await DiskCommandAsync(connection, new ProxyAgentMessage { Type = ProxyMessageTypes.DiskRemove, DiskName = name, DryRun = request.DryRun }, TimeSpan.FromMinutes(5), cancellationToken)
            .ConfigureAwait(false);
        if (!request.DryRun && reply.Succeeded is true)
        {
            connection.RepositoryDisks = reply.RepositoryDisks ?? [];
            logger.LogInformation("Proxy {Proxy}: repository disk {Name} removed.", proxy.Name, name);
        }

        return new PrepareProxyDiskResultDto(reply.Succeeded is true, reply.Output ?? [], null);
    }

    /// <summary>Whether <paramref name="path"/> lies on the disk mounted at <paramref name="mountPath"/> ("/srv/backdafuckup/nas1", "Z:\").</summary>
    public static bool OnDisk(string path, string mountPath)
    {
        if (mountPath.Length >= 2 && mountPath[1] == ':')
        {
            return path.StartsWith(mountPath.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase) || string.Equals(path.TrimEnd('\\'), mountPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }

        var root = mountPath.TrimEnd('/');
        return path == root || path.StartsWith(root + "/", StringComparison.Ordinal);
    }

    /// <summary>
    /// Why a repository at <paramref name="path"/> on the proxy cannot be used now, as the proxy last reported its repository
    /// disks (not mounted, shut down after I/O errors, another file system); null when nothing is known against it.
    /// </summary>
    public string? RepositoryDiskProblem(Guid proxyId, string path) =>
        _connections.TryGetValue(proxyId, out var connection) && connection.RepositoryDisks?.FirstOrDefault(d => OnDisk(path, d.MountPath) && d.Problem is not null) is { } disk
            ? $"repository disk {disk.Name} on proxy {connection.Name}: {disk.Problem}"
            : null;

    /// <inheritdoc />
    public ProxyRepositoryLun? RepositoryLunOf(Guid proxyId, string path) =>
        _connections.TryGetValue(proxyId, out var connection) && connection.RepositoryDisks?.FirstOrDefault(d => OnDisk(path, d.MountPath)) is { TargetIqn.Length: > 0 } disk
            ? new ProxyRepositoryLun(disk.Name, disk.TargetIqn, disk.Portals ?? [])
            : null;

    /// <summary>The mount path of the proxy's repository disk <paramref name="path"/> lies on, or null.</summary>
    public string? RepositoryDiskOf(Guid proxyId, string path) =>
        _connections.TryGetValue(proxyId, out var connection) ? connection.RepositoryDisks?.FirstOrDefault(d => OnDisk(path, d.MountPath))?.MountPath : null;

    /// <summary>How often the server asks a connected proxy for its addresses and network interfaces.</summary>
    internal static TimeSpan NetworkPollInterval { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Keeps the proxy's addresses and interfaces current while it is connected: a card added, removed or readdressed on the
    /// machine counts for proxy and address choice, the console and the data path view within a minute, without a restart
    /// of the agent. An agent too old for the question keeps those of its hello until it takes the update.
    /// </summary>
    private async Task WatchNetworkAsync(ProxyConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(NetworkPollInterval, time, cancellationToken).ConfigureAwait(false);
                ProxyAgentMessage reply;
                try
                {
                    reply = await connection.CommandAsync(new ProxyAgentMessage { Type = ProxyMessageTypes.Network }, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
                }
                catch (IOException ex) when (ex.Message.Contains($"unknown command '{ProxyMessageTypes.Network}'", StringComparison.Ordinal))
                {
                    logger.LogDebug("Proxy {Proxy}: its agent ({Version}) does not report network changes; it keeps the addresses of its hello.", connection.Name, connection.Hello.AgentVersion);
                    return;
                }
                catch (Exception ex) when (ex is IOException or TimeoutException)
                {
                    logger.LogDebug("Proxy {Proxy}: its addresses could not be read: {Error}", connection.Name, ex.Message);
                    continue;
                }

                var addresses = reply.Addresses ?? [];
                var was = connection.Addresses ?? [];
                if (!addresses.Order(StringComparer.Ordinal).SequenceEqual(was.Order(StringComparer.Ordinal), StringComparer.Ordinal))
                {
                    var added = addresses.Except(was, StringComparer.Ordinal).ToList();
                    var gone = was.Except(addresses, StringComparer.Ordinal).ToList();
                    logger.LogInformation(
                        "Proxy {Proxy}: its addresses changed ({Added} added, {Gone} gone); now {Addresses}.", connection.Name,
                        added.Count > 0 ? string.Join(", ", added) : "none", gone.Count > 0 ? string.Join(", ", gone) : "none", addresses.Count > 0 ? string.Join(", ", addresses) : "none");
                }

                connection.Addresses = addresses;
                connection.Interfaces = reply.Interfaces ?? connection.Interfaces;
            }
        }
        catch (OperationCanceledException)
        {
            // Disconnected.
        }
    }

    /// <summary>How often the server asks a proxy with repository disks for their state.</summary>
    internal static TimeSpan DiskPollInterval { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Keeps the proxy's repository disks' state current while it is connected (a shut-down or unmounted disk shows at once).</summary>
    private async Task WatchDisksAsync(ProxyConnection connection, CancellationToken cancellationToken)
    {
        if (connection.Hello.Capabilities?.Contains(ProxyAgentProtocol.CapabilityRepositoryDisks) != true)
        {
            return;
        }

        try
        {
            while (true)
            {
                await Task.Delay(DiskPollInterval, time, cancellationToken).ConfigureAwait(false);
                if (connection.RepositoryDisks is not { Count: > 0 } before)
                {
                    continue;
                }

                try
                {
                    var reply = await connection.CommandAsync(new ProxyAgentMessage { Type = ProxyMessageTypes.DiskList }, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
                    var now = reply.RepositoryDisks ?? [];
                    foreach (var disk in now)
                    {
                        var was = before.FirstOrDefault(d => d.Name == disk.Name)?.Problem;
                        if (disk.Problem is { } problem && was != problem)
                        {
                            logger.LogWarning("Proxy {Proxy}: repository disk {Name} ({Path}): {Problem}", connection.Name, disk.Name, disk.MountPath, problem);
                        }
                        else if (disk.Problem is null && was is not null)
                        {
                            logger.LogInformation("Proxy {Proxy}: repository disk {Name} ({Path}) is usable again.", connection.Name, disk.Name, disk.MountPath);
                        }
                    }

                    connection.RepositoryDisks = now;
                }
                catch (Exception ex) when (ex is IOException or TimeoutException)
                {
                    logger.LogDebug("Proxy {Proxy}: its repository disks' state could not be read: {Error}", connection.Name, ex.Message);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Disconnected.
        }
    }

    private static (string Target, IReadOnlyList<string> Portals) TargetOf(string? targetIqn, IReadOnlyList<string>? portals)
    {
        var target = targetIqn?.Trim() ?? string.Empty;
        if (!(target.StartsWith("iqn.", StringComparison.Ordinal) || target.StartsWith("eui.", StringComparison.Ordinal) || target.StartsWith("naa.", StringComparison.Ordinal))
            || target.Any(char.IsWhiteSpace))
        {
            throw new ProxyRequestException($"\"{target}\" is no iSCSI target name (iqn.…, eui.… or naa.…).", StatusCodes.Status400BadRequest);
        }

        var list = (portals ?? []).Select(p => p.Trim()).Where(p => p.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (list.Count == 0 || list.Any(p => p.Any(char.IsWhiteSpace) || p.StartsWith('-')))
        {
            throw new ProxyRequestException("Name the target's portal: its address, or address:port.", StatusCodes.Status400BadRequest);
        }

        return (target, list);
    }

    private async Task<(ProxyEntity Proxy, ProxyConnection Connection)> DisksConnectionAsync(Guid proxyId, bool requireEnabled, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var proxy = await db.Proxies.AsNoTracking().FirstOrDefaultAsync(p => p.Id == proxyId, cancellationToken).ConfigureAwait(false)
            ?? throw new ProxyRequestException($"Proxy {proxyId} does not exist.", StatusCodes.Status404NotFound);
        if (requireEnabled && !proxy.RepositoryDisksEnabled)
        {
            throw new ProxyRequestException($"Proxy {proxy.Name} may not prepare repository disks: turn that on for it first.", StatusCodes.Status409Conflict);
        }

        if (!_connections.TryGetValue(proxyId, out var connection))
        {
            throw new ProxyRequestException($"Proxy {proxy.Name} is not connected.", StatusCodes.Status409Conflict);
        }

        if (connection.Hello.Capabilities?.Contains(ProxyAgentProtocol.CapabilityRepositoryDisks) != true)
        {
            throw new ProxyRequestException(
                $"The agent of proxy {proxy.Name} ({connection.Hello.AgentVersion}) cannot prepare repository disks yet; it gets that with its next update.", StatusCodes.Status409Conflict);
        }

        return (proxy, connection);
    }

    /// <summary>The targets an iSCSI tape library publishes at the portal, as the proxy sees them.</summary>
    public async Task<IReadOnlyList<ProxyTapeIscsiTargetDto>> DiscoverTapeIscsiAsync(Guid proxyId, string portal, CancellationToken cancellationToken)
    {
        var (proxy, connection) = await TapeIscsiConnectionAsync(proxyId, cancellationToken).ConfigureAwait(false);
        logger.LogInformation("Proxy {Proxy}: listing the iSCSI tape targets at {Portal}.", proxy.Name, portal);
        var reply = await DiskCommandAsync(connection, new ProxyAgentMessage { Type = ProxyMessageTypes.TapeIscsiDiscover, Portal = portal?.Trim() }, TimeSpan.FromMinutes(1), cancellationToken)
            .ConfigureAwait(false);
        return [.. (reply.TapeTargets ?? []).Select(ToDto)];
    }

    /// <summary>
    /// Connects (or disconnects) targets of an iSCSI tape library on the proxy, also at boot, or shows how: its changer
    /// and drives become tape devices of the proxy's machine, found by the next scan of the proxy as a tape host.
    /// </summary>
    public async Task<ProxyTapeIscsiResultDto> TapeIscsiAsync(Guid proxyId, ProxyTapeIscsiDto request, bool connect, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (proxy, connection) = await TapeIscsiConnectionAsync(proxyId, cancellationToken).ConfigureAwait(false);
        if (request.Targets is not { Count: > 0 })
        {
            throw new ProxyRequestException("Name the targets of the library (its changer and drives), as the portal lists them.", StatusCodes.Status400BadRequest);
        }

        if (!request.DryRun)
        {
            logger.LogWarning("Proxy {Proxy}: {Action} iSCSI tape targets {Targets} at {Portal}.", proxy.Name, connect ? "connecting" : "disconnecting", string.Join(", ", request.Targets), request.Portal);
        }

        var reply = await DiskCommandAsync(connection, new ProxyAgentMessage
        {
            Type = connect ? ProxyMessageTypes.TapeIscsiConnect : ProxyMessageTypes.TapeIscsiDisconnect, Portal = request.Portal?.Trim(), Targets = request.Targets, DryRun = request.DryRun,
        }, TimeSpan.FromMinutes(3), cancellationToken).ConfigureAwait(false);
        return new ProxyTapeIscsiResultDto(reply.Succeeded is true, reply.Output ?? [], [.. (reply.TapeTargets ?? []).Select(ToDto)]);
    }

    private async Task<(ProxyEntity Proxy, ProxyConnection Connection)> TapeIscsiConnectionAsync(Guid proxyId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var proxy = await db.Proxies.AsNoTracking().FirstOrDefaultAsync(p => p.Id == proxyId, cancellationToken).ConfigureAwait(false)
            ?? throw new ProxyRequestException($"Proxy {proxyId} does not exist.", StatusCodes.Status404NotFound);
        if (!proxy.TapeEnabled)
        {
            throw new ProxyRequestException($"Tape is off for proxy {proxy.Name}: turn it on first.", StatusCodes.Status409Conflict);
        }

        if (!_connections.TryGetValue(proxyId, out var connection))
        {
            throw new ProxyRequestException($"Proxy {proxy.Name} is not connected.", StatusCodes.Status409Conflict);
        }

        if (connection.Hello.Capabilities?.Contains(ProxyAgentProtocol.CapabilityTapeIscsi) != true)
        {
            throw new ProxyRequestException(
                $"The agent of proxy {proxy.Name} ({connection.Hello.AgentVersion}) cannot connect iSCSI tape libraries (on Windows: connect the targets as favorites in the iSCSI initiator; an older agent gets it with its next update).",
                StatusCodes.Status409Conflict);
        }

        return (proxy, connection);
    }

    private static ProxyTapeIscsiTargetDto ToDto(ProxyTapeIscsiTarget target) => new(target.Iqn, target.LoggedIn, target.AtBoot);

    private static async Task<ProxyAgentMessage> DiskCommandAsync(ProxyConnection connection, ProxyAgentMessage command, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            return await connection.CommandAsync(command, timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new ProxyRequestException(ex.Message, StatusCodes.Status409Conflict);
        }
        catch (TimeoutException ex)
        {
            throw new ProxyRequestException(ex.Message, StatusCodes.Status504GatewayTimeout);
        }
    }

    private static ProxyRepositoryDiskDto ToDto(ProxyRepositoryDisk disk) =>
        new(disk.Name, disk.Serial, disk.TargetIqn, disk.MountPath, disk.FileSystem, disk.Mounted, disk.TotalBytes, disk.FreeBytes, disk.Problem, disk.Portals);

    public async Task<ProxyDto> SetTapeAsync(Guid proxyId, bool enabled, CancellationToken cancellationToken)
    {
        ProxyEntity proxy;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            proxy = await db.Proxies.FirstOrDefaultAsync(p => p.Id == proxyId, cancellationToken).ConfigureAwait(false)
                ?? throw new ProxyRequestException($"Proxy {proxyId} does not exist.", StatusCodes.Status404NotFound);
            var host = TapeHostIds.Proxy(proxyId);
            if (!enabled && await db.TapeLibraries.Where(l => l.Host == host).Select(l => l.Name).ToListAsync(cancellationToken).ConfigureAwait(false) is { Count: > 0 } libraries)
            {
                throw new ProxyRequestException($"The libraries {string.Join(", ", libraries)} use the tape devices of proxy {proxy.Name}; remove them first.", StatusCodes.Status409Conflict);
            }

            proxy.TapeEnabled = enabled;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        logger.LogInformation("Proxy {Proxy}: tape turned {State}.", proxy.Name, enabled ? "on" : "off");
        if (!enabled)
        {
            tapeChannels.Disconnect(proxyId);
        }

        if (_connections.TryGetValue(proxyId, out var connection))
        {
            await SendTapeAsync(connection, enabled, cancellationToken).ConfigureAwait(false);
        }

        return ToDto(proxy);
    }

    /// <summary>
    /// Has the proxy open its repository connection (to create or import a repository on it) and waits for it; refused
    /// for a proxy that is offline or whose agent cannot hold repositories.
    /// </summary>
    public async Task<Storage.Remote.RepositoryCaller> EnsureRepositoryConnectionAsync(Guid proxyId, CancellationToken cancellationToken)
    {
        if (repositoryChannels.Caller(proxyId) is { } caller)
        {
            return caller;
        }

        if (!_connections.TryGetValue(proxyId, out var connection))
        {
            var name = await NameAsync(proxyId, cancellationToken).ConfigureAwait(false);
            throw new ProxyRequestException($"Proxy {name} is not connected: a repository on it needs it online.", StatusCodes.Status409Conflict);
        }

        if (connection.Hello.Capabilities?.Contains(ProxyAgentProtocol.CapabilityRepository) != true)
        {
            throw new ProxyRequestException(
                $"The agent of proxy {connection.Name} ({connection.Hello.AgentVersion}) cannot hold repositories yet; it gets that with its next update.", StatusCodes.Status409Conflict);
        }

        await SendRepositoriesAsync(connection, true, cancellationToken, listen: true).ConfigureAwait(false);
        try
        {
            return await repositoryChannels.WaitAsync(proxyId, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new ProxyRequestException(
                $"Proxy {connection.Name} did not open its repository connection within 30 s (does it reach this server on its port, and is its agent running?).", StatusCodes.Status504GatewayTimeout);
        }
    }

    /// <summary>A repository on the proxy was removed: with the last one gone, its agent closes the repository connection.</summary>
    public async Task RepositoryRemovedAsync(Guid proxyId, CancellationToken cancellationToken)
    {
        if (!await HostsRepositoriesAsync(proxyId, cancellationToken).ConfigureAwait(false) && _connections.TryGetValue(proxyId, out var connection))
        {
            await SendRepositoriesAsync(connection, false, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<bool> HostsRepositoriesAsync(Guid proxyId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Repositories.AnyAsync(r => r.HostProxyId == proxyId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> NameAsync(Guid proxyId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Proxies.Where(p => p.Id == proxyId).Select(p => p.Name).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) ?? proxyId.ToString();
    }

    /// <summary>
    /// Proxy to proxy (stage 5): the repository connection of a proxy that reads a disk for another proxy's repository; it
    /// is turned on for that (and stays on until the agent reconnects), the data port only where repositories are held.
    /// </summary>
    public async Task<Backdafuckup.Storage.Remote.RepositoryCaller> MoverConnectionAsync(Guid proxyId, CancellationToken cancellationToken)
    {
        if (repositoryChannels.Caller(proxyId) is { } caller)
        {
            return caller;
        }

        if (!_connections.TryGetValue(proxyId, out var connection))
        {
            throw new IOException($"Proxy {await NameAsync(proxyId, cancellationToken).ConfigureAwait(false)} is not connected.");
        }

        await SendRepositoriesAsync(connection, true, cancellationToken, listen: await HostsRepositoriesAsync(proxyId, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        try
        {
            return await repositoryChannels.WaitAsync(proxyId, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new IOException($"{connection.Describe()} did not open its repository connection within 30 s.");
        }
    }

    /// <summary>Where other proxies reach the proxy's data port (its addresses, the port, its TLS key), or why not.</summary>
    public (IReadOnlyList<string> Endpoints, string Pin)? DataPort(Guid proxyId, out string? why)
    {
        why = null;
        if (!_connections.TryGetValue(proxyId, out var connection))
        {
            why = "it is not connected";
            return null;
        }

        if (connection.Data is not { } data)
        {
            why = connection.Hello.Capabilities?.Contains(ProxyAgentProtocol.CapabilityProxyToProxy) == true
                ? "its data port is not open (see the proxy's log)"
                : $"its agent ({connection.Hello.AgentVersion}) has no data port yet";
            return null;
        }

        var addresses = connection.Addresses ?? [];
        if (addresses.Count == 0)
        {
            why = "it reported no addresses";
            return null;
        }

        return ([.. addresses.Select(a => a.Contains(':', StringComparison.Ordinal) ? $"[{a}]:{data.Port}" : $"{a}:{data.Port}")], data.Pin);
    }

    /// <summary>Tells the agent whether to keep its repository connection; agents without the role are left alone.</summary>
    /// <param name="afterHello">
    /// What the catalog said when the proxy connected. It gives way to a repository that is being created on the proxy
    /// since: its connection was asked for already, and an "off" after that would close it again.
    /// </param>
    private async Task SendRepositoriesAsync(ProxyConnection connection, bool enabled, CancellationToken cancellationToken, bool listen = false, bool afterHello = false)
    {
        if (!afterHello)
        {
            connection.RepositoriesAsked = true;
        }

        await Task.Yield();
        if (connection.Hello.Capabilities?.Contains(ProxyAgentProtocol.CapabilityRepository) != true)
        {
            return;
        }

        var entered = false;
        try
        {
            // One after the other, so that the agent hears them in this order.
            await connection.RepositoriesGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            entered = true;
            if (afterHello && connection.RepositoriesAsked)
            {
                return;
            }

            var reply = await connection.CommandAsync(
                new ProxyAgentMessage { Type = ProxyMessageTypes.Repositories, TapeEnabled = enabled, Listen = enabled && listen }, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            connection.Data = reply is { DataPort: { } port, DataKey: { Length: > 0 } key } ? (port, key) : null;
        }
        catch (OperationCanceledException)
        {
            // Disconnected meanwhile; it hears it again after its next hello.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogWarning("Proxy {Proxy} did not take its repository connection {State}: {Error}", connection.Name, enabled ? "on" : "off", ex.Message);
        }
        finally
        {
            if (entered)
            {
                connection.RepositoriesGate.Release();
            }
        }
    }

    /// <summary>Tells the agent whether tape is on; an agent without the tape role answers with an error, which is only logged.</summary>
    private async Task SendTapeAsync(ProxyConnection connection, bool enabled, CancellationToken cancellationToken)
    {
        await Task.Yield();
        if (connection.Hello.Capabilities?.Contains(ProxyAgentProtocol.CapabilityTape) != true)
        {
            if (enabled)
            {
                logger.LogWarning("Proxy {Proxy}: tape is on, but its agent ({Version}) has no tape role yet; it gets one with its next update.", connection.Name, connection.Hello.AgentVersion);
            }

            return;
        }

        try
        {
            await connection.CommandAsync(new ProxyAgentMessage { Type = ProxyMessageTypes.Tape, TapeEnabled = enabled }, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Disconnected meanwhile; it hears it again after its next hello.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogWarning("Proxy {Proxy} did not take tape {State}: {Error}", connection.Name, enabled ? "on" : "off", ex.Message);
        }
    }

    /// <summary>The proxies' gauges, once a proxy connected (the series are the proxies that connected since the server started).</summary>
    private void RegisterGauges()
    {
        if (Interlocked.Exchange(ref _gauges, 1) != 0)
        {
            return;
        }

        _meter.CreateObservableGauge(
            "bdfu_proxy_connected",
            () => _seen.Select(p => new System.Diagnostics.Metrics.Measurement<int>(_connections.ContainsKey(p.Key) ? 1 : 0, new KeyValuePair<string, object?>("proxy", p.Value))),
            description: "1 while a backup proxy is connected to this server, 0 once it is gone (proxies that connected since the server started).");
        _meter.CreateObservableGauge(
            "bdfu_proxy_repository_disk_up",
            () => _connections.Values.SelectMany(c => (c.RepositoryDisks ?? []).Select(d => new System.Diagnostics.Metrics.Measurement<int>(
                d.Mounted && d.Problem is null ? 1 : 0, new KeyValuePair<string, object?>("proxy", c.Name), new KeyValuePair<string, object?>("disk", d.Name)))),
            description: "1 while a repository disk of a connected proxy is mounted and answers, 0 when not (not mounted, shut down after I/O errors, another file system).");
        _meter.CreateObservableGauge(
            "bdfu_proxy_open_disks",
            () => _seen.Select(p => new System.Diagnostics.Metrics.Measurement<int>(
                OpenHandles(p.Key), new KeyValuePair<string, object?>("proxy", p.Value))),
            description: "Disks the server has open on a backup proxy now (hot-added disks being read or written).");
    }

    /// <summary>A tunnel the proxy opened for a stream the server asked for; false when the stream or token is unknown.</summary>
    internal bool TryClaimTunnel(Guid proxyId, Guid streamId, string? authorization, out PendingTunnel tunnel)
    {
        tunnel = null!;
        if (!_tunnels.TryGetValue(streamId, out var pending) || pending.ProxyId != proxyId || Bearer(authorization) is not { } token
            || !CryptographicOperations.FixedTimeEquals(pending.TokenHash, Hash(token)) || !_tunnels.TryRemove(streamId, out _))
        {
            return false;
        }

        tunnel = pending;
        return true;
    }

    public IReadOnlyList<ProxyInfo> Connected() =>
        [.. _connections.Values.Select(c => new ProxyInfo(c.ProxyId, c.Name, c.Hello.HostName, c.Hello.SmbiosUuid, c.Hello.BiosSerial, c.Hello.Capabilities ?? [], c.Hello.InitiatorName, c.Hello.SanRefusal,
            ProxyPlatforms.Of(c.Hello.Platform), c.Automatic, c.Interfaces, c.Addresses, c.RemoteAddress, c.ServerAddress, c.Managed))];

    /// <summary>The connected host agents with the Hyper-V capability and the host each reported.</summary>
    public IReadOnlyList<Core.HyperV.HyperVHostAgent> Hosts() =>
        [.. _connections.Values
            .Where(c => c.Hello.HyperVHost is not null && (c.Hello.Capabilities ?? []).Contains(ProxyCapabilities.HyperV))
            .Select(c => new Core.HyperV.HyperVHostAgent(c.ProxyId, c.Name, c.Hello.HyperVHost!) { Capabilities = c.Hello.Capabilities ?? [] })];

    public async Task<Core.HyperV.HyperVResult> RunAsync(Guid proxyId, Core.HyperV.HyperVCommand command, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var connection = _connections.GetValueOrDefault(proxyId)
            ?? throw new InvalidOperationException($"Host agent {proxyId} is not connected.");
        var reply = await connection.CommandAsync(new ProxyAgentMessage { Type = ProxyMessageTypes.HyperV, HyperV = command }, timeout, cancellationToken).ConfigureAwait(false);
        return reply.HyperVResult ?? new Core.HyperV.HyperVResult();
    }

    public Task<IProxyDisk> OpenFileAsync(Guid proxyId, string path, Core.HyperV.VhdxCreateRequest? create, CancellationToken cancellationToken) =>
        OpenVhdxAsync(proxyId, path, create, update: false, cancellationToken);

    public Task<IProxyDisk> UpdateFileAsync(Guid proxyId, string path, CancellationToken cancellationToken) =>
        OpenVhdxAsync(proxyId, path, null, update: true, cancellationToken);

    private async Task<IProxyDisk> OpenVhdxAsync(Guid proxyId, string path, Core.HyperV.VhdxCreateRequest? create, bool update, CancellationToken cancellationToken)
    {
        var connection = _connections.GetValueOrDefault(proxyId)
            ?? throw new InvalidOperationException($"Host agent {proxyId} is not connected.");
        var handle = Guid.NewGuid().ToString("N");
        var device = (await connection.CommandAsync(
                new ProxyAgentMessage
                {
                    Type = ProxyMessageTypes.Open, Handle = handle, Path = path, Format = ProxyAgentClient.VhdxFormat, Create = create, Update = update ? true : null,
                    Writable = create is not null || update,
                },
                TimeSpan.FromSeconds(120), cancellationToken)
            .ConfigureAwait(false)).Device ?? throw new InvalidDataException($"{connection.Describe()} opened {path} without describing it.");
        _liveHandles[handle] = proxyId;
        return new ProxyDisk(this, connection, handle, device);
    }

    public async Task LoginIscsiAsync(Guid proxyId, IReadOnlyList<string> portals, string targetIqn, CancellationToken cancellationToken)
    {
        var connection = _connections.GetValueOrDefault(proxyId)
            ?? throw new InvalidOperationException($"Proxy {proxyId} is not connected.");
        if (connection.Hello.Capabilities?.Contains(ProxyAgentProtocol.CapabilitySan) != true)
        {
            throw new InvalidOperationException($"Proxy {connection.Name} has no SAN access: {connection.Hello.SanRefusal?.Replace("\n", "; ", StringComparison.Ordinal) ?? "its agent does not offer it"}.");
        }

        // The agent tests each portal in seconds, then gives each that answers a bounded discovery and login.
        var limit = TimeSpan.FromSeconds(30) + (IscsiadmInitiator.DiscoveryTimeout + IscsiadmInitiator.LoginTimeout + TimeSpan.FromSeconds(10)) * Math.Max(1, portals.Count);
        await connection.CommandAsync(new ProxyAgentMessage { Type = ProxyMessageTypes.IscsiLogin, Portals = portals, TargetIqn = targetIqn }, limit, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task RescanAsync(Guid proxyId, CancellationToken cancellationToken)
    {
        if (_connections.GetValueOrDefault(proxyId) is not { } connection)
        {
            return;
        }

        try
        {
            await connection.CommandAsync(new ProxyAgentMessage { Type = ProxyMessageTypes.Rescan }, TimeSpan.FromSeconds(90), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or IOException)
        {
            logger.LogWarning("Proxy {Proxy} did not rescan its storage: {Error}", connection.Name, ex.Message);
        }
    }

    public async Task<ProxyIscsiReach?> ProbeIscsiAsync(Guid proxyId, IReadOnlyList<string> portals, CancellationToken cancellationToken)
    {
        if (_connections.GetValueOrDefault(proxyId) is not { } connection || connection.Hello.Capabilities?.Contains(ProxyAgentProtocol.CapabilitySan) != true)
        {
            return null;
        }

        try
        {
            var reply = await connection.CommandAsync(new ProxyAgentMessage { Type = ProxyMessageTypes.IscsiProbe, Portals = portals },
                IscsiadmInitiator.ConnectTimeout + TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            return reply.PortalReach is { } reach
                ? new ProxyIscsiReach([.. reach.Where(r => r.Reachable).Select(r => r.Portal)], [.. reach.Where(r => !r.Reachable).Select(r => $"{r.Portal} ({r.Error})")], reply.Addresses ?? [])
                : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or IOException)
        {
            // An agent from before the probe answers "unknown command"; it updates itself to this server's package.
            logger.LogDebug("Proxy {Proxy} did not answer the iSCSI probe: {Error}", connection.Name, ex.Message);
            return null;
        }
    }

    public async Task<IProxyDisk> AttachAsync(Guid proxyId, string serial, long sizeBytes, bool writable, CancellationToken cancellationToken)
    {
        var connection = _connections.GetValueOrDefault(proxyId)
            ?? throw new InvalidOperationException($"Proxy {proxyId} is not connected.");
        var device = (await connection.CommandAsync(
            new ProxyAgentMessage { Type = ProxyMessageTypes.WaitDevice, Serial = serial, SizeBytes = sizeBytes, TimeoutMs = (int)DeviceWait.TotalMilliseconds },
            DeviceWait + TimeSpan.FromSeconds(30), cancellationToken)
            .ConfigureAwait(false)).Device ?? throw new InvalidDataException($"{connection.Describe()} answered wait-device without a device.");
        var handle = Guid.NewGuid().ToString("N");
        await connection.CommandAsync(new ProxyAgentMessage { Type = ProxyMessageTypes.Open, Handle = handle, Path = device.Path, Writable = writable }, TimeSpan.FromSeconds(60), cancellationToken)
            .ConfigureAwait(false);
        _liveHandles[handle] = proxyId;
        return new ProxyDisk(this, connection, handle, device);
    }

    /// <summary>A tunnel the proxy opens itself when a command tells it (instant recovery on a Hyper-V host); its stream once it connected.</summary>
    public Core.HyperV.HyperVTunnel ExpectTunnel(Guid proxyId)
    {
        var streamId = Guid.NewGuid();
        var token = NewSecret("bdfupt_");
        var pending = new PendingTunnel(proxyId, Hash(token));
        _tunnels[streamId] = pending;
        return new Core.HyperV.HyperVTunnel(streamId, token, pending.Socket.Task, () => _tunnels.TryRemove(streamId, out _));
    }

    /// <summary>Asks the proxy to open a tunnel for the handle and returns its stream once the proxy connected.</summary>
    private async Task<Stream> OpenTunnelAsync(ProxyConnection connection, string handle, CancellationToken cancellationToken)
    {
        var streamId = Guid.NewGuid();
        var token = NewSecret("bdfupt_");
        var pending = new PendingTunnel(connection.ProxyId, Hash(token));
        _tunnels[streamId] = pending;
        try
        {
            await connection.CommandAsync(new ProxyAgentMessage { Type = ProxyMessageTypes.Tunnel, Handle = handle, StreamId = streamId, Token = token }, TunnelTimeout, cancellationToken)
                .ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TunnelTimeout);
            try
            {
                return await pending.Socket.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"{connection.Describe()} did not open its tunnel within {TunnelTimeout.TotalSeconds:0} s (can it reach this server's address?).");
            }
        }
        finally
        {
            _tunnels.TryRemove(streamId, out _);
        }
    }

    private void Disconnect(Guid proxyId)
    {
        if (_connections.TryGetValue(proxyId, out var connection))
        {
            try
            {
                connection.Stop.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // It ended meanwhile.
            }
        }
    }

    private async Task RecordAsync(Guid proxyId, ProxyAgentMessage? hello, string? remote)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
            var now = time.GetUtcNow();
            if (hello is null)
            {
                await db.Proxies.Where(p => p.Id == proxyId).ExecuteUpdateAsync(s => s.SetProperty(p => p.LastSeenUtc, now), CancellationToken.None).ConfigureAwait(false);
                return;
            }

            await db.Proxies.Where(p => p.Id == proxyId).ExecuteUpdateAsync(
                s => s.SetProperty(p => p.LastSeenUtc, now).SetProperty(p => p.HostName, hello.HostName).SetProperty(p => p.AgentVersion, hello.AgentVersion)
                    .SetProperty(p => p.Platform, ProxyPlatforms.Of(hello.Platform))
                    .SetProperty(p => p.LastAddress, remote).SetProperty(p => p.SmbiosUuid, hello.SmbiosUuid).SetProperty(p => p.BiosSerial, hello.BiosSerial),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or Npgsql.NpgsqlException)
        {
            logger.LogWarning(ex, "Recording the contact of proxy {Proxy} failed.", proxyId);
        }
    }

    private ProxyDto ToDto(ProxyEntity proxy)
    {
        var connection = _connections.GetValueOrDefault(proxy.Id);
        var hello = connection?.Hello;
        return new ProxyDto(
            proxy.Id, proxy.Name, connection is not null, proxy.KeyHash is not null, hello?.HostName ?? proxy.HostName, hello?.AgentVersion ?? proxy.AgentVersion,
            hello?.SmbiosUuid ?? proxy.SmbiosUuid, connection?.Addresses ?? [], hello?.Capabilities ?? [], hello?.Devices?.Count ?? 0,
            connection is not null ? time.GetUtcNow() : proxy.LastSeenUtc, proxy.LastAddress, proxy.CreatedUtc, proxy.InstallTokenExpiresUtc, hello?.InitiatorName, hello?.SanRefusal,
            hello is not null ? ProxyPlatforms.Of(hello.Platform) : proxy.Platform, proxy.TapeEnabled, tapeChannels.Connection(proxy.Id) is not null,
            proxy.RepositoryDisksEnabled, (connection?.RepositoryDisks ?? hello?.RepositoryDisks)?.Select(ToDto).ToList(), proxy.ExcludeFromAutomatic,
            proxy.ManagedConnectionId, proxy.ManagedState);
    }

    /// <summary>The install answer: the enroll command, and the one-liner and script when the server has an agent package.</summary>
    private ProxyInstallDto Install(ProxyEntity proxy, string url, string token)
    {
        var script = Script(proxy, url, token);
        var windows = WindowsScript(proxy, url, token);
        var pins = settings.ServerPins();
        return new ProxyInstallDto(ToDto(proxy), token, Command(proxy, url, token),
            script is null ? null : ProxyInstallScript.OneLiner(url, proxy.Id, token, pins), script,
            windows is null ? null : ProxyWindowsInstall.OneLiner(url, proxy.Id, token, pins), windows, ProxyWindowsInstall.Command(url, proxy.Id, token, pins));
    }

    /// <summary>The Windows installer for the proxy, or null when the package has no Windows agent.</summary>
    private string? WindowsScript(ProxyEntity proxy, string url, string token) =>
        package.Program(ProxyPlatforms.Windows) is { } program
            ? ProxyWindowsInstall.Build(proxy.Name, proxy.Id, url, token, settings.ServerPins(), program.Version, program.Sha256,
                proxy.InstallTokenExpiresUtc ?? time.GetUtcNow(), time.GetUtcNow())
            : null;

    /// <summary>The Windows installer script (install.ps1), for the one-liner: authenticated with the install token.</summary>
    public async Task<string> WindowsInstallScriptAsync(Guid proxyId, string? authorization, CancellationToken cancellationToken)
    {
        var (proxy, token) = await InstallTokenAsync(proxyId, authorization, cancellationToken).ConfigureAwait(false);
        return WindowsScript(proxy, await ServerUrlAsync(cancellationToken).ConfigureAwait(false), token)
            ?? throw new ProxyRequestException("This server has no Windows proxy agent (backdafuckup-proxy.exe) in its package; build it with scripts/build-proxy.sh.", StatusCodes.Status404NotFound);
    }

    /// <summary>The installer script for the proxy, or null when the server has no complete agent package.</summary>
    private string? Script(ProxyEntity proxy, string url, string token)
    {
        var unit = Path.Combine(package.Directory, "backdafuckup-proxy.service");
        return package.Program() is { } program && File.Exists(unit)
            ? ProxyInstallScript.Build(proxy.Name, proxy.Id, url, token, settings.ServerPins(), program.Version, program.Sha256, File.ReadAllText(unit),
                proxy.InstallTokenExpiresUtc ?? time.GetUtcNow(), time.GetUtcNow())
            : null;
    }

    /// <summary>
    /// The installer script, for the install token the request carries (<c>curl … | sudo bash</c>). The token is not spent:
    /// the enrollment at the end of the script spends it.
    /// </summary>
    public async Task<string> InstallScriptAsync(Guid proxyId, string? authorization, CancellationToken cancellationToken)
    {
        var (proxy, token) = await InstallTokenAsync(proxyId, authorization, cancellationToken).ConfigureAwait(false);
        return Script(proxy, await ServerUrlAsync(cancellationToken).ConfigureAwait(false), token)
            ?? throw new ProxyRequestException("This server has no complete proxy agent package (program and systemd unit); build it with scripts/build-proxy.sh.", StatusCodes.Status404NotFound);
    }

    /// <summary>Checks the install token the request carries for a download of the installer; throws 401 otherwise.</summary>
    public async Task CheckInstallTokenAsync(Guid proxyId, string? authorization, CancellationToken cancellationToken) =>
        await InstallTokenAsync(proxyId, authorization, cancellationToken).ConfigureAwait(false);

    private async Task<(ProxyEntity Proxy, string Token)> InstallTokenAsync(Guid proxyId, string? authorization, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var proxy = await db.Proxies.AsNoTracking().FirstOrDefaultAsync(p => p.Id == proxyId, cancellationToken).ConfigureAwait(false);
        var token = Bearer(authorization);
        if (proxy?.InstallTokenHash is not { } expected || token is null || !CryptographicOperations.FixedTimeEquals(expected, Hash(token)))
        {
            throw new ProxyRequestException("Unknown proxy or wrong install token (create a new one under Backup Infrastructure → Backup Proxies).", StatusCodes.Status401Unauthorized);
        }

        if (proxy.InstallTokenExpiresUtc is { } expiry && expiry < time.GetUtcNow())
        {
            throw new ProxyRequestException($"The install token of proxy {proxy.Name} expired at {expiry:u}; renew it under Backup Infrastructure → Backup Proxies.", StatusCodes.Status401Unauthorized);
        }

        return (proxy, token);
    }

    private string Command(ProxyEntity proxy, string url, string token) =>
        $"backdafuckup-proxy enroll --server {url} --proxy {proxy.Id:D} --token {token} --pins {string.Join(",", settings.ServerPins())}";

    private async Task<string> ServerUrlAsync(CancellationToken cancellationToken) =>
        await settings.GetServerUrlAsync(cancellationToken).ConfigureAwait(false) is { Length: > 0 } url
            ? url.TrimEnd('/') + "/"
            : throw new ProxyRequestException("Set the address under which agents reach this server first (Guest Agents → Settings → server address).", StatusCodes.Status409Conflict);

    private static string? Bearer(string? authorization)
    {
        const string Scheme = "Bearer ";
        return authorization is not null && authorization.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase) ? authorization[Scheme.Length..].Trim() : null;
    }

    private static byte[] Hash(string secret) => SHA256.HashData(Encoding.UTF8.GetBytes(secret));

    private static string NewSecret(string prefix) => prefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>A tunnel the server asked for: the proxy proves itself with the token; the endpoint hands over its socket.</summary>
    internal sealed class PendingTunnel(Guid proxyId, byte[] tokenHash)
    {
        public Guid ProxyId { get; } = proxyId;

        public byte[] TokenHash { get; } = tokenHash;

        public TaskCompletionSource<Stream> Socket { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>A disk opened on a proxy; disposing releases it and removes it from the proxy's kernel.</summary>
    private sealed class ProxyDisk(ProxyAgents owner, ProxyConnection connection, string handle, ProxyDevice device) : IProxyDisk
    {
        private int _released;

        public string Description => $"{connection.Describe()} {device.Path}";

        public long SizeBytes => device.SizeBytes;

        public ProxyDiskLocation? Location => new(connection.ProxyId, connection.Name, handle);

        public async Task<IDiskReader> OpenReaderAsync(int connections, int maxInFlightPerConnection, CancellationToken cancellationToken)
        {
            var pool = await NbdConnectionPool.CreateAsync(
                async ct => await NbdClient.ConnectAsync(
                    await owner.OpenTunnelAsync(owner.Current(connection), handle, ct).ConfigureAwait(false),
                    new NbdConnectOptions { Host = Description, ExportName = handle, TlsMode = NbdTlsMode.Disabled, MaxInFlight = maxInFlightPerConnection, ConnectTimeout = TimeSpan.FromSeconds(30) },
                    ct).ConfigureAwait(false),
                connections, maxInFlightPerConnection, cancellationToken).ConfigureAwait(false);
            return new ProxyNbdReader(pool, "hotadd", connections * maxInFlightPerConnection);
        }

        public async Task<IDiskBlockWriter> OpenWriterAsync(int connections, int maxInFlightPerConnection, CancellationToken cancellationToken)
        {
            var pool = await NbdConnectionPool.CreateAsync(
                async ct => await NbdClient.ConnectAsync(
                    await owner.OpenTunnelAsync(owner.Current(connection), handle, ct).ConfigureAwait(false),
                    new NbdConnectOptions { Host = Description, ExportName = handle, TlsMode = NbdTlsMode.Disabled, MaxInFlight = maxInFlightPerConnection, ConnectTimeout = TimeSpan.FromSeconds(30) },
                    ct).ConfigureAwait(false),
                connections, maxInFlightPerConnection, cancellationToken).ConfigureAwait(false);
            return new ProxyNbdWriter(pool, connections * maxInFlightPerConnection);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return;
            }

            try
            {
                await owner.Current(connection).CommandAsync(new ProxyAgentMessage { Type = ProxyMessageTypes.Release, Handle = handle, DeleteDevice = true }, TimeSpan.FromSeconds(60), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            finally
            {
                // Released or not: a handle the agent still holds is released at its next hello.
                owner._liveHandles.TryRemove(handle, out _);
            }
        }
    }
}

/// <summary>One live control connection: commands go out with an id, replies come back with it.</summary>
internal sealed class ProxyConnection(Guid proxyId, string name, WebSocket socket, ProxyAgentMessage hello, CancellationTokenSource stop)
{
    private readonly ConcurrentDictionary<long, TaskCompletionSource<ProxyAgentMessage>> _pending = new();
    private readonly SemaphoreSlim _send = new(1, 1);
    private long _nextId;

    public Guid ProxyId { get; } = proxyId;

    public string Name { get; } = name;

    public ProxyAgentMessage Hello { get; } = hello;

    /// <summary>Orders what the agent is told about its repository connection.</summary>
    public SemaphoreSlim RepositoriesGate { get; } = new(1, 1);

    /// <summary>The repository connection was turned on or off for a reason of its own since the hello.</summary>
    public volatile bool RepositoriesAsked;

    /// <summary>The proxy's repository disks as last reported (the hello, then every disk list or preparation).</summary>
    public IReadOnlyList<ProxyRepositoryDisk>? RepositoryDisks { get; set; } = hello.RepositoryDisks;

    /// <summary>The machine's addresses as last reported (the hello, then every <see cref="ProxyMessageTypes.Network"/> answer).</summary>
    public IReadOnlyList<string>? Addresses { get; set; } = hello.Addresses;

    /// <summary>The machine's network interfaces as last reported, like <see cref="Addresses"/>.</summary>
    public IReadOnlyList<HostInterface>? Interfaces { get; set; } = hello.Interfaces;

    /// <summary>Whether automatic proxy selection may pick it (the proxy's setting, kept current while it is connected).</summary>
    public bool Automatic { get; set; } = true;

    /// <summary>A managed proxy VM: no automatic selection, only its broker hands it out.</summary>
    public bool Managed { get; init; }

    /// <summary>The proxy's address as this server sees the control connection.</summary>
    public string? RemoteAddress { get; init; }

    /// <summary>This server's address the control connection came in on.</summary>
    public string? ServerAddress { get; init; }

    /// <summary>The data port the agent opened for other proxies (stage 5), and its TLS key; null: none.</summary>
    public (int Port, string Pin)? Data { get; set; }

    public CancellationTokenSource Stop { get; } = stop;

    public string Describe() => $"proxy {Name} (host {Hello.HostName})";

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await ProxyAgentProtocol.ReceiveAsync(socket, cancellationToken).ConfigureAwait(false) is { } message)
            {
                if (message.Type == ProxyMessageTypes.Reply && _pending.TryRemove(message.Id, out var waiting))
                {
                    waiting.TrySetResult(message);
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or InvalidDataException or System.Text.Json.JsonException)
        {
            // The connection ended; the commands still waiting fail below.
        }
        finally
        {
            foreach (var waiting in _pending.Values)
            {
                waiting.TrySetException(new IOException($"{Describe()} disconnected while a command was running."));
            }

            _pending.Clear();
        }
    }

    /// <summary>Sends a command and waits for its reply; an error reply throws with the proxy's message.</summary>
    public async Task<ProxyAgentMessage> CommandAsync(ProxyAgentMessage command, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref _nextId);
        var reply = new TaskCompletionSource<ProxyAgentMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = reply;
        try
        {
            await ProxyAgentProtocol.SendAsync(socket, _send, command with { Id = id }, cancellationToken).ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout);
            ProxyAgentMessage answer;
            try
            {
                answer = await reply.Task.WaitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"{Describe()} did not answer {command.Type} within {timeout.TotalSeconds:0} s.");
            }

            return answer.Error is { } error ? throw new IOException($"{Describe()}: {command.Type} failed: {error}") : answer;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }
}
