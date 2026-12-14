using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using Backdafuckup.Core.DataMover;
using Backdafuckup.Core.Extents;
using Backdafuckup.Core.HyperV;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;
using Backdafuckup.Core.Proxies;

namespace Backdafuckup.HyperV;

/// <summary>
/// Quick rollback: the original VM gets back the content of the restore point by writing only what changed since it.
/// The VM is shut down and a safety checkpoint taken. Resilient change tracking lists, per disk, what changed between the
/// restore point's RCT id and the checkpoint's frozen file; without change data the disk's content is compared with the
/// restore point instead. The host agent writes exactly that from the restore point into the file the VM uses after the
/// checkpoint. Then change tracking of those files is reset, so the next backup reads the disks fully (the writes went
/// past it), and the checkpoint is removed: its files merge. If anything fails before, the checkpoint is applied and the
/// VM is as it was.
/// </summary>
internal sealed partial class HyperVRestoreSession
{
    internal const string SafetyCheckpointName = "backdafuckup rollback safety checkpoint";

    private RollbackState? _rollback;

    private sealed class RollbackState(HyperVHostAgent agent, HyperVVm vm)
    {
        public HyperVHostAgent Agent { get; } = agent;

        public HyperVVm Vm { get; } = vm;

        public bool Prepared { get; set; }

        public bool WasRunning { get; set; }

        public HyperVCheckpoint? Checkpoint { get; set; }

        public Guid? CheckpointArtifact { get; set; }

        public long Changed;

        public long Compared;

        public long Written;
    }

    private async Task<RestoreValidation> ValidateRollbackAsync(CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        if (_plan.Mode != RestoreMode.OriginalLocation)
        {
            errors.Add("A quick rollback writes back into the original VM: choose the original location.");
            return new RestoreValidation(errors, warnings);
        }

        if (_plan.Machine is not null)
        {
            errors.Add("A computer's restore point becomes a new VM; a quick rollback writes back only into a Hyper-V VM that was backed up.");
            return new RestoreValidation(errors, warnings);
        }

        if (_plan.Manifest.DomainController == true)
        {
            // A new VM gets a new VM-Generation-ID, from which AD learns that it was restored (new invocation ID); writing the
            // old blocks into the same VM keeps the ID, and its partners would take its old state as current (USN rollback).
            errors.Add($"{_plan.Manifest.Vm.Name} was a domain controller at the restore point. A quick rollback keeps its VM-Generation-ID, so Active Directory " +
                       "would not notice that it went back in time (USN rollback). Restore it fully instead: the restored VM gets a new VM-Generation-ID.");
            return new RestoreValidation(errors, warnings);
        }

        (HyperVHostAgent Agent, HyperVVm Vm)? found;
        try
        {
            found = await FindOriginalAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            errors.Add(ex.Message);
            return new RestoreValidation(errors, warnings);
        }

        if (found is not { } original)
        {
            errors.Add($"The original VM ({_plan.Manifest.Source.VmId}) no longer exists on {_owner.Address}: restore it fully instead of a quick rollback.");
            return new RestoreValidation(errors, warnings);
        }

        var vm = original.Vm;
        foreach (var disk in _plan.Manifest.Disks)
        {
            var current = vm.Disks.FirstOrDefault(d => string.Equals(d.DiskId, disk.SourceDiskId, StringComparison.OrdinalIgnoreCase));
            if (current is null)
            {
                errors.Add($"{disk.Name} of the restore point is no longer a disk of {vm.Name}: a quick rollback is not possible, restore the VM fully.");
            }
            else if (current.Kind != "vhdx")
            {
                errors.Add($"{disk.Name} of {vm.Name} is a {current.Kind} disk now; a quick rollback writes into VHDX files only: restore the VM fully.");
            }
            else if (current.VirtualSize != disk.CapacityBytes)
            {
                errors.Add($"{disk.Name} of {vm.Name} is {Bytes(current.VirtualSize)} now and was {Bytes(disk.CapacityBytes)} at the restore point: a quick rollback is not possible, restore the VM fully.");
            }
            else if (disk.ChangeToken is not { Kind: HyperVTokens.Kind } token || HyperVTokens.Parse(token.Value) is null)
            {
                warnings.Add($"The restore point has no change tracking id for {disk.Name} (it was backed up without RCT): its content is compared with the restore point, " +
                             "and only what differs is written back.");
            }
        }

        if (vm.Disks.Any(d => d.Path?.EndsWith(".avhdx", StringComparison.OrdinalIgnoreCase) == true))
        {
            warnings.Add($"{vm.Name} has checkpoints of its own; the rollback writes into its current state, they stay as they are.");
        }

        if (vm.State is "saved" or "paused")
        {
            warnings.Add($"{vm.Name} is {vm.State}; it is turned off for the rollback and its saved state is discarded (it would not fit the rolled-back disks).");
        }

        _rollback = new RollbackState(original.Agent, vm);
        if (errors.Count == 0)
        {
            _log.Info($"Quick rollback of {vm.Name} on {original.Agent.Host.ComputerName}: only what changed since the restore point is written back, under a safety checkpoint.");
        }

        return new RestoreValidation(errors, warnings);
    }

    /// <summary>Once: shut the VM down and take the safety checkpoint; then the VM's files are the checkpoint's new differencing files.</summary>
    private async Task<RollbackState> PrepareRollbackAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = _rollback ?? throw new InvalidOperationException("ValidateAsync must be called first.");
            if (state.Checkpoint is not null)
            {
                return state;
            }

            if (state.Prepared)
            {
                throw new InvalidOperationException($"The safety checkpoint of {state.Vm.Name} was not taken; the rollback stopped.");
            }

            state.Prepared = true;
            var host = state.Agent.Host.ComputerName;
            var now = ((await _owner.RunAsync(state.Agent, new HyperVCommand { Op = HyperVOps.Inventory, VmId = state.Vm.Id }, cancellationToken).ConfigureAwait(false)).Vms ?? [])
                .FirstOrDefault(v => string.Equals(v.Id, state.Vm.Id, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"{state.Vm.Name} is no longer registered on {host}; the rollback stopped before writing anything.");
            state.WasRunning = now.State != "off";
            if (state.WasRunning)
            {
                await ShutDownForRollbackAsync(state, now.State, cancellationToken).ConfigureAwait(false);
            }

            var artifact = await _ledger.RecordAsync(HyperVArtifactKinds.RollbackCheckpoint, string.Empty, state.Vm.Id, null, cancellationToken).ConfigureAwait(false);
            try
            {
                state.Checkpoint = (await _owner.RunAsync(state.Agent, new HyperVCommand { Op = HyperVOps.SafetyCheckpoint, VmId = state.Vm.Id, Name = SafetyCheckpointName },
                        cancellationToken, TimeSpan.FromMinutes(10)).ConfigureAwait(false)).Checkpoint
                    ?? throw new InvalidDataException($"The host agent on {host} took no safety checkpoint of {state.Vm.Name}.");
            }
            catch
            {
                await _ledger.UpdateAsync(artifact, ArtifactState.Done, null, CancellationToken.None).ConfigureAwait(false);
                throw;
            }

            state.CheckpointArtifact = artifact;
            await _ledger.UpdateAsync(artifact, ArtifactState.Active, state.Checkpoint.SnapshotId, cancellationToken).ConfigureAwait(false);
            _log.Info($"Safety checkpoint of {state.Vm.Name} taken (\"{SafetyCheckpointName}\"): if the rollback fails, the VM goes back to it.");
            return state;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task ShutDownForRollbackAsync(RollbackState state, string vmState, CancellationToken cancellationToken)
    {
        var turnOff = new HyperVCommand { Op = HyperVOps.SetState, VmId = state.Vm.Id, State = HyperVStates.TurnOff };
        if (vmState != "running")
        {
            _log.Info($"{state.Vm.Name} is {vmState}; turning it off for the rollback (a saved state is discarded).");
            await _owner.RunAsync(state.Agent, turnOff, cancellationToken, TimeSpan.FromMinutes(15)).ConfigureAwait(false);
            return;
        }

        _log.Info($"Shutting down {state.Vm.Name} for the rollback.");
        try
        {
            await _owner.RunAsync(state.Agent, new HyperVCommand { Op = HyperVOps.SetState, VmId = state.Vm.Id, State = HyperVStates.Shutdown }, cancellationToken, TimeSpan.FromMinutes(15))
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
        {
            _log.Warning($"A clean shutdown of {state.Vm.Name} is not possible ({ex.Message}); turning it off.");
            await _owner.RunAsync(state.Agent, turnOff, cancellationToken, TimeSpan.FromMinutes(15)).ConfigureAwait(false);
        }
    }

    /// <summary>A disk of the rollback: what changed since the restore point (or what to compare), and a writer into the VM's current file.</summary>
    private async Task<IDiskWriter> RollbackDiskAsync(RestoreDiskTarget target, CancellationToken cancellationToken)
    {
        var state = await PrepareRollbackAsync(cancellationToken).ConfigureAwait(false);
        var host = state.Agent.Host.ComputerName;
        var frozen = state.Checkpoint!.Disks.FirstOrDefault(d => string.Equals(d.DiskId, target.SourceDiskId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"{target.Name} is no longer a disk of {state.Vm.Name}.");
        var current = frozen.Current ?? throw new InvalidDataException($"The host agent on {host} did not say which file {state.Vm.Name} uses for {target.Name} after the safety checkpoint.");
        var backedUp = _plan.Manifest.Disks.First(d => d.Key == target.DiskKey);
        IReadOnlyList<DiskExtent>? changed = null;
        string why;
        if (backedUp.ChangeToken is { Kind: HyperVTokens.Kind } token && HyperVTokens.Parse(token.Value) is { } since)
        {
            var changes = (await _owner.RunAsync(state.Agent, new HyperVCommand { Op = HyperVOps.QueryChanges, Path = frozen.Chain[0], RctId = since.RctId, Length = frozen.VirtualSize },
                cancellationToken).ConfigureAwait(false)).Changes ?? throw new InvalidDataException($"The host agent on {host} answered no changes for {target.Name}.");
            why = $"Hyper-V has no change tracking data for {target.Name} since the restore point any more (RCT id {since.RctId})";
            if (!changes.NoData)
            {
                changed = [.. changes.Ranges.Where(r => r.Length > 0).Select(r => new DiskExtent(r.Offset, r.Length))];
            }
        }
        else
        {
            why = $"the restore point has no change tracking id for {target.Name}";
        }

        IProxyDisk? compareFile = null;
        IDiskReader? compare = null;
        IProxyDisk? file = null;
        try
        {
            IReadOnlyList<DiskExtent> allocated = [];
            if (changed is null)
            {
                _log.Info($"{target.Name} of {state.Vm.Name}: {why}, so its content is compared with the restore point and only what differs is written back.");
                allocated = [.. ((await _owner.RunAsync(state.Agent, new HyperVCommand { Op = HyperVOps.Allocated, Path = frozen.Chain[0] }, cancellationToken, TimeSpan.FromMinutes(10))
                        .ConfigureAwait(false)).Changes?.Ranges ?? []).Select(r => new DiskExtent(r.Offset, r.Length))];
                compareFile = await _owner.Hosts.OpenFileAsync(state.Agent.ProxyId, frozen.Chain[0], null, cancellationToken).ConfigureAwait(false);
                compare = await compareFile.OpenReaderAsync(4, 8, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var bytes = changed.Sum(e => e.Length);
                Interlocked.Add(ref state.Changed, bytes);
                _log.Info($"{target.Name} of {state.Vm.Name}: {Bytes(bytes)} changed since the restore point ({changed.Count} area(s)); writing them back.");
            }

            file = await _owner.Hosts.UpdateFileAsync(state.Agent.ProxyId, current, cancellationToken).ConfigureAwait(false);
            var writer = await file.OpenWriterAsync(4, 8, cancellationToken).ConfigureAwait(false);
            return new RollbackWriter(this, state, writer, file, current, frozen.VirtualSize, changed, allocated, compare, compareFile);
        }
        catch
        {
            await CloseQuietlyAsync(compare, compareFile, file).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task CloseQuietlyAsync(params IAsyncDisposable?[] items)
    {
        foreach (var item in items)
        {
            if (item is not null)
            {
                try
                {
                    await item.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException)
                {
                    // The failure that led here is the one reported.
                }
            }
        }
    }

    /// <summary>A disk left out of the backup stays as it is in the VM.</summary>
    private async Task<string> LeaveDiskAsync(RestoreDiskTarget target, CancellationToken cancellationToken)
    {
        var state = await PrepareRollbackAsync(cancellationToken).ConfigureAwait(false);
        _log.Info($"{target.Name} of {state.Vm.Name} was not in the backup; the rollback leaves it as it is.");
        return state.Checkpoint!.Disks.FirstOrDefault(d => string.Equals(d.DiskId, target.SourceDiskId, StringComparison.OrdinalIgnoreCase))?.Current ?? target.SourceDiskId;
    }

    /// <summary>All disks written: change tracking of the written files is reset, then the safety checkpoint goes (unless kept).</summary>
    private async Task<RestoredVm> FinishRollbackAsync(CancellationToken cancellationToken)
    {
        var state = _rollback ?? throw new InvalidOperationException("No disk was rolled back.");
        var checkpoint = state.Checkpoint ?? throw new InvalidOperationException("No disk was rolled back.");

        // The host agent wrote past change tracking: new tracking makes the next backup read the disks fully. A merge
        // hands the files' tracking to their parents, so this holds with the checkpoint removed or kept.
        foreach (var disk in checkpoint.Disks.Where(d => d.Current is not null))
        {
            await _owner.RunAsync(state.Agent, new HyperVCommand { Op = HyperVOps.ResetTracking, VmId = state.Vm.Id, Path = disk.Current }, cancellationToken).ConfigureAwait(false);
        }

        // From here on the rollback is final: the VM's files hold the restore point.
        _completed = true;
        if (_plan.KeepSafetySnapshot)
        {
            _log.Info($"The safety checkpoint of {state.Vm.Name} stays (\"{SafetyCheckpointName}\"): it holds the VM as it was before the rollback. " +
                      "Delete it in Hyper-V Manager when it is no longer needed; while it exists the VM runs on a checkpoint.");
        }
        else
        {
            var watch = Stopwatch.StartNew();
            try
            {
                var pending = (await _owner.RunAsync(state.Agent, new HyperVCommand { Op = HyperVOps.RemoveCheckpoint, VmId = state.Vm.Id, SnapshotId = checkpoint.SnapshotId },
                    cancellationToken, TimeSpan.FromMinutes(70)).ConfigureAwait(false)).Pending == true;
                _log.Info(pending
                    ? $"Safety checkpoint of {state.Vm.Name} removed; Hyper-V still merges the rollback into its disks and finishes in the background."
                    : $"Safety checkpoint of {state.Vm.Name} removed (the rollback merged into its disks) in {watch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.CurrentCulture)} s.");
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or IOException or InvalidDataException)
            {
                _log.Warning($"The rollback is done, but the safety checkpoint of {state.Vm.Name} could not be removed ({ex.Message}). " +
                             $"Delete \"{SafetyCheckpointName}\" in Hyper-V Manager; until then the VM runs on it.");
            }
        }

        await _ledger.UpdateAsync(state.CheckpointArtifact!.Value, ArtifactState.Done, null, cancellationToken).ConfigureAwait(false);
        var compared = Interlocked.Read(ref state.Compared);
        _log.Info($"Quick rollback of {state.Vm.Name}: {(compared > 0 ? $"{Bytes(compared)} compared, " : string.Empty)}" +
                  $"{Bytes(Interlocked.Read(ref state.Changed))} changed since the restore point, {Bytes(Interlocked.Read(ref state.Written))} written back. " +
                  "Change tracking was reset: the next backup reads the disks fully.");
        return new RestoredVm(HyperVHypervisorSession.NativeId(state.Vm.Id), state.Vm.Name);
    }

    private async Task<RestoredVm> CompleteRollbackAsync(CancellationToken cancellationToken)
    {
        var state = _rollback ?? throw new InvalidOperationException("No disk was rolled back.");
        if (_plan.PowerOn || state.WasRunning)
        {
            _log.Info($"Starting {state.Vm.Name} again.");
            await _owner.RunAsync(state.Agent, new HyperVCommand { Op = HyperVOps.SetState, VmId = state.Vm.Id, State = HyperVStates.Start }, cancellationToken).ConfigureAwait(false);
        }

        return new RestoredVm(HyperVHypervisorSession.NativeId(state.Vm.Id), state.Vm.Name);
    }

    /// <summary>The rollback failed: the safety checkpoint is applied and removed; without one nothing was written, and a VM that ran is started again.</summary>
    private async Task UndoRollbackAsync()
    {
        if (_rollback is not { Prepared: true } state)
        {
            return;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(75));
        if (state.Checkpoint is not { } checkpoint)
        {
            if (state.WasRunning && await TryAsync(() => _owner.RunAsync(state.Agent, new HyperVCommand { Op = HyperVOps.SetState, VmId = state.Vm.Id, State = HyperVStates.Start },
                    timeout.Token), $"starting {state.Vm.Name} again").ConfigureAwait(false))
            {
                _log.Info($"The rollback stopped before anything was written; {state.Vm.Name} is started again.");
            }

            return;
        }

        try
        {
            await _owner.RunAsync(state.Agent, new HyperVCommand { Op = HyperVOps.ApplyCheckpoint, VmId = state.Vm.Id, SnapshotId = checkpoint.SnapshotId }, timeout.Token,
                TimeSpan.FromMinutes(70)).ConfigureAwait(false);
            await _ledger.UpdateAsync(state.CheckpointArtifact!.Value, ArtifactState.Done, null, CancellationToken.None).ConfigureAwait(false);
            _log.Info($"The rollback failed; {state.Vm.Name} is back as it was before it (the safety checkpoint was applied and removed). " +
                      (state.WasRunning ? "It was running before: start it again." : string.Empty));
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or IOException or InvalidDataException or OperationCanceledException)
        {
            _log.Warning($"The rollback failed and {state.Vm.Name} could not be put back to its safety checkpoint ({ex.Message}). " +
                         $"Apply \"{SafetyCheckpointName}\" in Hyper-V Manager before starting it: its disks may be partly rolled back.");
        }
    }

    /// <summary>
    /// Writes the restore point's data into the VM's current file: exactly the changed areas, or, comparing, the pieces where
    /// the disk now differs from the restore point. Zeros are written as data (the disk holds something else there).
    /// </summary>
    private sealed class RollbackWriter(
        HyperVRestoreSession session, RollbackState state, IDiskBlockWriter writer, IProxyDisk file, string path, long capacity, IReadOnlyList<DiskExtent>? changed,
        IReadOnlyList<DiskExtent> allocated, IDiskReader? compare, IProxyDisk? compareFile) : IDiskWriter
    {
        private const int Piece = 1 << 20;

        /// <summary>Writes go in whole 4 KiB, which suits disks of 512 and of 4096 byte sectors.</summary>
        private const int Align = 4096;

        private long _transferred;
        private int _closed;

        public string DiskId => path;

        public long Capacity => capacity;

        public DiskWriterCapabilities Capabilities => DiskWriterCapabilities.RandomAccess;

        public long TransferredBytes => Interlocked.Read(ref _transferred);

        public async Task WriteAsync(IDiskImageSource image, IProgress<long>? processed, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(image);
            // Comparing: where the disk holds data now or the restore point has some; elsewhere both read as zeros.
            var areas = Areas(changed ?? [.. allocated, .. image.DataExtents]);
            var size = Math.Min(Piece, Math.Min(writer.MaxRequestBytes, compare?.MaxRequestBytes ?? int.MaxValue)) / Align * Align;
            var pieces = new List<(long Offset, int Length)>();
            foreach (var area in areas)
            {
                for (var offset = area.Offset; offset < area.Offset + area.Length; offset += size)
                {
                    pieces.Add((offset, (int)Math.Min(size, area.Offset + area.Length - offset)));
                }
            }

            var done = capacity - pieces.Sum(p => (long)p.Length);
            processed?.Report(done);
            var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(writer.MaxConcurrentRequests, 1, 16), CancellationToken = cancellationToken };
            await Parallel.ForEachAsync(pieces, options, async (piece, ct) =>
            {
                var buffer = ArrayPool<byte>.Shared.Rent(piece.Length);
                var now = compare is null ? null : ArrayPool<byte>.Shared.Rent(piece.Length);
                try
                {
                    var memory = buffer.AsMemory(0, piece.Length);
                    await image.ReadAsync(piece.Offset, memory, ct).ConfigureAwait(false);
                    var write = true;
                    if (compare is not null)
                    {
                        await compare.ReadAsync(piece.Offset, now.AsMemory(0, piece.Length), ct).ConfigureAwait(false);
                        Interlocked.Add(ref state.Compared, piece.Length);
                        write = !memory.Span.SequenceEqual(now.AsSpan(0, piece.Length));
                        if (write)
                        {
                            Interlocked.Add(ref state.Changed, piece.Length);
                        }
                    }

                    if (write)
                    {
                        await writer.WriteAsync(piece.Offset, memory, ct).ConfigureAwait(false);
                        Interlocked.Add(ref _transferred, piece.Length);
                        Interlocked.Add(ref state.Written, piece.Length);
                    }

                    processed?.Report(Interlocked.Add(ref done, piece.Length));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                    if (now is not null)
                    {
                        ArrayPool<byte>.Shared.Return(now);
                    }
                }
            }).ConfigureAwait(false);
            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>The extents widened to whole 4 KiB (within the disk), sorted and merged.</summary>
        private List<DiskExtent> Areas(IEnumerable<DiskExtent> extents)
        {
            var merged = new List<DiskExtent>();
            foreach (var extent in extents.Where(e => e.Length > 0).Select(e => (Start: e.Offset / Align * Align, End: Math.Min(capacity, (e.Offset + e.Length + Align - 1) / Align * Align)))
                         .Where(e => e.End > e.Start).OrderBy(e => e.Start))
            {
                if (merged.Count > 0 && extent.Start <= merged[^1].Offset + merged[^1].Length)
                {
                    var last = merged[^1];
                    merged[^1] = last with { Length = Math.Max(last.Offset + last.Length, extent.End) - last.Offset };
                }
                else
                {
                    merged.Add(new DiskExtent(extent.Start, extent.End - extent.Start));
                }
            }

            return merged;
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }

            await CloseQuietlyAsync(compare, compareFile).ConfigureAwait(false);
            try
            {
                await writer.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                // Closing the handle makes the in-place writes durable on the host (BAT and sector bitmaps).
                try
                {
                    await file.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException)
                {
                    session._log.Warning($"{path}: closing it on the host failed ({ex.Message}).");
                    throw;
                }
            }
        }
    }
}
