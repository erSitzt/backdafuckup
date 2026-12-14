using Backdafuckup.Core.Operations;
using Backdafuckup.Core.Repository;

namespace Backdafuckup.Core.Hypervisor;

/// <summary>
/// Instant VM recovery on a platform (vSphere): VMs of restore points run from an NFS datastore that the backup server
/// serves, until they are migrated to production storage or stopped. Optional on an <see cref="IHypervisorSession"/>.
/// Nothing here deletes a file on the platform: a VM is only unregistered, and only a datastore that is this server's
/// export is unmounted.
/// </summary>
public interface IInstantRecoveryPlatform
{
    /// <summary>What messages call the platform's manager: "vCenter" or "the XCP-ng pool".</summary>
    string ManagerName => "vCenter";

    /// <summary>What messages call its hosts: "ESXi host" or "XCP-ng host".</summary>
    string HostKind => "ESXi host";

    /// <summary>The VMs run on Xen: a computer's Windows keeps its Xen drivers in the boot fixup.</summary>
    bool XenGuests => false;

    /// <summary>The host that would mount the datastore: its NFS addresses, mount limit, and why it cannot (if so).</summary>
    Task<InstantRecoveryHost> GetHostAsync(string hostId, CancellationToken cancellationToken);

    /// <summary>
    /// The files of the VM in its directory of the datastore: per disk a descriptor the host reads and the flat file that
    /// is the restore point's disk. Problems refuse the VM; warnings are logged.
    /// </summary>
    /// <param name="machine">A physical computer's restore point: the VM is built from this, not from <paramref name="metadata"/>.</param>
    /// <param name="datastoreName">The instant recovery's datastore (XCP-ng: its SR's identity follows from it).</param>
    /// <param name="leaveOutExcludedDisks">The disks the restore point does not contain are left out of the VM instead of starting empty.</param>
    InstantRecoveryVmLayout PlanVm(
        RestorePointManifest manifest, VmMetadataBlob metadata, bool keepDiskIdentity, MachineVmSpec? machine = null, string? datastoreName = null, bool leaveOutExcludedDisks = false);

    /// <summary>Mounts the export as an NFS datastore on the host (a ledger row first) and returns the datastore's id.</summary>
    Task<string> MountDatastoreAsync(string hostId, InstantRecoveryDatastore datastore, IArtifactLedger ledger, IOperationLog log, CancellationToken cancellationToken);

    /// <summary>Creates (registers) the VM around the disk files already on the datastore (a ledger row first). It stays powered off.</summary>
    Task<InstantRecoveryVm> CreateVmAsync(InstantRecoveryVmSpec spec, IArtifactLedger ledger, IOperationLog log, CancellationToken cancellationToken);

    Task PowerOnAsync(string vmId, CancellationToken cancellationToken);

    /// <summary>Where the VM is now: whether it exists, its power state, and which of its files are on the datastore and which elsewhere.</summary>
    Task<InstantRecoveryVmState> GetVmStateAsync(string vmId, string datastoreName, CancellationToken cancellationToken);

    /// <summary>Starts moving the VM to production storage (Storage vMotion) and returns the platform's task id.</summary>
    Task<string> StartMigrationAsync(string vmId, InstantRecoveryMigration target, IOperationLog log, CancellationToken cancellationToken);

    Task<InstantRecoveryTask> GetTaskAsync(string taskId, CancellationToken cancellationToken);

    /// <summary>
    /// Powers the VM off and unregisters it (its files stay; they are in the overlay that the server deletes). A question the
    /// VM waits on is answered with Cancel first (vCenter powers nothing off while one is pending; stopping discards what
    /// the VM wrote anyway). Refused with <see cref="InstantRecoveryRefusedException"/> while any of its files is on another
    /// datastore, or for a question without a Cancel. A VM that is gone is fine.
    /// </summary>
    Task RemoveVmAsync(string vmId, string datastoreName, IOperationLog log, CancellationToken cancellationToken);

    /// <summary>
    /// Unmounts the datastore from every host that mounts it, only if it is the given export (name, server, path) and no VM
    /// is registered on it (else <see cref="InstantRecoveryRefusedException"/>). A datastore that is gone is fine.
    /// </summary>
    Task UnmountDatastoreAsync(string datastoreId, InstantRecoveryDatastore datastore, IOperationLog log, CancellationToken cancellationToken);
}

/// <summary>The NFS datastore of an instant recovery: its name on the platform and the export it mounts.</summary>
public sealed record InstantRecoveryDatastore(string Name, string RemoteHost, string RemotePath);

/// <summary>A host for an instant recovery.</summary>
/// <param name="Addresses">Its IPv4 addresses that mount NFS (vSphere: the VMkernel NICs): the export's allowlist.</param>
/// <param name="NfsMounts">NFS datastores it mounts now.</param>
/// <param name="NfsMountLimit">How many it may mount (vSphere: NFS.MaxVolumes); null if unknown.</param>
/// <param name="Problems">Why it cannot take an instant recovery now (disconnected, maintenance mode, mount limit reached).</param>
/// <param name="SwapDatastore">The host's own datastore for swap files; null if it has none (then a VM's swap file, as big as its memory, goes into the instant recovery's datastore).</param>
public sealed record InstantRecoveryHost(
    string Id, string Name, string? ClusterId, string? ResourcePoolId, IReadOnlyList<string> Addresses, int NfsMounts, int? NfsMountLimit, IReadOnlyList<string> Problems,
    string? SwapDatastore = null);

/// <summary>A disk of an instant recovery VM in its directory of the datastore.</summary>
/// <param name="DiskKey">The restore point's disk key.</param>
/// <param name="SourceDiskId">The disk's id at backup time (the VM configuration names its disks by it).</param>
/// <param name="Descriptor">The descriptor's file name, e.g. <c>disk0.vmdk</c>; empty when the disk has none (XCP-ng).</param>
/// <param name="FlatFile">
/// The data file's name, e.g. <c>disk0-flat.vmdk</c> or <c>&lt;vdi-uuid&gt;.vhd</c>: the restore point's disk plus what the VM
/// writes.
/// </param>
/// <param name="Empty">The disk was left out of the backup: its data file starts empty (zeros).</param>
/// <param name="VhdId">The data file is the disk as a dynamic VHD with this unique id (XCP-ng), not the plain disk.</param>
/// <param name="Detach">
/// An empty disk the VM is not to have: XCP-ng's import needs every disk of the VM, so it is attached for the import and
/// detached right after.
/// </param>
public sealed record InstantRecoveryDiskLayout(
    string DiskKey, string SourceDiskId, string Name, long CapacityBytes, string Descriptor, string FlatFile, byte[] DescriptorContent, bool Empty = false, Guid? VhdId = null,
    bool Detach = false);

/// <param name="MemoryBytes">The VM's memory: the size of its swap file (0: the platform makes none on the datastore).</param>
/// <param name="Directory">Where the VM's files go in the datastore; null: a directory of its own (XCP-ng: the SR's directory, shared).</param>
/// <param name="Files">Further files in that directory, by name (XCP-ng: the SR's settings).</param>
public sealed record InstantRecoveryVmLayout(
    IReadOnlyList<InstantRecoveryDiskLayout> Disks, IReadOnlyList<string> Problems, IReadOnlyList<string> Warnings, long MemoryBytes = 0, string? Directory = null,
    IReadOnlyDictionary<string, byte[]>? Files = null);

/// <summary>The VM to register around the files of an instant recovery.</summary>
public sealed record InstantRecoveryVmSpec
{
    public required string Name { get; init; }

    public required string HostId { get; init; }

    public required string DatastoreId { get; init; }

    public required string DatastoreName { get; init; }

    /// <summary>The VM's directory in the datastore.</summary>
    public required string Directory { get; init; }

    public required RestorePointManifest Manifest { get; init; }

    public required VmMetadataBlob Metadata { get; init; }

    /// <summary>The disks: the layout's entries, their descriptors in <see cref="Directory"/>.</summary>
    public required IReadOnlyList<InstantRecoveryDiskLayout> Disks { get; init; }

    /// <summary>The VM folder (null: the datacenter's VM folder).</summary>
    public string? FolderId { get; init; }

    /// <summary>The resource pool (null: the host's cluster's).</summary>
    public string? ResourcePoolId { get; init; }

    /// <summary>Network per NIC device key; NICs not listed keep their network.</summary>
    public IReadOnlyDictionary<string, string> NetworkMap { get; init; } = new Dictionary<string, string>();

    /// <summary>Whether the NICs start connected (off by default: the original may still run with the same addresses).</summary>
    public bool ConnectNics { get; init; }

    /// <summary>A physical computer's restore point: the VM is built from this; <see cref="NetworkMap"/> is keyed by its NICs "0", "1", …</summary>
    public MachineVmSpec? Machine { get; init; }

    /// <summary>The restore point's UEFI boot manager, for the Secure Boot fallback (spec 2026-12-14-1553, E); null: not looked at.</summary>
    public RestoreBootManager? BootManager { get; init; }
}

public sealed record InstantRecoveryVm(string Id, string InstanceUuid, string Name);

/// <summary>Where an instant recovery VM is now.</summary>
/// <param name="FilesOnDatastore">Its files on the instant recovery datastore (swap files not counted).</param>
/// <param name="FilesElsewhere">Its files on other datastores (swap files not counted): after a migration, or a disk added by hand.</param>
/// <param name="Question">
/// A question the VM waits on in vCenter (e.g. "There is no more space for virtual disk …" when its writes passed the
/// write limit): the VM is paused until someone answers it.
/// </param>
public sealed record InstantRecoveryVmState(
    bool Exists, string? Name, string? PowerState, string? HostId, IReadOnlyList<string> FilesOnDatastore, IReadOnlyList<string> FilesElsewhere,
    string? Question = null)
{
    public static InstantRecoveryVmState Gone { get; } = new(false, null, null, null, [], []);
}

/// <summary>
/// Where a migration moves the VM: the datastore (XCP-ng: the SR's UUID), optionally another host and resource pool, thin or
/// thick disks (vSphere).
/// </summary>
public sealed record InstantRecoveryMigration(string DatastoreId, string? HostId = null, string? ResourcePoolId = null, bool Thin = true);

/// <summary>A platform task: "queued", "running", "success" or "error", with its progress and error.</summary>
public sealed record InstantRecoveryTask(string State, int? Progress, string? Error)
{
    public bool Done => State is "success" or "error";
}

/// <summary>An instant recovery operation refused to protect what is not ours (files on other datastores, another datastore).</summary>
public sealed class InstantRecoveryRefusedException(string message) : InvalidOperationException(message);
