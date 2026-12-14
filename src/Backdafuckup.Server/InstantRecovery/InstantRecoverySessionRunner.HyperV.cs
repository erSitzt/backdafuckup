using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;
using Backdafuckup.Core.Extents;
using Backdafuckup.Core.HyperV;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;
using Backdafuckup.Core.Repository;
using Backdafuckup.HyperV;
using Backdafuckup.InstantRecovery;
using Backdafuckup.Nbd;
using Backdafuckup.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.InstantRecovery;

/// <summary>
/// Instant recovery on Hyper-V (spec 2026-12-13-2014, Task 8). Instead of a datastore the host's agent presents each VM's
/// disks: the server serves each restore point disk over NBD on a tunnel the agent opens, and the agent keeps the VM's
/// writes in an overlay in the instant recovery's folder on the chosen storage (a CSV or a volume of the host), behind its
/// loopback iSCSI target; the VM runs from these disks as pass-through disks.
/// <list type="bullet">
/// <item><b>Start:</b> a folder <c>bdfu-ir-…</c> on the storage, a folder per VM in it, the disks presented, the VM created
/// (not a cluster role: its disks are this host's) and started. A failure removes what the start made, from its ledger
/// rows (VM first, then the presentation with its overlays).</item>
/// <item><b>Watch:</b> a disk without its source (the agent or this server restarted) is connected again; a VM removed by
/// hand ends its part.</item>
/// <item><b>Migrate:</b> the agent copies the disks into VHDX files on the target storage while the VM runs, then shuts it
/// down cleanly, copies what it wrote since, puts the files in place of its pass-through disks and starts it; on a CSV it
/// becomes a role of the cluster. <b>Stop:</b> each VM turned off and removed, its presentation ended and its overlays
/// deleted.</item>
/// </list>
/// The catalog row is reused: <see cref="InstantRecoveryEntity.HostId"/> is the host's computer name,
/// <see cref="InstantRecoveryEntity.RemoteHost"/> the storage id until the start made the folder on it, then that folder
/// (<see cref="InstantRecoveryEntity.HostName"/> is set when the start begins), a VM's <see cref="InstantRecoveryVmEntity.DiskFiles"/> its VHDX files once a move began, and its
/// <see cref="InstantRecoveryVmEntity.InstanceUuid"/> "moved" once it runs from them.
/// </summary>
public sealed partial class InstantRecoverySessionRunner
{
    private const string Moved = "moved";

    /// <summary>How long a switch may take: a clean shutdown of the guest, the last copy, the disk swap and the start.</summary>
    internal static TimeSpan SwitchTimeout { get; set; } = TimeSpan.FromMinutes(30);

    private async Task<bool> IsHyperVAsync(Guid connectionId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Connections.AsNoTracking().Where(c => c.Id == connectionId).Select(c => (HypervisorKind?)c.Kind).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false)
            == HypervisorKind.HyperV;
    }

    private async Task<(SessionState State, string Summary)> RunHyperVAsync(Guid sessionId, InstantRecoveryEntity recovery, IOperationLog log, CancellationToken cancellationToken)
    {
        switch (recovery.State)
        {
            case InstantRecoveryState.Stopped or InstantRecoveryState.Migrated:
                return (SessionState.Succeeded, $"The instant recovery ended ({recovery.State}).");
            case InstantRecoveryState.Failed:
                return (SessionState.Failed, recovery.Message ?? "The instant recovery failed.");
            case InstantRecoveryState.Starting when recovery.HostName is not null:
                // The start had begun (it names the host first) when the server stopped.
                const string Reason = "The backup server stopped while this instant recovery was starting; what the start had made is removed. Start it again.";
                log.Warning(Reason);
                await UndoAsync(sessionId, recovery.ConnectionId, log).ConfigureAwait(false);
                return await FailAsync(sessionId, log, Reason).ConfigureAwait(false);
        }

        // A host agent back after a restart serves the disks again at once: until the sources are connected, the VM's reads
        // of blocks it has not written wait. So the session wakes when one connects (while it waits for it after a resume too).
        void Wake() => control.Wake(sessionId);
        proxies.HyperVHostConnected += Wake;
        try
        {
            await using var handle = new PlatformHandle(connections, recovery.ConnectionId);
            HyperVServed served;
            if (recovery.State == InstantRecoveryState.Starting)
            {
                var (failed, started) = await StartHyperVAsync(sessionId, recovery, handle, log, cancellationToken).ConfigureAwait(false);
                if (started is null)
                {
                    return failed;
                }

                served = started;
            }
            else
            {
                // A resume: the restore points are served again; the watch connects the agent's disks to them as soon as it answers.
                var (platform, host) = await HostAgentAsync(sessionId, recovery, handle, log, cancellationToken).ConfigureAwait(false);
                served = await OpenHyperVAsync(recovery, platform, host, log, cancellationToken).ConfigureAwait(false);
                log.Info($"Instant recovery resumed: the disks of {string.Join(", ", recovery.Vms.Where(v => v.InstanceUuid != Moved).Select(v => v.Name))} are served again " +
                         $"to {recovery.HostName ?? recovery.HostId}.");
            }

            await using (served.ConfigureAwait(false))
            {
                return await LiveHyperVAsync(sessionId, served, handle, log, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            proxies.HyperVHostConnected -= Wake;
        }
    }

    /// <summary>The host's agent once it is connected (after a restart of this server it connects again within moments).</summary>
    private async Task<(IHyperVInstantPlatform Platform, HyperVInstantHost Host)> HostAgentAsync(
        Guid sessionId, InstantRecoveryEntity recovery, PlatformHandle handle, IOperationLog log, CancellationToken cancellationToken)
    {
        string? waiting = null;
        while (true)
        {
            try
            {
                var platform = await handle.GetHyperVAsync(cancellationToken).ConfigureAwait(false);
                return (platform, platform.Resolve(recovery.HostId, null));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (waiting is null)
                {
                    // Right after a restart of this server (or of the agent) the agent is simply not back yet: no install advice then.
                    waiting = ex.Message;
                    var why = ex is HyperVHostAgentMissingException
                        ? "it has not connected to this server again yet (it does so within moments after a restart of this server or of the agent; " +
                          "if it does not, check its service backdafuckup-proxy on the host)."
                        : ex.Message;
                    log.Warning($"Waiting for the host agent on {recovery.HostName ?? recovery.HostId} to serve the instant recovery's disks again: {why} " +
                                "The VMs' reads of data they did not read before wait meanwhile.");
                }

                await handle.ResetAsync().ConfigureAwait(false);
                await control.WaitAsync(sessionId, Interval, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Pins the restore points and opens their disks as NBD exports, per VM, in the order of its plan.</summary>
    private async Task<HyperVServed> OpenHyperVAsync(
        InstantRecoveryEntity recovery, IHyperVInstantPlatform platform, HyperVInstantHost host, IOperationLog log, CancellationToken cancellationToken)
    {
        var served = new HyperVServed(host, logger);
        try
        {
            foreach (var vm in recovery.Vms.Where(v => v.InstanceUuid != Moved))
            {
                var (manifest, metadata, machine, fixup, bootManager) = await ReadPointAsync(vm, log, xen: false, cancellationToken, hyperV: true).ConfigureAwait(false);
                var plan = platform.PlanVm(manifest, metadata, machine, host, vm.NetworkMap, recovery.LeaveOutDisksNotBackedUp) with { BootManager = bootManager };
                RestorePointEntity point;
                await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
                {
                    point = await db.RestorePoints.AsNoTracking().FirstAsync(r => r.Id == vm.RestorePointId, cancellationToken).ConfigureAwait(false);
                }

                var opened = await restorePoints.OpenRestorePointAsync(point, cancellationToken).ConfigureAwait(false);
                served.Keep(opened);
                var disks = new List<HyperVServedDisk>();
                foreach (var disk in plan.Disks)
                {
                    var patches = fixup is { } f && f.DiskKey == disk.Key ? f.Patches : [];
                    if (disk.Empty)
                    {
                        disks.Add(new HyperVServedDisk(disk, new BaseImageExport(new EmptyBaseImage(disk.CapacityBytes), patches), [.. patches.Select(p => new HyperVRange(p.Offset, p.Data.Length))]));
                        continue;
                    }

                    var index = await opened.Reader.ReadDiskIndexAsync(disk.Key, cancellationToken).ConfigureAwait(false);
                    var image = new RestorePointBaseImage(index, opened.Reader.Chunks, cache, Math.Max(0, options.Value.ReadAheadChunks));
                    disks.Add(new HyperVServedDisk(disk, new BaseImageExport(image, patches), Allocated(index, patches)));
                }

                served.Vms[vm.Id] = new HyperVServedVm(vm.Id.ToString("N"), plan, disks);
            }

            return served;
        }
        catch
        {
            await served.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>The areas of a restore point disk that hold data (and the boot fixup's patches): what the move copies.</summary>
    private static List<HyperVRange> Allocated(ChunkIndex index, IReadOnlyList<(long Offset, byte[] Data)> patches)
    {
        var ranges = new List<HyperVRange>();
        for (long chunk = 0; chunk < index.Entries.LongLength; chunk++)
        {
            if (index.Entries[chunk].IsZero)
            {
                continue;
            }

            var offset = chunk * index.ChunkSize;
            var length = ExtentMath.ChunkLength(chunk, index.DiskSize, index.ChunkSize);
            if (ranges.Count > 0 && ranges[^1].Offset + ranges[^1].Length == offset)
            {
                ranges[^1] = ranges[^1] with { Length = ranges[^1].Length + length };
            }
            else
            {
                ranges.Add(new HyperVRange(offset, length));
            }
        }

        ranges.AddRange(patches.Select(p => new HyperVRange(p.Offset, p.Data.Length)));
        return ranges;
    }

    private async Task<((SessionState State, string Summary) Result, HyperVServed? Served)> StartHyperVAsync(
        Guid sessionId, InstantRecoveryEntity recovery, PlatformHandle handle, IOperationLog log, CancellationToken cancellationToken)
    {
        var ledger = new DbArtifactLedger(dbFactory, recovery.ConnectionId, sessionId, null, time);
        HyperVServed? served = null;
        try
        {
            var platform = await handle.GetHyperVAsync(cancellationToken).ConfigureAwait(false);
            var host = platform.Resolve(recovery.HostId, recovery.RemoteHost ?? throw new InvalidOperationException("The instant recovery names no storage for its files."));
            recovery = await UpdateAsync(sessionId, r => r.HostName = host.Agent.Host.ComputerName, cancellationToken).ConfigureAwait(false);
            served = await OpenHyperVAsync(recovery, platform, host, log, cancellationToken).ConfigureAwait(false);
            var problems = served.Vms.Values.SelectMany(v => v.Plan.Problems).ToList();
            if (problems.Count > 0)
            {
                throw new InvalidOperationException(string.Join(" ", problems));
            }

            foreach (var warning in served.Vms.Values.SelectMany(v => v.Plan.Warnings))
            {
                log.Warning(warning);
            }

            log.Info($"Starting the instant recovery on {host.Agent.Host.ComputerName} ({platform.ManagerName}): the host agent presents the disks of " +
                     $"{string.Join(", ", recovery.Vms.Select(v => v.Name))}, read from this server, and keeps what the VMs write in {host.Root}. " +
                     "The VMs run from them as pass-through disks: they take no checkpoints, so they are not backed up until they are migrated.");
            var folder = await platform.MakeFolderAsync(host, host.Root, recovery.DatastoreName, cancellationToken).ConfigureAwait(false);
            recovery = await UpdateAsync(sessionId, r => r.RemoteHost = folder, cancellationToken).ConfigureAwait(false);

            var proxy = host.Agent.ProxyId.ToString("D");
            foreach (var vm in recovery.Vms)
            {
                var plan = served.Vms[vm.Id];
                var vmFolder = await platform.MakeFolderAsync(host, folder, vm.Directory, cancellationToken).ConfigureAwait(false);
                var presentation = await ledger.RecordAsync(HyperVArtifactKinds.InstantDisks, plan.InstantId, proxy,
                    JsonSerializer.Serialize(new { host = host.Agent.Host.ComputerName, folder = vmFolder }), cancellationToken).ConfigureAwait(false);
                await ledger.UpdateAsync(presentation, ArtifactState.Active, plan.InstantId, cancellationToken).ConfigureAwait(false);
                var presented = await served.PresentAsync(platform, plan, vmFolder, cancellationToken).ConfigureAwait(false);
                var numbers = (presented.Disks ?? []).ToDictionary(d => d.Key, d => d.DiskNumber ?? throw new InvalidDataException($"The host agent presented disk {d.Key} of {vm.Name} without its number."),
                    StringComparer.Ordinal);
                log.Info($"{vm.Name}: {numbers.Count} disk(s) presented on {host.Agent.Host.ComputerName} as disk(s) {string.Join(", ", numbers.Values)}; overlays in {vmFolder}.");

                var artifact = await ledger.RecordAsync(HyperVArtifactKinds.InstantVm, string.Empty, proxy,
                    JsonSerializer.Serialize(new { host = host.Agent.Host.ComputerName, name = vm.Name }), cancellationToken).ConfigureAwait(false);
                var (vmId, warnings) = await platform.CreateVmAsync(host, plan.Plan, vm.Name, ConfigFolder(vmFolder, vm.Name), numbers, recovery.ConnectNics, log, cancellationToken)
                    .ConfigureAwait(false);
                await ledger.UpdateAsync(artifact, ArtifactState.Active, vmId, cancellationToken).ConfigureAwait(false);
                foreach (var warning in warnings)
                {
                    log.Info($"Hyper-V about {vm.Name}: {warning}");
                }

                recovery = await UpdateAsync(sessionId, r =>
                {
                    var row = r.Vms.Single(v => v.Id == vm.Id);
                    row.VmId = vmId;
                    row.DiskFiles = plan.Disks.ToDictionary(d => d.Disk.Key, _ => string.Empty, StringComparer.Ordinal);
                }, cancellationToken).ConfigureAwait(false);
                log.Info($"Created VM {vm.Name} ({vmId}) on {host.Agent.Host.ComputerName}{(recovery.ConnectNics ? string.Empty : ", its NICs without a switch")}.");
            }

            foreach (var vm in recovery.Vms)
            {
                await platform.SetStateAsync(host, vm.VmId!, HyperVStates.Start, cancellationToken).ConfigureAwait(false);
                log.Info($"Started {vm.Name}.");
            }

            await UpdateAsync(sessionId, r =>
            {
                r.State = InstantRecoveryState.Running;
                r.Message = null;
            }, cancellationToken).ConfigureAwait(false);
            log.Info($"Instant recovery running: {string.Join(", ", recovery.Vms.Select(v => v.Name))} {(recovery.Vms.Count == 1 ? "runs" : "run")} on " +
                     $"{host.Agent.Host.ComputerName} from the disks its agent presents. Migrate {(recovery.Vms.Count == 1 ? "it" : "them")} to production storage, " +
                     "or stop the instant recovery, in the backup console.");
            return (default, served);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && lifetime.ApplicationStopping.IsCancellationRequested)
        {
            // The service stops: the start is undone when the session resumes (it is still Starting).
            if (served is not null)
            {
                await served.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
        catch (Exception ex)
        {
            var reason = ex is OperationCanceledException ? "The instant recovery was stopped while it was starting." : ex.Message;
            log.Error($"The instant recovery could not start: {reason}");
            logger.LogWarning(ex, "Hyper-V instant recovery {Session} failed to start", sessionId);
            if (served is not null)
            {
                await served.DisposeAsync().ConfigureAwait(false);
            }

            await handle.ResetAsync().ConfigureAwait(false);
            await UndoAsync(sessionId, recovery.ConnectionId, log).ConfigureAwait(false);
            return (await FailAsync(sessionId, log, reason).ConfigureAwait(false), null);
        }
    }

    /// <summary>Where New-VM puts the configuration: it adds a folder named after the VM, so the parent when the folder has the VM's name.</summary>
    private static string ConfigFolder(string folder, string name)
    {
        var cut = folder.TrimEnd('\\', '/').LastIndexOfAny(['\\', '/']);
        return cut > 0 && string.Equals(folder[(cut + 1)..], name, StringComparison.Ordinal) ? folder[..cut] : folder;
    }

    private async Task<(SessionState State, string Summary)> LiveHyperVAsync(Guid sessionId, HyperVServed served, PlatformHandle handle, IOperationLog log, CancellationToken cancellationToken)
    {
        var token = cancellationToken;
        var watch = new WatchState { Manager = served.Host.Agent.Host.ComputerName };
        while (true)
        {
            try
            {
                var recovery = await LoadAsync(sessionId, token).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("The instant recovery is no longer in the catalog.");
                control.Track(recovery);
                var result = recovery.State switch
                {
                    InstantRecoveryState.Stopping => await StopHyperVAsync(recovery, served, handle, log, watch, token).ConfigureAwait(false),
                    InstantRecoveryState.Migrating => await MigrateHyperVAsync(recovery, served, handle, log, watch, token).ConfigureAwait(false),
                    InstantRecoveryState.Running => await WatchHyperVAsync(recovery, served, handle, log, watch, token).ConfigureAwait(false),
                    InstantRecoveryState.Failed => (SessionState.Failed, recovery.Message ?? "The instant recovery failed."),
                    _ => (SessionState.Succeeded, $"The instant recovery ended ({recovery.State})."),
                };
                if (result is { } done)
                {
                    return done;
                }

                await control.WaitAsync(sessionId, Interval, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested && !lifetime.ApplicationStopping.IsCancellationRequested && token == cancellationToken)
            {
                token = lifetime.ApplicationStopping;
                log.Info(await control.RequestStopAsync(sessionId, token).ConfigureAwait(false)
                    ? "The session was stopped: the instant recovery stops (its VMs are turned off and removed, their overlays deleted)."
                    : "The session was stopped while the instant recovery is migrating or stopping already; that goes on.");
            }
        }
    }

    /// <summary>
    /// Running: each VM's disks are connected to their sources (again, after a restart of the agent or of this server), and a
    /// VM removed by hand ends its part. Null while it goes on.
    /// </summary>
    private async Task<(SessionState, string)?> WatchHyperVAsync(
        InstantRecoveryEntity recovery, HyperVServed served, PlatformHandle handle, IOperationLog log, WatchState watch, CancellationToken cancellationToken)
    {
        try
        {
            var platform = await handle.GetHyperVAsync(cancellationToken).ConfigureAwait(false);
            var host = Current(platform, served);
            long overlay = 0;
            var settled = 0;
            foreach (var vm in recovery.Vms)
            {
                if (vm.InstanceUuid == Moved)
                {
                    settled++;
                    continue;
                }

                if (watch.Gone.Contains(vm.Id))
                {
                    settled++;
                    continue;
                }

                // The sources first: until they are connected (after a restart of the agent), the VM's disk waits, and so does
                // whatever on the host looks at it, the VM's own settings included.
                var plan = served.Vms[vm.Id];
                var status = await platform.InstantAsync(host, new HyperVCommand { Op = HyperVOps.InstantStatus, Instant = new HyperVInstant(plan.InstantId) }, cancellationToken)
                    .ConfigureAwait(false);
                if ((status.Disks ?? []).Any(d => d.Connected != true))
                {
                    await served.PresentAsync(platform, plan, null, cancellationToken).ConfigureAwait(false);
                    log.Info($"The disks of {vm.Name} read from this server again (the host agent or this server had restarted).");
                }

                if (vm.VmId is { } vmId && await platform.GetVmAsync(host, vmId, cancellationToken).ConfigureAwait(false) is null)
                {
                    settled++;
                    await platform.InstantAsync(host, new HyperVCommand { Op = HyperVOps.InstantRemove, Instant = new HyperVInstant(plan.InstantId) }, cancellationToken)
                        .ConfigureAwait(false);
                    watch.Gone.Add(vm.Id);
                    log.Warning($"VM {vm.Name} ({vmId}) was removed from {host.Agent.Host.ComputerName} outside the backup server; its disks are no longer presented, its overlays deleted.");
                    continue;
                }

                overlay += (status.Disks ?? []).Sum(d => d.OverlayBytes ?? 0);
            }

            if (control.Find(recovery.SessionId) is { } live)
            {
                live.OverlayBytes = overlay;
            }

            if (watch.Unreachable is not null)
            {
                log.Info($"The host agent on {watch.Manager} answers again ({watch.Unreachable}).");
                watch.Unreachable = null;
            }

            if (!watch.AgeWarned && time.GetUtcNow() - recovery.CreatedUtc > options.Value.AgeWarning)
            {
                watch.AgeWarned = true;
                log.Warning($"The instant recovery runs for more than {options.Value.AgeWarning.TotalHours.ToString("0", CultureInfo.InvariantCulture)} hours: its VMs depend on this " +
                            $"backup server, take no checkpoints (no backups), and their overlays grow ({Bytes(overlay)} now). Migrate them to production storage, or stop it.");
            }

            return settled == recovery.Vms.Count ? await FinishHyperVAsync(recovery, served, handle, log, migrated: watch.Moved.Count > 0 || recovery.Vms.Any(v => v.InstanceUuid == Moved)).ConfigureAwait(false) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (watch.Unreachable is null)
            {
                log.Warning($"Cannot look at the VMs on {watch.Manager}: {ex.Message} The VMs keep running from their overlays while the disks' blocks they read already " +
                            $"suffice; tried again every {Interval.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s.");
                watch.Unreachable = ex.Message;
            }

            await handle.ResetAsync().ConfigureAwait(false);
            return null;
        }
    }

    /// <summary>The host with its agent as connected now (it may have reconnected with a new connection since the start).</summary>
    private static HyperVInstantHost Current(IHyperVInstantPlatform platform, HyperVServed served) =>
        served.Host = platform.Resolve(served.Host.Agent.Host.ComputerName, null);

    /// <summary>Stopping: every VM still running from its presented disks is turned off and removed, its presentation ended (the overlays deleted).</summary>
    private async Task<(SessionState, string)?> StopHyperVAsync(
        InstantRecoveryEntity recovery, HyperVServed served, PlatformHandle handle, IOperationLog log, WatchState watch, CancellationToken cancellationToken)
    {
        var running = recovery.Vms.Where(v => v.InstanceUuid != Moved).ToList();
        if (!watch.StopLogged)
        {
            watch.StopLogged = true;
            log.Info($"Stopping the instant recovery: {string.Join(", ", running.Select(v => v.Name))} {(running.Count == 1 ? "is" : "are")} turned off and removed from " +
                     $"{watch.Manager}; what {(running.Count == 1 ? "it" : "they")} wrote is deleted with the overlays.");
        }

        try
        {
            var platform = await handle.GetHyperVAsync(cancellationToken).ConfigureAwait(false);
            var host = Current(platform, served);
            foreach (var vm in running)
            {
                // A try before may have removed the VM already.
                if (vm.VmId is { } vmId && await platform.GetVmAsync(host, vmId, cancellationToken).ConfigureAwait(false) is not null)
                {
                    await platform.SetStateAsync(host, vmId, HyperVStates.Remove, cancellationToken).ConfigureAwait(false);
                }

                await platform.InstantAsync(host, new HyperVCommand { Op = HyperVOps.InstantRemove, Instant = new HyperVInstant(served.Vms[vm.Id].InstantId) }, cancellationToken)
                    .ConfigureAwait(false);
                log.Info($"Removed {vm.Name} and deleted its overlays.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Once(watch, log, $"Stopping is held up: {ex.Message} Tried again every {Interval.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s.");
            await handle.ResetAsync().ConfigureAwait(false);
            return null;
        }

        return await FinishHyperVAsync(recovery, served, handle, log, migrated: recovery.Vms.Any(v => v.InstanceUuid == Moved)).ConfigureAwait(false);
    }

    /// <summary>
    /// Migrating: per VM still on its presented disks, the copy into VHDX files in a folder of the VM on the target storage
    /// (while it runs), then the switch. A failure leaves the VM running as it was, and the instant recovery running.
    /// </summary>
    private async Task<(SessionState, string)?> MigrateHyperVAsync(
        InstantRecoveryEntity recovery, HyperVServed served, PlatformHandle handle, IOperationLog log, WatchState watch, CancellationToken cancellationToken)
    {
        var current = (string?)null;
        try
        {
            var target = recovery.MigrationTarget ?? throw new InvalidOperationException("No migration target was given.");
            var platform = await handle.GetHyperVAsync(cancellationToken).ConfigureAwait(false);
            var host = Current(platform, served);
            var storage = platform.Resolve(host.Agent.Host.ComputerName, target.DatastoreId);
            foreach (var vm in recovery.Vms.Where(v => v.InstanceUuid != Moved && v.VmId is not null))
            {
                current = vm.Name;
                var plan = served.Vms[vm.Id];
                var files = vm.DiskFiles ?? [];
                if (files.Count == 0 || files.Values.Any(string.IsNullOrEmpty) || !files.Values.All(f => HyperVStorage.Under(f, storage.Root)))
                {
                    // The VM's folder on the target storage, its disks in it as a restore names them.
                    var folder = await platform.MakeFolderAsync(storage, storage.Root, vm.Name, cancellationToken).ConfigureAwait(false);
                    files = plan.Disks.Select((d, i) => (d.Disk.Key, Path: HyperVStorage.Join(folder, "Virtual Hard Disks",
                            $"{HyperVStorage.SafeName(vm.Name)}{(i == 0 ? string.Empty : "_" + i.ToString(CultureInfo.InvariantCulture))}.vhdx")))
                        .ToDictionary(d => d.Key, d => d.Path, StringComparer.Ordinal);
                    recovery = await UpdateAsync(recovery.SessionId, r => r.Vms.Single(v => v.Id == vm.Id).DiskFiles = files, cancellationToken).ConfigureAwait(false);
                }

                var total = plan.Disks.Sum(d => d.Allocated.Sum(r => r.Length));
                var move = await platform.InstantAsync(host, new HyperVCommand
                {
                    Op = HyperVOps.InstantMove,
                    Instant = new HyperVInstant(plan.InstantId)
                    {
                        Disks = [.. plan.Disks.Select(d => new HyperVInstantDisk(d.Disk.Key, d.Disk.CapacityBytes) { Vhdx = files[d.Disk.Key], Allocated = d.Allocated })],
                    },
                }, cancellationToken).ConfigureAwait(false);
                log.Info($"Migrating {vm.Name}: the host agent copies its disks into {string.Join(", ", files.Values)} while it runs " +
                         $"(about {Bytes(total)} of the restore point, and what it wrote).");

                var reported = 0;
                while (move.Move == "copying")
                {
                    await Task.Delay(Interval < TimeSpan.FromSeconds(2) ? Interval : TimeSpan.FromSeconds(2), time, cancellationToken).ConfigureAwait(false);
                    move = await platform.InstantAsync(host, new HyperVCommand { Op = HyperVOps.InstantStatus, Instant = new HyperVInstant(plan.InstantId) }, cancellationToken)
                        .ConfigureAwait(false);
                    var copied = (move.Disks ?? []).Sum(d => d.CopiedBytes ?? 0);
                    var share = total <= 0 ? 1 : Math.Clamp(copied / (double)total, 0, 1);
                    if (control.Find(recovery.SessionId) is { } live)
                    {
                        live.MigrationProgress = share;
                    }

                    if ((int)(share * 4) > reported && share < 1)
                    {
                        reported = (int)(share * 4);
                        log.Info($"Migrating {vm.Name}: {Bytes(copied)} copied ({(share * 100).ToString("0", CultureInfo.InvariantCulture)} %).");
                    }
                }

                if (move.Move != "copied")
                {
                    throw new InvalidOperationException(move.MoveError ?? $"the copy ended as {move.Move ?? "nothing"}");
                }

                log.Info($"Migrating {vm.Name}: its disks are copied; it is shut down cleanly, gets the files in place of its pass-through disks and starts again " +
                         "(down for about a minute).");
                var switched = await platform.InstantAsync(host, new HyperVCommand
                {
                    Op = HyperVOps.InstantSwitch,
                    VmId = vm.VmId,
                    Instant = new HyperVInstant(plan.InstantId) { Clustered = storage.Shared && storage.Cluster is not null },
                }, cancellationToken, SwitchTimeout).ConfigureAwait(false);
                foreach (var warning in switched.Warnings ?? [])
                {
                    log.Warning($"{vm.Name}: {warning}");
                }

                recovery = await UpdateAsync(recovery.SessionId, r => r.Vms.Single(v => v.Id == vm.Id).InstanceUuid = Moved, CancellationToken.None).ConfigureAwait(false);
                await using (var db = await dbFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    // Its VM and its presentation are no longer the instant recovery's to remove.
                    await db.Artifacts.Where(a => a.SessionId == recovery.SessionId && (a.NativeId == plan.InstantId || a.NativeId == vm.VmId))
                        .ExecuteUpdateAsync(s => s.SetProperty(a => a.State, ArtifactState.Done).SetProperty(a => a.UpdatedUtc, time.GetUtcNow()), CancellationToken.None).ConfigureAwait(false);
                }

                watch.Moved.Add(vm.Id);
                log.Info($"VM {vm.Name} now runs from {string.Join(", ", files.Values)}" +
                         (storage.Shared && storage.Cluster is not null ? $", as a role of cluster {storage.Cluster}." : "."));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var message = $"Migrating {(current is null ? "the VMs" : $"VM {current}")} failed: {ex.Message}. It keeps running from its presented disks; migrate it again, or stop the instant recovery.";
            log.Error(message);
            metrics.RecordMigration(succeeded: false);
            await UpdateAsync(recovery.SessionId, r =>
            {
                r.State = InstantRecoveryState.Running;
                r.MigrationTarget = null;
                r.Message = message;
            }, CancellationToken.None).ConfigureAwait(false);
            await handle.ResetAsync().ConfigureAwait(false);
            return null;
        }

        return await FinishHyperVAsync(recovery, served, handle, log, migrated: true).ConfigureAwait(false);
    }

    /// <summary>Every VM is moved or removed: the restore points are released, the ledger rows closed, and the session ends.</summary>
    private async Task<(SessionState, string)?> FinishHyperVAsync(InstantRecoveryEntity recovery, HyperVServed served, PlatformHandle handle, IOperationLog log, bool migrated)
    {
        await served.DisposeAsync().ConfigureAwait(false);
        await using (var db = await dbFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false))
        {
            await db.Artifacts.Where(a => a.SessionId == recovery.SessionId && a.State != ArtifactState.Done)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.State, ArtifactState.Done).SetProperty(a => a.UpdatedUtc, time.GetUtcNow()), CancellationToken.None).ConfigureAwait(false);
        }

        if (migrated)
        {
            metrics.RecordMigration(succeeded: true);
        }

        var moved = recovery.Vms.Where(v => v.InstanceUuid == Moved).Select(v => v.Name).ToList();
        var state = migrated ? InstantRecoveryState.Migrated : InstantRecoveryState.Stopped;
        await UpdateAsync(recovery.SessionId, r =>
        {
            r.State = state;
            r.MigrationTarget = null;
            r.Message = null;
        }, CancellationToken.None).ConfigureAwait(false);
        var summary = migrated
            ? $"Migrated: {string.Join(", ", moved)} {(moved.Count == 1 ? "runs" : "run")} from VHDX files on production storage; the overlays on {recovery.HostName ?? recovery.HostId} are deleted."
            : $"Stopped: {string.Join(", ", recovery.Vms.Select(v => v.Name))} removed from {recovery.HostName ?? recovery.HostId}, the overlays deleted.";
        log.Info(summary);
        await handle.ResetAsync().ConfigureAwait(false);
        return (SessionState.Succeeded, summary);
    }

    /// <summary>A restore point disk of a Hyper-V instant recovery as the agent reads it (read-only), with a computer's boot fixup.</summary>
    private sealed class BaseImageExport(IBaseImage image, IReadOnlyList<(long Offset, byte[] Data)> patches) : INbdExport
    {
        public long Size => image.Size;

        public bool ReadOnly => true;

        public async ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            await image.ReadAsync(offset, destination, cancellationToken).ConfigureAwait(false);
            foreach (var (at, data) in patches)
            {
                var start = Math.Max(offset, at);
                var end = Math.Min(offset + destination.Length, at + data.Length);
                if (start < end)
                {
                    data.AsSpan((int)(start - at), (int)(end - start)).CopyTo(destination.Span[(int)(start - offset)..]);
                }
            }
        }

        public ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken) =>
            throw new IOException("A restore point disk is read-only; the host agent keeps the VM's writes.");

        public ValueTask FlushAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask WriteZeroesAsync(long offset, long length, CancellationToken cancellationToken) =>
            throw new IOException("A restore point disk is read-only; the host agent keeps the VM's writes.");
    }

    private sealed record HyperVServedDisk(HyperVInstantPlanDisk Disk, INbdExport Export, IReadOnlyList<HyperVRange> Allocated);

    private sealed record HyperVServedVm(string InstantId, HyperVInstantPlan Plan, IReadOnlyList<HyperVServedDisk> Disks);

    /// <summary>What a Hyper-V instant recovery holds open: the pinned restore points, and the tunnels serving their disks.</summary>
    private sealed class HyperVServed(HyperVInstantHost host, ILogger logger) : IAsyncDisposable
    {
        private readonly List<IAsyncDisposable> _kept = [];
        private readonly List<Task> _serving = [];
        private readonly CancellationTokenSource _stop = new();
        private int _disposed;

        public HyperVInstantHost Host { get; set; } = host;

        public Dictionary<Guid, HyperVServedVm> Vms { get; } = [];

        public void Keep(IAsyncDisposable item) => _kept.Add(item);

        /// <summary>Presents the VM's disks (the first time in <paramref name="folder"/>), each read from a new tunnel; the agent's answer.</summary>
        public async Task<HyperVInstant> PresentAsync(IHyperVInstantPlatform platform, HyperVServedVm vm, string? folder, CancellationToken cancellationToken)
        {
            var tunnels = new List<HyperVTunnel>();
            try
            {
                var disks = new List<HyperVInstantDisk>();
                foreach (var disk in vm.Disks)
                {
                    var tunnel = platform.ExpectTunnel(Host);
                    tunnels.Add(tunnel);
                    Serve(tunnel, disk.Export);
                    disks.Add(new HyperVInstantDisk(disk.Disk.Key, disk.Disk.CapacityBytes) { SectorSize = disk.Disk.SectorSize, StreamId = tunnel.StreamId, Token = tunnel.Token });
                }

                return await platform.InstantAsync(Host, new HyperVCommand
                {
                    Op = HyperVOps.InstantPresent,
                    Instant = new HyperVInstant(vm.InstantId) { Folder = folder, Disks = disks },
                }, cancellationToken, TimeSpan.FromMinutes(5)).ConfigureAwait(false);
            }
            finally
            {
                // A tunnel the agent did not open is not expected any more.
                foreach (var tunnel in tunnels)
                {
                    tunnel.Forget();
                }
            }
        }

        private void Serve(HyperVTunnel tunnel, INbdExport export)
        {
            var task = Task.Run(async () =>
            {
                Stream stream;
                try
                {
                    stream = await tunnel.Stream.WaitAsync(TimeSpan.FromMinutes(5), _stop.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
                {
                    return;
                }

                await using (stream.ConfigureAwait(false))
                {
                    try
                    {
                        await NbdServer.ServeAsync(stream, export, new NbdServerOptions(), _stop.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or OperationCanceledException or NbdException or ObjectDisposedException or WebSocketException)
                    {
                        // The agent closed the tunnel (a new one replaced it, or the presentation ended).
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Serving an instant disk to {Host} ended", Host.Agent.Host.ComputerName);
                    }
                }
            });
            lock (_serving)
            {
                _serving.RemoveAll(t => t.IsCompleted);
                _serving.Add(task);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            await _stop.CancelAsync().ConfigureAwait(false);
            Task[] serving;
            lock (_serving)
            {
                serving = [.. _serving];
            }

            await Task.WhenAll(serving).WaitAsync(TimeSpan.FromSeconds(30)).ContinueWith(_ => { }, TaskScheduler.Default).ConfigureAwait(false);
            foreach (var item in Enumerable.Reverse(_kept))
            {
                await item.DisposeAsync().ConfigureAwait(false);
            }

            _kept.Clear();
            _stop.Dispose();
        }
    }
}
