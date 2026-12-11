using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;
using Backdafuckup.Core.Proxies;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Proxies;

/// <summary>Timings of managed proxy VMs (tests shorten them).</summary>
public sealed class ManagedProxyOptions
{
    /// <summary>How long a new proxy VM may take from power-on to a connected agent.</summary>
    public TimeSpan EnrollTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>How long a ready proxy that is not connected gets before it is replaced (a host may be rebooting).</summary>
    public TimeSpan ReconnectWait { get; set; } = TimeSpan.FromMinutes(2);

    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);

    public TimeSpan SweepInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>How often the vCenters are searched for marked VMs without a record (and for templates of older images).</summary>
    public TimeSpan OrphanInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>A record still deploying or starting after this long was left by a crash.</summary>
    public TimeSpan StaleDeploy { get; set; } = TimeSpan.FromMinutes(30);
}

/// <summary>
/// Managed proxy VMs (spec 2026-12-10-1653): hands a run a proxy VM in its cluster, deploying one when there is none
/// (template, seed, clone, enrollment), counts the runs that use each, and removes them: on request, per run after the
/// grace time, when the settings drop them, and what a crash left behind. The proxy record is the ledger: it is written
/// before the clone, and the VMs carry its id.
/// </summary>
public sealed class ManagedProxyBroker(
    IDbContextFactory<AppDbContext> dbFactory, ConnectionManager connections, ProxyAgents proxies, ManagedProxyImages images, TimeProvider time,
    ManagedProxyOptions options, ILogger<ManagedProxyBroker> logger) : IManagedProxyBroker
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, int> _leases = new();
    /// <summary>Proxies being deployed or removed, with their vCenter connection.</summary>
    private readonly ConcurrentDictionary<Guid, Guid> _busy = new();

    /// <summary>Runs using the proxy now.</summary>
    public int Leases(Guid proxyId) => _leases.GetValueOrDefault(proxyId);

    public async Task<IManagedProxyLease?> AcquireAsync(Guid connectionId, ManagedProxyNeed need, IOperationLog log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(need);
        ArgumentNullException.ThrowIfNull(log);
        var config = await ConfigAsync(connectionId, cancellationToken).ConfigureAwait(false);
        if (config is not { Enabled: true })
        {
            return null;
        }

        if (config.PlacementFor(need.ComputeResourceId) is not { } placement)
        {
            log.Info($"Managed proxy VMs are on for this vCenter connection, but have no placement for cluster {need.ComputeResourceId ?? "(unknown)"}.");
            return null;
        }

        var gate = Gate(connectionId, placement.ComputeResourceId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var existing in await ManagedAsync(connectionId, placement.ComputeResourceId, cancellationToken).ConfigureAwait(false))
            {
                if (existing.ManagedState != ManagedProxyStates.Ready || _busy.ContainsKey(existing.Id))
                {
                    continue;
                }

                if (await WaitOnlineAsync(existing.Id, options.ReconnectWait, cancellationToken).ConfigureAwait(false))
                {
                    log.Info($"Managed proxy {existing.Name} serves {need.Purpose}.");
                    return await LeaseAsync(existing.Id, existing.Name, cancellationToken).ConfigureAwait(false);
                }

                if (Leases(existing.Id) > 0)
                {
                    continue;
                }

                log.Warning($"Managed proxy {existing.Name} has not connected for {Minutes(options.ReconnectWait)}; it is removed and a new one deployed.");
                try
                {
                    await RemoveCoreAsync(connectionId, existing, log, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.Warning($"Managed proxy {existing.Name} could not be removed ({ex.Message}); the cleanup tries again later.");
                }
            }

            var (id, name) = await DeployAsync(connectionId, config, placement, need, log, cancellationToken).ConfigureAwait(false);
            return await LeaseAsync(id, name, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Removes a managed proxy VM and its record (a request from the console); refused while a run uses it.</summary>
    public async Task RemoveAsync(Guid proxyId, IOperationLog log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(log);
        var proxy = await ProxyAsync(proxyId, cancellationToken).ConfigureAwait(false)
                    ?? throw new ProxyRequestException($"Proxy {proxyId} does not exist.", StatusCodes.Status404NotFound);
        if (proxy.ManagedConnectionId is not { } connectionId)
        {
            throw new ProxyRequestException($"Proxy {proxy.Name} is not a managed proxy VM.");
        }

        if (Leases(proxyId) > 0 || proxies.OpenHandles(proxyId) > 0)
        {
            throw new ProxyRequestException($"Managed proxy {proxy.Name} serves a running session; remove it after the session.", StatusCodes.Status409Conflict);
        }

        if (_busy.ContainsKey(proxyId))
        {
            throw new ProxyRequestException($"Managed proxy {proxy.Name} is being deployed or removed now.", StatusCodes.Status409Conflict);
        }

        var gate = Gate(connectionId, proxy.ManagedComputeResourceId ?? string.Empty);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RemoveCoreAsync(connectionId, proxy, log, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// One round of cleanup: per-run proxies past their grace time, proxies the settings no longer want, records a crash
    /// left in deploying or removing; with <paramref name="orphans"/>, also marked VMs without a record and templates of
    /// older images.
    /// </summary>
    public async Task SweepAsync(bool orphans, CancellationToken cancellationToken)
    {
        var log = new LoggerLog(logger);
        List<ProxyEntity> managed;
        Dictionary<Guid, ManagedProxyConfig?> configs;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            managed = await db.Proxies.AsNoTracking().Where(p => p.ManagedConnectionId != null).ToListAsync(cancellationToken).ConfigureAwait(false);
            configs = await db.Connections.AsNoTracking().Where(c => c.Kind == HypervisorKind.VSphere)
                .ToDictionaryAsync(c => c.Id, c => c.ManagedProxies, cancellationToken).ConfigureAwait(false);
        }

        var now = time.GetUtcNow();
        foreach (var proxy in managed)
        {
            var connectionId = proxy.ManagedConnectionId!.Value;
            if (_busy.ContainsKey(proxy.Id) || Leases(proxy.Id) > 0 || proxies.OpenHandles(proxy.Id) > 0)
            {
                continue;
            }

            var reason = Unwanted(proxy, configs.TryGetValue(connectionId, out var config) ? config : null, configs.ContainsKey(connectionId), now);
            if (reason is null)
            {
                continue;
            }

            var gate = Gate(connectionId, proxy.ManagedComputeResourceId ?? string.Empty);
            if (!await gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            try
            {
                if (Leases(proxy.Id) > 0)
                {
                    continue;
                }

                logger.LogInformation("Removing managed proxy {Proxy}: {Reason}.", proxy.Name, reason);
                await RemoveCoreAsync(connectionId, proxy, log, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Managed proxy {Proxy} could not be removed: {Message}", proxy.Name, ex.Message);
            }
            finally
            {
                gate.Release();
            }
        }

        if (orphans)
        {
            foreach (var (connectionId, config) in configs.Where(c => c.Value is not null))
            {
                try
                {
                    await RemoveOrphansAsync(connectionId, config!, log, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "The vCenter of connection {Connection} could not be searched for leftover proxy VMs: {Message}", connectionId, ex.Message);
                }
            }
        }
    }

    /// <summary>Why a managed proxy should go now, or null.</summary>
    internal string? Unwanted(ProxyEntity proxy, ManagedProxyConfig? config, bool connectionExists, DateTimeOffset now)
    {
        if (!connectionExists)
        {
            return "its vCenter connection was removed";
        }

        if (proxy.ManagedState is ManagedProxyStates.Deploying or ManagedProxyStates.Starting)
        {
            return proxy.CreatedUtc + options.StaleDeploy < now ? "its deployment did not finish (the server stopped during it)" : null;
        }

        if (proxy.ManagedState == ManagedProxyStates.Removing)
        {
            return "its removal did not finish";
        }

        if (config is not { Enabled: true })
        {
            return "managed proxy VMs are off for its vCenter connection";
        }

        if (config.PlacementFor(proxy.ManagedComputeResourceId) is null)
        {
            return "its cluster has no placement any more";
        }

        return config.Lifecycle == ManagedProxyLifecycle.PerRun && (proxy.ManagedLastUsedUtc ?? proxy.CreatedUtc) + TimeSpan.FromMinutes(config.GraceMinutes) <= now
            ? $"no run used it for {config.GraceMinutes} minute(s)"
            : null;
    }

    private async Task<(Guid Id, string Name)> DeployAsync(
        Guid connectionId, ManagedProxyConfig config, ManagedProxyPlacement placement, ManagedProxyNeed need, IOperationLog log, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        var image = await images.EnsureAsync(log, cancellationToken).ConfigureAwait(false);
        string? address = null;
        if (!placement.Network.Dhcp)
        {
            address = await FreeAddressAsync(placement.Network, cancellationToken).ConfigureAwait(false)
                      ?? throw new InvalidOperationException(
                          $"Every address of the managed proxy placement for cluster {placement.ComputeResourceId} is taken by another managed proxy VM; add addresses or remove one.");
        }

        var (proxyId, name, command) = await proxies.CreateManagedAsync(config.NamePrefix, connectionId, placement.ComputeResourceId, address, image.Version, cancellationToken)
            .ConfigureAwait(false);
        _busy[proxyId] = connectionId;
        log.Info($"No proxy VM of this vCenter can serve {need.Purpose}: deploying managed proxy {name} in cluster {placement.ComputeResourceId} " +
                 $"({(address is null ? "DHCP" : address)}).");
        ManagedProxyVm? vm = null;
        string? seedLeft = null;
        try
        {
            var seed = ManagedProxySeed.Build(proxyId, name, command, config, placement.Network, address);
            var session = await connections.OpenAsync(connectionId, cancellationToken).ConfigureAwait(false);
            await using (session.ConfigureAwait(false))
            {
                var platform = Platform(session);
                vm = await platform.DeployManagedProxyAsync(new ManagedProxyDeployment(proxyId, name, placement, config.Cpus, config.MemoryMb, config.DiskGb, seed), image, log, cancellationToken)
                    .ConfigureAwait(false);
                await UpdateAsync(proxyId, p =>
                {
                    p.ManagedVmId = vm.VmId;
                    p.ManagedSeedFile = vm.SeedFile;
                    p.ManagedDatacenterId = vm.DatacenterId;
                    p.ManagedState = ManagedProxyStates.Starting;
                }, cancellationToken).ConfigureAwait(false);
                seedLeft = vm.SeedFile;

                if (!await WaitOnlineAsync(proxyId, options.EnrollTimeout, cancellationToken).ConfigureAwait(false))
                {
                    throw new TimeoutException(
                        $"Managed proxy {name} did not connect within {Minutes(options.EnrollTimeout)}. Its VM must reach this server's address for agents " +
                        $"({(address is null ? "by DHCP" : $"from {address}")} in network {placement.NetworkId}); the VM's console shows what cloud-init did.");
                }

                try
                {
                    await platform.FinishManagedProxyAsync(vm, log, cancellationToken).ConfigureAwait(false);
                    seedLeft = null;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The proxy works; only its setup CD is still in, and the token on it is used up. Removing the VM deletes the file.
                    log.Warning($"The setup CD of managed proxy {name} could not be taken out ({ex.Message}); the proxy is used anyway, as its install token " +
                                "is used up. Removing the proxy VM deletes the CD's file.");
                }
            }

            var now = time.GetUtcNow();
            await UpdateAsync(proxyId, p =>
            {
                p.ManagedSeedFile = seedLeft;
                p.ManagedState = ManagedProxyStates.Ready;
                p.ManagedLastUsedUtc = now;
                p.ManagedError = null;
            }, cancellationToken).ConfigureAwait(false);
            log.Info(string.Create(CultureInfo.InvariantCulture, $"Managed proxy {name} is ready after {watch.Elapsed.TotalSeconds:0} s."));
            return (proxyId, name);
        }
        catch (Exception ex)
        {
            log.Warning($"Deploying managed proxy {name} failed: {ex.Message} Its VM and record are removed.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            try
            {
                var proxy = await ProxyAsync(proxyId, timeout.Token).ConfigureAwait(false);
                if (proxy is not null)
                {
                    await RemoveCoreAsync(connectionId, proxy, log, timeout.Token, vm?.VmId).ConfigureAwait(false);
                }
            }
            catch (Exception cleanup) when (cleanup is not OperationCanceledException || timeout.IsCancellationRequested)
            {
                log.Warning($"The failed managed proxy {name} could not be removed now ({cleanup.Message}); the cleanup tries again later.");
                await TryUpdateAsync(proxyId, p => p.ManagedError = ex.Message).ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            _busy.TryRemove(proxyId, out _);
        }
    }

    /// <summary>Removes the VM (found by its id or, after a crash, by its mark) and then the record.</summary>
    private async Task RemoveCoreAsync(Guid connectionId, ProxyEntity proxy, IOperationLog log, CancellationToken cancellationToken, string? knownVmId = null)
    {
        _busy[proxy.Id] = connectionId;
        try
        {
            await UpdateAsync(proxy.Id, p => p.ManagedState = ManagedProxyStates.Removing, cancellationToken).ConfigureAwait(false);
            if (await ConnectionExistsAsync(connectionId, cancellationToken).ConfigureAwait(false))
            {
                var session = await connections.OpenAsync(connectionId, cancellationToken).ConfigureAwait(false);
                await using (session.ConfigureAwait(false))
                {
                    var platform = Platform(session);
                    var vmIds = new HashSet<string>(StringComparer.Ordinal);
                    if ((knownVmId ?? proxy.ManagedVmId) is { } savedVmId)
                    {
                        vmIds.Add(savedVmId);
                    }

                    if (vmIds.Count == 0 || proxy.ManagedState != ManagedProxyStates.Ready)
                    {
                        // A crash may have come between the clone and saving its id: the VM carries the proxy's id.
                        foreach (var found in await platform.FindManagedProxiesAsync(cancellationToken).ConfigureAwait(false))
                        {
                            if (found.ProxyId == proxy.Id)
                            {
                                vmIds.Add(found.VmId);
                            }
                        }
                    }

                    foreach (var vmId in vmIds)
                    {
                        await platform.RemoveManagedProxyAsync(vmId, proxy.Id, log, cancellationToken).ConfigureAwait(false);
                    }

                    if (proxy.ManagedState != ManagedProxyStates.Ready)
                    {
                        // Or before the clone: the seed already lies next to the template.
                        await platform.RemoveManagedProxySeedAsync(proxy.Id, log, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            else
            {
                log.Warning($"The vCenter connection of managed proxy {proxy.Name} no longer exists; only its record is removed (its VM {proxy.ManagedVmId ?? "(unknown)"} stays).");
            }

            await proxies.DeleteAsync(proxy.Id, cancellationToken).ConfigureAwait(false);
            _leases.TryRemove(proxy.Id, out _);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await TryUpdateAsync(proxy.Id, p => p.ManagedError = ex.Message).ConfigureAwait(false);
            throw;
        }
        finally
        {
            _busy.TryRemove(proxy.Id, out _);
        }
    }

    /// <summary>
    /// Marked VMs of the connection's vCenter that have no record (a crash, or records removed by hand), and templates no
    /// deployment will clone: of an older image, of a datastore no placement lists, or all of them once managed proxy VMs
    /// are turned off. While a proxy VM of the connection is being deployed, its template stays. A template whose making
    /// stopped half-way (the server stopped during the upload) goes when no deployment of the connection runs.
    /// </summary>
    private async Task RemoveOrphansAsync(Guid connectionId, ManagedProxyConfig config, IOperationLog log, CancellationToken cancellationToken)
    {
        HashSet<Guid> known;
        bool deploying;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            var records = await db.Proxies.AsNoTracking().Where(p => p.ManagedConnectionId != null).Select(p => p.Id)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            known = [.. records];
            deploying = _busy.Values.Contains(connectionId);
        }

        var session = await connections.OpenAsync(connectionId, cancellationToken).ConfigureAwait(false);
        await using (session.ConfigureAwait(false))
        {
            var platform = Platform(session);
            foreach (var vm in await platform.FindManagedProxiesAsync(cancellationToken).ConfigureAwait(false))
            {
                if (vm.ProxyId != Guid.Empty && !known.Contains(vm.ProxyId) && !_busy.ContainsKey(vm.ProxyId))
                {
                    logger.LogInformation("Removing proxy VM {Vm} ({VmId}): it carries the mark of managed proxy {Proxy}, which has no record.", vm.Name, vm.VmId, vm.ProxyId);
                    await platform.RemoveManagedProxyAsync(vm.VmId, vm.ProxyId, log, cancellationToken).ConfigureAwait(false);
                }
                else if (vm.ProxyId == Guid.Empty && vm.IsTemplate && TemplateUnwanted(vm, config, deploying) is { } reason)
                {
                    logger.LogInformation("Removing proxy template {Vm} ({VmId}): {Reason}.", vm.Name, vm.VmId, reason);
                    await platform.RemoveManagedProxyAsync(vm.VmId, Guid.Empty, log, cancellationToken).ConfigureAwait(false);
                }
                else if (vm.ProxyId == Guid.Empty && !vm.IsTemplate && !_busy.Values.Contains(connectionId))
                {
                    // Checked now, not when the sweep began: a deployment marks itself busy before it creates its template's VM.
                    logger.LogInformation("Removing proxy template {Vm} ({VmId}): its making stopped half-way.", vm.Name, vm.VmId);
                    await platform.RemoveManagedProxyAsync(vm.VmId, Guid.Empty, log, cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>Why a template should go now, or null: only the current image's templates on listed datastores stay, and only while turned on.</summary>
    internal string? TemplateUnwanted(ManagedProxyVmInfo template, ManagedProxyConfig config, bool deploying)
    {
        if (template.ImageVersion is { } version && version != images.Release.Version)
        {
            return $"it holds image {version}, proxy VMs now use {images.Release.Version}";
        }

        if (deploying)
        {
            return null;
        }

        if (!config.Enabled)
        {
            return "managed proxy VMs are turned off";
        }

        return template.DatastoreId is { } datastore && config.Placements.All(p => p.DatastoreId != datastore)
            ? $"no placement uses datastore {datastore} any more"
            : null;
    }

    private async Task<IManagedProxyLease> LeaseAsync(Guid proxyId, string name, CancellationToken cancellationToken)
    {
        _leases.AddOrUpdate(proxyId, 1, (_, count) => count + 1);
        await TryUpdateAsync(proxyId, p => p.ManagedLastUsedUtc = time.GetUtcNow()).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return new Lease(this, proxyId, name);
    }

    private async ValueTask ReleaseAsync(Guid proxyId)
    {
        _leases.AddOrUpdate(proxyId, 0, (_, count) => Math.Max(0, count - 1));
        await TryUpdateAsync(proxyId, p => p.ManagedLastUsedUtc = time.GetUtcNow()).ConfigureAwait(false);
    }

    /// <summary>Waits until the proxy's agent is connected and offers HotAdd.</summary>
    private async Task<bool> WaitOnlineAsync(Guid proxyId, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var until = time.GetUtcNow() + timeout;
        while (true)
        {
            if (proxies.Connected().Any(p => p.Id == proxyId && p.Capabilities.Contains(ProxyCapabilities.HotAdd)))
            {
                return true;
            }

            if (time.GetUtcNow() >= until)
            {
                return false;
            }

            await Task.Delay(options.PollInterval, time, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The first address of the pool that no managed proxy VM has.</summary>
    private async Task<string?> FreeAddressAsync(ManagedProxyNetwork network, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var taken = (await db.Proxies.AsNoTracking().Where(p => p.ManagedAddress != null).Select(p => p.ManagedAddress!).ToListAsync(cancellationToken).ConfigureAwait(false))
            .Select(a => ManagedProxyNetwork.ParseAddress(a)?.Address).OfType<System.Net.IPAddress>().ToHashSet();
        return network.Addresses?.FirstOrDefault(a => ManagedProxyNetwork.ParseAddress(a) is { } parsed && !taken.Contains(parsed.Address));
    }

    private async Task<ManagedProxyConfig?> ConfigAsync(Guid connectionId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Connections.AsNoTracking().Where(c => c.Id == connectionId).Select(c => c.ManagedProxies).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> ConnectionExistsAsync(Guid connectionId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Connections.AnyAsync(c => c.Id == connectionId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<ProxyEntity>> ManagedAsync(Guid connectionId, string computeResourceId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Proxies.AsNoTracking().Where(p => p.ManagedConnectionId == connectionId && p.ManagedComputeResourceId == computeResourceId)
            .OrderBy(p => p.CreatedUtc).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<ProxyEntity?> ProxyAsync(Guid proxyId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Proxies.AsNoTracking().FirstOrDefaultAsync(p => p.Id == proxyId, cancellationToken).ConfigureAwait(false);
    }

    private async Task UpdateAsync(Guid proxyId, Action<ProxyEntity> change, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        if (await db.Proxies.FirstOrDefaultAsync(p => p.Id == proxyId, cancellationToken).ConfigureAwait(false) is { } proxy)
        {
            change(proxy);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task TryUpdateAsync(Guid proxyId, Action<ProxyEntity> change)
    {
        try
        {
            await UpdateAsync(proxyId, change, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or TimeoutException)
        {
            logger.LogWarning(ex, "The record of managed proxy {Proxy} could not be updated.", proxyId);
        }
    }

    private SemaphoreSlim Gate(Guid connectionId, string computeResourceId) => _gates.GetOrAdd($"{connectionId:N}|{computeResourceId}", _ => new SemaphoreSlim(1, 1));

    private static IManagedProxyPlatform Platform(IHypervisorSession session) =>
        session as IManagedProxyPlatform ?? throw new InvalidOperationException("This connection cannot deploy proxy VMs (only vCenter connections can).");

    private static string Minutes(TimeSpan span) => span.TotalMinutes >= 1
        ? string.Create(CultureInfo.InvariantCulture, $"{span.TotalMinutes:0} minute(s)")
        : string.Create(CultureInfo.InvariantCulture, $"{span.TotalSeconds:0} s");

    private sealed class Lease(ManagedProxyBroker broker, Guid proxyId, string name) : IManagedProxyLease
    {
        private int _disposed;

        public Guid ProxyId => proxyId;

        public string Name => name;

        public ValueTask DisposeAsync() => Interlocked.Exchange(ref _disposed, 1) == 0 ? broker.ReleaseAsync(proxyId) : ValueTask.CompletedTask;
    }

    private sealed class LoggerLog(ILogger logger) : IOperationLog
    {
        public void Write(LogSeverity severity, string message, string? key = null) =>
            logger.Log(severity switch { LogSeverity.Error => LogLevel.Error, LogSeverity.Warning => LogLevel.Warning, _ => LogLevel.Information }, "{Message}", message);
    }
}

/// <summary>Runs the broker's cleanup every minute (and the search for leftover VMs every hour).</summary>
public sealed class ManagedProxySweeper(ManagedProxyBroker broker, ManagedProxyOptions options, TimeProvider time, ILogger<ManagedProxySweeper> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var lastOrphans = DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var orphans = time.GetUtcNow() - lastOrphans >= options.OrphanInterval;
                await broker.SweepAsync(orphans, stoppingToken).ConfigureAwait(false);
                if (orphans)
                {
                    lastOrphans = time.GetUtcNow();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "The cleanup of managed proxy VMs failed: {Message}", ex.Message);
            }

            try
            {
                await Task.Delay(options.SweepInterval, time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
