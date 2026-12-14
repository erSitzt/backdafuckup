using Backdafuckup.Core.HyperV;

namespace Backdafuckup.Proxy.HyperV;

/// <summary>
/// The Hyper-V host the agent runs on, as the server drives it (spec 2026-12-13-2014): WMI <c>root\virtualization\v2</c>
/// and <c>root\MSCluster</c>, virtdisk.dll. Windows only; tests use a fake.
/// </summary>
public interface IHyperVHost
{
    /// <summary>The host and its cluster, for the hello and the inventory.</summary>
    Task<HyperVHostFacts> FactsAsync(CancellationToken cancellationToken);

    /// <summary>The VMs registered on this host (only <paramref name="vmId"/> if given); in a cluster each node reports the roles it owns.</summary>
    Task<IReadOnlyList<HyperVVm>> VmsAsync(string? vmId, CancellationToken cancellationToken);

    /// <summary>
    /// A recovery checkpoint (<c>CreateSnapshot</c>, type 32768) named <paramref name="name"/>. With consistency 1 and
    /// Hyper-V refusing it (no VSS integration service in the guest), a crash-consistent one with a warning.
    /// </summary>
    Task<HyperVCheckpoint> CheckpointAsync(string vmId, int consistency, string name, CancellationToken cancellationToken);

    /// <summary>The ranges of a checkpoint's frozen file changed since an RCT id (<c>QueryChangesVirtualDisk</c>).</summary>
    Task<HyperVChanges> QueryChangesAsync(string path, string rctId, long length, CancellationToken cancellationToken);

    /// <summary>Turns a recovery checkpoint into a reference point; the checkpoint is gone afterwards.</summary>
    Task<HyperVReferencePoint> ConvertToReferencePointAsync(string snapshotId, CancellationToken cancellationToken);

    /// <summary>Removes a checkpoint; one that is gone already is fine.</summary>
    Task DestroySnapshotAsync(string snapshotId, CancellationToken cancellationToken);

    /// <summary>Removes a reference point; one that is gone already is fine.</summary>
    Task DestroyReferencePointAsync(string referencePointId, CancellationToken cancellationToken);

    /// <summary>The recovery checkpoints and reference points of the host's VMs.</summary>
    Task<IReadOnlyList<HyperVArtifact>> ArtifactsAsync(CancellationToken cancellationToken);

    /// <summary>Creates a VM (<c>DefineSystem</c>) with its disks and NICs and returns its id, with what Hyper-V warned about.</summary>
    Task<(string Id, IReadOnlyList<string> Warnings)> DefineVmAsync(HyperVVmDefinition definition, CancellationToken cancellationToken);

    /// <summary>Starts, shuts down, turns off, removes or deletes a VM (<see cref="HyperVStates"/>).</summary>
    Task SetStateAsync(string vmId, string state, CancellationToken cancellationToken);

    /// <summary>Renames a VM (and its cluster role).</summary>
    Task RenameVmAsync(string vmId, string name, CancellationToken cancellationToken);

    /// <summary>A standard checkpoint of a VM that is off, with the files the VM uses after it (<see cref="HyperVFrozenDisk.Current"/>).</summary>
    Task<HyperVCheckpoint> SafetyCheckpointAsync(string vmId, string name, CancellationToken cancellationToken);

    /// <summary>Applies a checkpoint of the VM and removes it.</summary>
    Task ApplyCheckpointAsync(string vmId, string snapshotId, CancellationToken cancellationToken);

    /// <summary>Removes a checkpoint of the VM, merging the files after it; true when the merge still runs after an hour.</summary>
    Task<bool> RemoveCheckpointAsync(string vmId, string snapshotId, CancellationToken cancellationToken);

    /// <summary>Turns change tracking of a disk file of a VM that is off off and on again (new tracking, new RCT ids).</summary>
    Task ResetTrackingAsync(string vmId, string path, CancellationToken cancellationToken);

    /// <summary>
    /// Instant recovery: whether a login to the agent's loopback target comes from the host's own iSCSI initiator (the
    /// process of its initiator service, with its node name); any other process is refused.
    /// </summary>
    bool AuthorizeInstant(System.Net.IPEndPoint initiator, string initiatorName, int port);

    /// <summary>
    /// Instant recovery: the host's initiator logs in to the target on 127.0.0.1 (once; again after a reboot of the host),
    /// and the disks with these serial numbers are found and taken offline, ready to be pass-through disks. Their numbers,
    /// in the same order.
    /// </summary>
    Task<IReadOnlyList<int>> AttachInstantAsync(int port, string targetName, IReadOnlyList<string> serials, CancellationToken cancellationToken);

    /// <summary>Instant recovery: the initiator logs out of the target and forgets its portal.</summary>
    Task DetachInstantAsync(int port, string targetName, CancellationToken cancellationToken);

    /// <summary>
    /// The end of an instant recovery's move: the VM (off) gets each VHDX file in place of the pass-through disk with the
    /// number given, on the same slot; the first disk is its first boot device (generation 2); its configuration moves to
    /// <paramref name="configurationFolder"/> (the folder of its files, out of the instant recovery's folder); with
    /// <paramref name="clustered"/> it becomes a role of the cluster.
    /// </summary>
    Task<IReadOnlyList<string>> SwapToVhdxAsync(
        string vmId, IReadOnlyList<(int DiskNumber, string Path)> disks, bool clustered, string configurationFolder, CancellationToken cancellationToken);

    /// <summary>
    /// Where the files of a recovery checkpoint that hold the VM's guest state are (spike H6), and whether the VM has a
    /// vTPM. Nothing is opened: the module reads them read-only.
    /// </summary>
    Task<HyperVGuestState> GuestStateAsync(string snapshotId, CancellationToken cancellationToken);

    /// <summary>
    /// Before the first start of a new VM (off, no checkpoints): the staged guest state file replaces the VM's own,
    /// written into it in place. With <paramref name="newKeyProtector"/> the VM gets a new local key protector before and
    /// its vTPM after (its UEFI variables survive a new key protector; the TPM's contents do not).
    /// </summary>
    Task RestoreGuestStateAsync(string vmId, string stagedFile, bool newKeyProtector, CancellationToken cancellationToken);

    /// <summary>
    /// A VM from staged recovery checkpoint files (their <c>.vmcx</c>), copied with a new id and without the disks,
    /// network adapters and DVD drives of the backup, then set up from <paramref name="definition"/> as
    /// <see cref="DefineVmAsync"/> does; its configuration goes into <see cref="HyperVVmDefinition.Path"/>. A copy without
    /// disks is started first: when Hyper-V cannot unwrap the key protector on this host, the answer is
    /// <see cref="HyperVImported.Refused"/> and no VM is created.
    /// </summary>
    Task<HyperVImported> ImportVmAsync(string stagedConfiguration, HyperVVmDefinition definition, CancellationToken cancellationToken);
}

/// <summary>Runs a <see cref="HyperVCommand"/> of the server on the host.</summary>
public static class HyperVModule
{
    public static async Task<HyperVResult> RunAsync(IHyperVHost host, HyperVCommand command, CancellationToken cancellationToken, InstantRecoveries? instant = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(command);
        switch (command.Op)
        {
            case HyperVOps.InstantPresent or HyperVOps.InstantStatus or HyperVOps.InstantMove or HyperVOps.InstantSwitch or HyperVOps.InstantRemove:
                return instant is null
                    ? throw new InvalidOperationException("This agent presents no instant recoveries (it is not the Windows service of a Hyper-V host).")
                    : await instant.RunAsync(command, cancellationToken).ConfigureAwait(false);
            case HyperVOps.Inventory:
                return new HyperVResult
                {
                    Host = await host.FactsAsync(cancellationToken).ConfigureAwait(false),
                    Vms = await host.VmsAsync(string.IsNullOrEmpty(command.VmId) ? null : command.VmId, cancellationToken).ConfigureAwait(false),
                };
            case HyperVOps.Allocated:
                var path = Need(command.Path, "path");
                if (!VhdxDevices.IsVirtualDisk(path))
                {
                    throw new InvalidOperationException($"{path} is not a VHDX file.");
                }

                await using (var chain = await Vhdx.VhdxChain.OpenFilesAsync(path, cancellationToken).ConfigureAwait(false))
                {
                    return new HyperVResult { Changes = new HyperVChanges([.. chain.AllocatedExtents.Select(e => new HyperVRange(e.Offset, e.Length))], NoData: false) };
                }

            case HyperVOps.Checkpoint:
                return new HyperVResult
                {
                    Checkpoint = await host.CheckpointAsync(Need(command.VmId, "vmId"), command.Consistency ?? 1, command.Name ?? "backdafuckup", cancellationToken)
                        .ConfigureAwait(false),
                };
            case HyperVOps.QueryChanges:
                return new HyperVResult
                {
                    Changes = await host.QueryChangesAsync(Need(command.Path, "path"), Need(command.RctId, "rctId"),
                        command.Length ?? throw new InvalidOperationException("query-changes without a length"), cancellationToken).ConfigureAwait(false),
                };
            case HyperVOps.ConvertToReferencePoint:
                return new HyperVResult { ReferencePoint = await host.ConvertToReferencePointAsync(Need(command.SnapshotId, "snapshotId"), cancellationToken).ConfigureAwait(false) };
            case HyperVOps.DestroySnapshot:
                await host.DestroySnapshotAsync(Need(command.SnapshotId, "snapshotId"), cancellationToken).ConfigureAwait(false);
                return new HyperVResult();
            case HyperVOps.DestroyReferencePoint:
                await host.DestroyReferencePointAsync(Need(command.ReferencePointId, "referencePointId"), cancellationToken).ConfigureAwait(false);
                return new HyperVResult();
            case HyperVOps.Artifacts:
                return new HyperVResult { Artifacts = await host.ArtifactsAsync(cancellationToken).ConfigureAwait(false) };
            case HyperVOps.DefineVm:
                var (vmId, warnings) = await host.DefineVmAsync(command.Define ?? throw new InvalidOperationException("define-vm without a definition"), cancellationToken)
                    .ConfigureAwait(false);
                return new HyperVResult { VmId = vmId, Warnings = warnings.Count > 0 ? warnings : null };
            case HyperVOps.SetState:
                await host.SetStateAsync(Need(command.VmId, "vmId"), Need(command.State, "state"), cancellationToken).ConfigureAwait(false);
                return new HyperVResult();
            case HyperVOps.Rename:
                await host.RenameVmAsync(Need(command.VmId, "vmId"), Need(command.Name, "name"), cancellationToken).ConfigureAwait(false);
                return new HyperVResult();
            case HyperVOps.MakeFolder:
                var parent = Need(command.Path, "path");
                var leaf = Need(command.Name, "name");
                if (!System.IO.Path.IsPathFullyQualified(parent) || leaf.IndexOfAny(['\\', '/', ':']) >= 0 || leaf is "." or "..")
                {
                    throw new InvalidOperationException($"make-folder needs a full path and a plain folder name ({parent}, {leaf}).");
                }

                for (var i = 0; i < 100; i++)
                {
                    var folder = System.IO.Path.Combine(parent, i == 0 ? leaf : $"{leaf}_{i}");
                    if (!Directory.Exists(folder) && !File.Exists(folder))
                    {
                        Directory.CreateDirectory(folder);
                        return new HyperVResult { Path = folder };
                    }
                }

                throw new InvalidOperationException($"{parent} has folders {leaf} to {leaf}_99 already; give the restored VM another name.");
            case HyperVOps.SafetyCheckpoint:
                return new HyperVResult
                {
                    Checkpoint = await host.SafetyCheckpointAsync(Need(command.VmId, "vmId"), command.Name ?? "backdafuckup rollback safety checkpoint", cancellationToken)
                        .ConfigureAwait(false),
                };
            case HyperVOps.ApplyCheckpoint:
                await host.ApplyCheckpointAsync(Need(command.VmId, "vmId"), Need(command.SnapshotId, "snapshotId"), cancellationToken).ConfigureAwait(false);
                return new HyperVResult();
            case HyperVOps.RemoveCheckpoint:
                return new HyperVResult
                {
                    Pending = await host.RemoveCheckpointAsync(Need(command.VmId, "vmId"), Need(command.SnapshotId, "snapshotId"), cancellationToken).ConfigureAwait(false),
                };
            case HyperVOps.ResetTracking:
                var tracked = Need(command.Path, "path");
                if (!VhdxDevices.IsVirtualDisk(tracked) || !System.IO.Path.IsPathFullyQualified(tracked))
                {
                    throw new InvalidOperationException($"{tracked} is not the full path of a VHDX file.");
                }

                await host.ResetTrackingAsync(Need(command.VmId, "vmId"), tracked, cancellationToken).ConfigureAwait(false);
                return new HyperVResult();
            case HyperVOps.DeleteFile:
                // Only a virtual disk file, given in full; Windows refuses one a VM has open.
                var file = Need(command.Path, "path");
                if (!VhdxDevices.IsVirtualDisk(file))
                {
                    throw new InvalidOperationException($"{file} is not a VHDX file.");
                }

                File.Delete(file);
                return new HyperVResult();
            case HyperVOps.GuestState:
                var state = await host.GuestStateAsync(Need(command.SnapshotId, "snapshotId"), cancellationToken).ConfigureAwait(false);
                string?[] paths = [state.Configuration, state.GuestState, state.RuntimeState];
                var files = new List<HyperVHostFile>();
                foreach (var p in paths.OfType<string>())
                {
                    files.Add(await GuestStateFileIo.DescribeAsync(p, cancellationToken).ConfigureAwait(false));
                }

                return new HyperVResult { GuestState = state with { Files = files } };
            case HyperVOps.ReadFile:
                return new HyperVResult
                {
                    Data = await GuestStateFileIo.ReadAsync(Need(command.Path, "path"), command.Offset ?? 0, command.Length ?? HyperVGuestStateFiles.PieceBytes, cancellationToken)
                        .ConfigureAwait(false),
                };
            case HyperVOps.WriteFile:
                await GuestStateFileIo.WriteAsync(Need(command.Path, "path"), command.Offset ?? 0, command.Data ?? throw new InvalidOperationException("write-file without data"), cancellationToken)
                    .ConfigureAwait(false);
                return new HyperVResult();
            case HyperVOps.RestoreGuestState:
                var staged = GuestStateFileIo.Staged(Need(command.Path, "path"), ".vmgs");
                try
                {
                    await host.RestoreGuestStateAsync(Need(command.VmId, "vmId"), staged, command.NewKeyProtector == true, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    GuestStateFileIo.TryDropStaging(HyperVGuestStateFiles.StagingFolderOf(staged)!);
                    throw;
                }

                // A staging folder that stays is no reason to fail what was done: it is named instead.
                return new HyperVResult { Warnings = GuestStateFileIo.TryDropStaging(HyperVGuestStateFiles.StagingFolderOf(staged)!) is { } stays ? [stays] : null };
            case HyperVOps.ImportVm:
                var configuration = GuestStateFileIo.Staged(Need(command.Path, "path"), ".vmcx");
                HyperVImported imported;
                try
                {
                    imported = await host.ImportVmAsync(configuration, command.Define ?? throw new InvalidOperationException("import-vm without a definition"), cancellationToken)
                        .ConfigureAwait(false);
                }
                catch
                {
                    GuestStateFileIo.TryDropStaging(HyperVGuestStateFiles.StagingFolderOf(configuration)!);
                    throw;
                }

                List<string> notes = [.. imported.Warnings];
                if (GuestStateFileIo.TryDropStaging(HyperVGuestStateFiles.StagingFolderOf(configuration)!) is { } left)
                {
                    notes.Add(left);
                }

                return imported.Refused is { } refused
                    ? new HyperVResult { Refused = refused, Warnings = notes.Count > 0 ? notes : null }
                    : new HyperVResult
                    {
                        VmId = imported.VmId ?? throw new InvalidDataException("The host imported no VM."), Warnings = notes.Count > 0 ? notes : null,
                        TestStartFailed = imported.TestStartFailed,
                    };
            case HyperVOps.DropStaging:
                GuestStateFileIo.DropStaging(Need(command.Path, "path"));
                return new HyperVResult();
            default:
                throw new InvalidOperationException($"unknown Hyper-V operation {command.Op}");
        }

        string Need(string? value, string name) => string.IsNullOrEmpty(value) ? throw new InvalidOperationException($"{command.Op} without {name}") : value;
    }
}
