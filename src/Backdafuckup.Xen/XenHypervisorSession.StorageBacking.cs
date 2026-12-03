using Backdafuckup.Core.Arrays;
using Backdafuckup.Xen.Xapi;

namespace Backdafuckup.Xen;

/// <summary>
/// Which LUN holds an SR: for LVM over iSCSI or FC (LVHD) the SCSI id of its PBDs, which every host must agree on. And the
/// gate of the SRs while an array snapshot of their LUNs is taken: the same per-SR gate our VM snapshots take, so no
/// VM snapshot of ours is half done in the volume group when the array copies it.
/// </summary>
internal sealed partial class XenHypervisorSession : IStorageBackingSource, IStorageSnapshotGate, Core.Hypervisor.IVmStorageLocator, Core.Hypervisor.IVmDiskSource
{
    /// <summary>The SRs of the VM's disks as its backup snapshots them (VBDs of type Disk; [NOBAK] disks and those the job leaves out left out).</summary>
    public async Task<IReadOnlyList<string>?> GetVmStorageIdsAsync(string vmNativeId, Core.Hypervisor.VmDiskSelection? disks, CancellationToken cancellationToken)
    {
        var vmRef = await Xapi.TryGetByUuidAsync("VM", vmNativeId, cancellationToken).ConfigureAwait(false);
        if (vmRef is null)
        {
            return null;
        }

        var vm = await Xapi.GetRecordAsync("VM", vmRef, cancellationToken).ConfigureAwait(false);
        var attached = (await XenBackupSession.DisksAsync(Xapi, vm, new Dictionary<string, System.Text.Json.Nodes.JsonObject>(StringComparer.Ordinal), cancellationToken).ConfigureAwait(false))
            .Where(d => !XenBackupSession.Marked(d.Vdi)).ToList();
        var bootDisk = XenBackupSession.BootDiskKey(vm, attached);
        var choice = Core.Hypervisor.VmDiskSelection.Choose(disks, [.. attached.Select(d => XenBackupSession.Candidate(d.Vbd, d.Vdi, bootDisk))], vm.Str("name_label"));
        return [.. attached.Where(d => !choice.Excluded.Contains(d.Vbd.Str("userdevice"))).Select(d => d.Storage.Str("uuid")).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }

    /// <summary>The VM's disks by device number; [NOBAK] disks are named as never backed up.</summary>
    public async Task<IReadOnlyList<Core.Hypervisor.VmDiskInfo>?> GetVmDisksAsync(string vmNativeId, CancellationToken cancellationToken)
    {
        var vmRef = await Xapi.TryGetByUuidAsync("VM", vmNativeId, cancellationToken).ConfigureAwait(false);
        if (vmRef is null)
        {
            return null;
        }

        var vm = await Xapi.GetRecordAsync("VM", vmRef, cancellationToken).ConfigureAwait(false);
        var attached = await XenBackupSession.DisksAsync(Xapi, vm, new Dictionary<string, System.Text.Json.Nodes.JsonObject>(StringComparer.Ordinal), cancellationToken).ConfigureAwait(false);
        var bootDisk = XenBackupSession.BootDiskKey(vm, attached);
        return [.. attached.Select(d => new Core.Hypervisor.VmDiskInfo(
            d.Vbd.Str("userdevice"), d.Vdi.Str("uuid"), d.Vdi.Str("name_label"), d.Vdi.Long("virtual_size"), d.Vbd.Str("userdevice") == bootDisk, d.Storage.Str("name_label"),
            XenBackupSession.Marked(d.Vdi) ? $"its name contains {XenTags.ExcludeDiskMarker}" : null))];
    }

    public async Task<IAsyncDisposable> HoldAsync(IReadOnlyCollection<string> storageIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(storageIds);
        return new GateHold(await Provider.SnapshotGate.EnterAsync(storageIds, cancellationToken).ConfigureAwait(false));
    }

    private sealed class GateHold(XenSnapshotGate.Lease lease) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            lease.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    public async Task<IReadOnlyList<StorageBacking>> GetStorageBackingAsync(IReadOnlyCollection<string> storageIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(storageIds);
        var srs = await Xapi.GetAllRecordsAsync("SR", cancellationToken).ConfigureAwait(false);
        var pbds = await Xapi.GetAllRecordsAsync("PBD", cancellationToken).ConfigureAwait(false);
        var result = new List<StorageBacking>();
        foreach (var id in storageIds)
        {
            var (srRef, sr) = srs.FirstOrDefault(s => s.Value.Str("uuid") == id);
            if (sr is null)
            {
                result.Add(new StorageBacking(id, StorageLayout.Other, [], $"SR {id} does not exist in pool {Platform.PlatformName}."));
                continue;
            }

            var type = sr.Str("type");
            if (type is not ("lvmoiscsi" or "lvmohba"))
            {
                result.Add(new StorageBacking(id, StorageLayout.Other, [], $"SR {sr.Str("name_label")} is of type {type}; only LVM over iSCSI or FC (lvmoiscsi, lvmohba) lies on an array LUN."));
                continue;
            }

            var scsiIds = pbds.Values.Where(p => p.Str("SR") == srRef).Select(p => p.Map("device_config").GetValueOrDefault("SCSIid")).ToList();
            var distinct = scsiIds.OfType<string>().Where(s => s.Length > 0).Select(Wwns.Normalize).Distinct(StringComparer.Ordinal).ToList();
            result.Add(distinct.Count == 1 && scsiIds.All(s => !string.IsNullOrEmpty(s))
                ? new StorageBacking(id, StorageLayout.Lvhd, distinct, null)
                : new StorageBacking(id, StorageLayout.Lvhd, distinct,
                    distinct.Count == 0 ? $"SR {sr.Str("name_label")} names no SCSI id in its PBDs." : $"The hosts' PBDs of SR {sr.Str("name_label")} name different SCSI ids ({string.Join(", ", distinct)})."));
        }

        return result;
    }
}
