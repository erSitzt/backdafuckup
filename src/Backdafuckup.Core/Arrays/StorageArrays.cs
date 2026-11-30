using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;

namespace Backdafuckup.Core.Arrays;

/// <summary>How to reach a storage array's management API.</summary>
/// <param name="ServerInstanceId">This backup server's id: written into every object it creates, the proof that it is ours.</param>
public sealed record ArrayConnectionSettings(
    string Address, int Port, string UserName, string Password, TlsTrustMode TrustMode, IReadOnlyList<string> PinnedSpkiSha256, string ServerInstanceId);

/// <summary>A licensed feature of the array and when it expires (null: permanent).</summary>
public sealed record ArrayLicense(string Name, DateTimeOffset? ExpiresUtc);

/// <summary>What the array says about itself and the account, for the connection test.</summary>
/// <param name="Privileges">What the account may do (e.g. the array role "edit").</param>
/// <param name="SessionTimeout">Idle timeout of an API session.</param>
public sealed record ArrayInfo(
    string Name, string Model, string Serial, string SystemWwn, string OsVersion, string ApiVersion, IReadOnlyList<ArrayLicense> Licenses,
    IReadOnlyList<string> Privileges, TimeSpan? SessionTimeout);

/// <summary>A volume of the array (a LUN of a datastore or SR, or a snapshot).</summary>
/// <param name="Id">The array's numeric id (snapshots name their base by it).</param>
/// <param name="CopyOfId">For a snapshot: the id of the volume it is a copy of.</param>
/// <param name="ReplicationRole">
/// For a volume replicated synchronously to another array (HPE Peer Persistence): <see cref="ArrayReplicationRoles"/>
/// on this array; null if it is not replicated. Both arrays show such a volume with the same WWN.
/// </param>
public sealed record ArrayVolume(
    string Uid, long Id, string Name, string Wwn, long SizeBytes, string Type, long? CopyOfId, string? Comment, bool ReadOnly, string? Domain,
    string? ReplicationRole = null)
{
    public bool IsSnapshot => Type == ArrayVolumeTypes.Snapshot;
}

/// <summary>
/// The side of a replicated volume. A snapshot is taken only on the primary side: the secondary has the hosts' writes
/// only while its group runs in sync, and a snapshot of a stopped group would be an older disk than its change tracking
/// says.
/// </summary>
public static class ArrayReplicationRoles
{
    public const string Primary = "primary";

    public const string Secondary = "secondary";
}

public static class ArrayVolumeTypes
{
    public const string Base = "base";

    public const string Snapshot = "snapshot";

    public const string Clone = "clone";
}

/// <summary>A host object of the array with its iSCSI initiator names.</summary>
public sealed record ArrayHost(string Uid, string Name, IReadOnlyList<string> IscsiNames, string? Persona, string? Domain);

/// <summary>
/// A host object to create for one iSCSI initiator (a backup proxy), see <see cref="IStorageArraySession.CreateHostAsync"/>.
/// <paramref name="Domain"/> null: in no domain.
/// </summary>
/// <param name="Windows">A Windows proxy (persona WindowsServer) rather than a Linux one (Generic-ALUA).</param>
public sealed record ArrayHostRequest(string Name, string IscsiName, string? Domain, string Comment, bool Windows = false)
{
    /// <summary>A host object name for a proxy: "bdfu-" and the proxy's name, other characters than letters, digits, '.', '-' and '_' as '-', at most 31.</summary>
    public static string NameFor(string proxyName)
    {
        ArgumentNullException.ThrowIfNull(proxyName);
        var cleaned = new string([.. proxyName.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '-')]).Trim('-', '.', '_');
        var name = "bdfu-" + (cleaned.Length == 0 ? "proxy" : cleaned);
        return name.Length <= 31 ? name : name[..31].TrimEnd('-', '.', '_');
    }
}

/// <summary>
/// One change on the array, described before it is made: the API call exactly as it is sent, and the line of the array's
/// own CLI that does the same (for an administrator who would rather make the change by hand).
/// </summary>
public sealed record ArrayChange(string Title, string Method, string Path, string Body, string Cli, string UndoCli);

/// <summary>An iSCSI port of the array: where initiators log in.</summary>
public sealed record ArrayIscsiPortal(string Address, string? TargetIqn, string Port);

/// <summary>
/// Snapshots of several volumes at once (one per volume; consistent across them only if the array can). Never with a
/// retention: <paramref name="Expiry"/> is the safety net that removes a forgotten snapshot.
/// </summary>
/// <param name="NameBase">Our snapshots are named <c>NameBase-01</c>, <c>-02</c>, …</param>
public sealed record ArraySnapshotRequest(IReadOnlyList<ArrayVolume> Volumes, string NameBase, string Comment, bool ReadOnly, TimeSpan Expiry);

/// <summary>A snapshot this server took.</summary>
public sealed record ArraySnapshot(string Uid, long Id, string Name, string Wwn, string SourceUid, long SourceId, string SourceName, DateTimeOffset ExpiresUtc);

/// <summary>A volume presented (exported) to one host object: the host sees it as this LUN.</summary>
public sealed record ArrayPresentation(string Uid, int Lun, string Wwn, string HostName, string VolumeName);

/// <summary>
/// A type of storage system, as the console offers it: what it is, how the server reaches its management API and which
/// account it needs, and which storage on it backups can read from its snapshots.
/// </summary>
/// <param name="Kind">The id stored with a storage system: "AlletraMp".</param>
/// <param name="Name">"HPE Alletra Storage MP B10000".</param>
/// <param name="Api">The management API the server talks to: "WSAPI".</param>
/// <param name="AccountLabel">What the console calls the account: "WSAPI user".</param>
/// <param name="AccountHint">The rights the account needs, in one sentence.</param>
/// <param name="Storage">The storage whose VMs backups read from array snapshots: "XCP-ng LVM storage over iSCSI or Fibre Channel".</param>
public sealed record StorageArrayType(
    string Kind, string Name, string Vendor, int DefaultPort, string Api, string AccountLabel, string AccountHint, IReadOnlyList<string> Storage);

/// <summary>A storage array type (e.g. HPE Alletra MP) and how to talk to it.</summary>
public interface IStorageArrayProvider
{
    /// <summary>"AlletraMp".</summary>
    string Kind { get; }

    /// <summary>What the type is, for the console.</summary>
    StorageArrayType Type { get; }

    /// <summary>Signs in, reads the facts and signs out; throws with a message naming the address on failure.</summary>
    Task<ArrayInfo> TestConnectionAsync(ArrayConnectionSettings settings, CancellationToken cancellationToken);

    Task<IStorageArraySession> OpenAsync(ArrayConnectionSettings settings, CancellationToken cancellationToken);
}

/// <summary>
/// A signed-in session to an array. Every object it creates is recorded in the ledger before the call, and named and
/// commented so that it is recognisably this server's; objects it did not create are never changed or deleted.
/// </summary>
public interface IStorageArraySession : IAsyncDisposable
{
    ArrayInfo Info { get; }

    /// <summary>The volumes with these WWNs (any notation: with or without colons, any case).</summary>
    Task<IReadOnlyList<ArrayVolume>> FindVolumesByWwnAsync(IReadOnlyCollection<string> wwns, CancellationToken cancellationToken);

    Task<IReadOnlyList<ArrayHost>> ListHostsAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<ArrayIscsiPortal>> GetIscsiPortalsAsync(CancellationToken cancellationToken);

    /// <summary>What <see cref="CreateHostAsync"/> would change for <paramref name="request"/>, without changing anything.</summary>
    IReadOnlyList<ArrayChange> DescribeHostCreation(ArrayHostRequest request);

    /// <summary>
    /// Creates a host object for one iSCSI initiator, exactly as <see cref="DescribeHostCreation"/> describes it, and only
    /// when an administrator asks for it. Refuses, changing nothing, when a host object lists the initiator already or has
    /// the name. Host objects are never changed or deleted by the backup server afterwards.
    /// </summary>
    Task<ArrayHost> CreateHostAsync(ArrayHostRequest request, CancellationToken cancellationToken);

    /// <summary>One snapshot per volume of the request, each recorded in the ledger before it is taken.</summary>
    Task<IReadOnlyList<ArraySnapshot>> CreateSnapshotsAsync(ArraySnapshotRequest request, IArtifactLedger ledger, IOperationLog log, CancellationToken cancellationToken);

    /// <summary>Moves the expiry of a snapshot that is still in use (the safety net would otherwise remove it).</summary>
    Task ExtendExpiryAsync(ArraySnapshot snapshot, TimeSpan expiry, CancellationToken cancellationToken);

    /// <summary>Presents a snapshot to exactly one host object (never a host set), recorded in the ledger first.</summary>
    Task<ArrayPresentation> PresentAsync(ArraySnapshot snapshot, string hostName, IArtifactLedger ledger, CancellationToken cancellationToken);

    Task UnpresentAsync(ArrayPresentation presentation, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes a snapshot after checking every proof that it is ours: name prefix, this server's id in its comment, a
    /// snapshot, a copy of the recorded base. Refuses (throws) otherwise.
    /// </summary>
    Task DeleteSnapshotAsync(ArraySnapshot snapshot, CancellationToken cancellationToken);

    /// <summary>Snapshots and presentations of this server on the array (for the orphan scan).</summary>
    Task<IReadOnlyList<ProviderArtifact>> FindTaggedAsync(CancellationToken cancellationToken);

    /// <summary>Removes a leftover from the ledger (a presentation, then a snapshot), with the same proofs as above.</summary>
    Task CleanupArtifactAsync(ProviderArtifact artifact, IOperationLog log, CancellationToken cancellationToken);
}

/// <summary>Ledger kinds of array objects and of what a host made of them.</summary>
public static class ArrayArtifactKinds
{
    /// <summary>An array snapshot (NativeId: its uid; NativeRef: its name; Data: <see cref="ArraySnapshot"/> as JSON).</summary>
    public const string Snapshot = "array.snapshot";

    /// <summary>A presentation (VLUN) of a snapshot to a host object (NativeId: its uid; Data: <see cref="ArrayPresentation"/>).</summary>
    public const string Presentation = "array.vlun";

    /// <summary>A host object created for a proxy (only when an administrator asks).</summary>
    public const string Host = "array.host";

    /// <summary>A snapshot LUN resignatured and mounted as a temporary datastore on an ESXi host.</summary>
    public const string EsxTempDatastore = "vsphere.temp-datastore";

    /// <summary>A detached SCSI LUN whose state an ESXi host still keeps.</summary>
    public const string EsxScsiLunState = "vsphere.scsi-lun-state";

    /// <summary>A snapshot LUN logged in on a proxy.</summary>
    public const string ProxyLun = "proxy.lun";
}

/// <summary>How the disks of a datastore or SR lie on its LUN.</summary>
public enum StorageLayout
{
    Other,

    /// <summary>XCP-ng LVM SR: VHDs in logical volumes.</summary>
    Lvhd,

    Vmfs5,

    Vmfs6,
}

/// <summary>The LUNs behind a hypervisor storage (SR, datastore), or why it cannot be read from array snapshots.</summary>
public sealed record StorageBacking(string StorageId, StorageLayout Layout, IReadOnlyList<string> LunWwns, string? Refusal);

/// <summary>Optional on a hypervisor session: which LUNs hold a storage.</summary>
public interface IStorageBackingSource
{
    Task<IReadOnlyList<StorageBacking>> GetStorageBackingAsync(IReadOnlyCollection<string> storageIds, CancellationToken cancellationToken);
}

/// <summary>
/// Optional on a hypervisor session: holds off our own snapshot operations on these storages while an array snapshot is
/// taken, so that none of them is half done on the LUN.
/// </summary>
public interface IStorageSnapshotGate
{
    Task<IAsyncDisposable> HoldAsync(IReadOnlyCollection<string> storageIds, CancellationToken cancellationToken);
}

/// <summary>WWN notation: lower-case hex without separators (and without a leading "naa." or SCSI "3").</summary>
public static class Wwns
{
    public static string Normalize(string wwn)
    {
        ArgumentNullException.ThrowIfNull(wwn);
        var text = wwn.Trim().ToLowerInvariant();
        if (text.StartsWith("naa.", StringComparison.Ordinal))
        {
            text = text[4..];
        }

        text = new string(text.Where(Uri.IsHexDigit).ToArray());

        // A SCSI id (XCP-ng's SCSIid) is the designator type "3" followed by the NAA identifier.
        return text.Length == 33 && text[0] == '3' ? text[1..] : text;
    }
}

/// <summary>A member of a disk's chain on its storage as the platform reported it at the snapshot (leaf first).</summary>
/// <param name="Id">The platform's id of the member (XCP-ng: the VDI uuid, which names its LVHD volume).</param>
/// <param name="PhysicalUtilisation">The member's size on the storage (XCP-ng LVHD: its logical volume).</param>
public sealed record ArrayChainMember(string Id, long VirtualSize, long PhysicalUtilisation);

/// <summary>Where one disk of a VM snapshot lies: its storage, the layout there, and its chain on it.</summary>
/// <param name="Writer">
/// The platform version that writes the storage, when it matters to a reader (vSphere: the highest ESXi version among the
/// hosts that mount the datastore, e.g. "ESXi 7.0.3"). Verify mode is kept per writer: a new one is verified on its own.
/// </param>
public sealed record ArrayDiskFacts(string StorageId, StorageLayout Layout, IReadOnlyList<ArrayChainMember> Chain, string? Writer = null);

/// <summary>
/// Optional on a VM backup session: what is needed to read its disks from an array snapshot of their storage instead of
/// from the VM snapshot (recorded while the VM snapshot exists, before it is released early).
/// </summary>
public interface IArraySnapshotFacts
{
    /// <summary>
    /// Per disk key, asked only on the array path (it costs platform calls); a disk missing here is not readable from an
    /// array snapshot, and the VM takes the normal path.
    /// </summary>
    Task<IReadOnlyDictionary<string, ArrayDiskFacts>> GetArrayDisksAsync(CancellationToken cancellationToken);
}
