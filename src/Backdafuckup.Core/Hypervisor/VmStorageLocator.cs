namespace Backdafuckup.Core.Hypervisor;

/// <summary>
/// Where a VM's disks lie, read without a snapshot: a job with backup from storage snapshots groups its VMs by the array
/// volumes they share before it starts, so each volume is snapshotted once for all of them.
/// </summary>
public interface IVmStorageLocator
{
    /// <summary>
    /// The storage ids (XCP-ng: SR uuids; vSphere: datastore ids) of the disks a backup of the VM reads, sorted; disks the
    /// backup leaves out (marked [NOBAK], independent, left out by the job's <paramref name="disks"/>) are not counted.
    /// Null when the VM does not exist.
    /// </summary>
    Task<IReadOnlyList<string>?> GetVmStorageIdsAsync(string vmNativeId, VmDiskSelection? disks, CancellationToken cancellationToken);
}

/// <summary>A platform whose VMs' disks can be listed without a snapshot: for the choice of the disks a job leaves out.</summary>
public interface IVmDiskSource
{
    /// <summary>The VM's disks in the platform's order, with the disks no backup reads; null when the VM does not exist.</summary>
    Task<IReadOnlyList<VmDiskInfo>?> GetVmDisksAsync(string vmNativeId, CancellationToken cancellationToken);
}

/// <summary>A disk of a VM as the platform has it now.</summary>
/// <param name="Bootable">The platform marks it as the disk the VM boots from.</param>
/// <param name="NotBackedUp">Why no backup reads it (marked [NOBAK], an independent disk, …); null if a backup reads it.</param>
public sealed record VmDiskInfo(string Key, string SourceDiskId, string Name, long CapacityBytes, bool Bootable, string? StorageName, string? NotBackedUp)
{
    public VmDiskCandidate Candidate => new(Key, SourceDiskId, Name, CapacityBytes, Bootable);
}
