using Backdafuckup.Core.Extents;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;
using Backdafuckup.Core.Repository;

namespace Backdafuckup.Core.DataMover;

/// <summary>How the disks of a backup are read.</summary>
public enum DiskTransportMode
{
    /// <summary>The fastest transport available (NBD); falls back to a streamed export if it cannot be used.</summary>
    Automatic = 0,

    /// <summary>Only NBD (parallel random access, reads only changed blocks); fails if NBD cannot be used.</summary>
    NbdOnly = 1,

    /// <summary>Only the streamed export of the platform (e.g. XAPI export_raw_vdi over HTTPS).</summary>
    HttpExportOnly = 2,
}

/// <param name="DirectProxyId">
/// The proxy that holds the target repository: a disk opened on that very proxy is not read through tunnels, the source
/// is returned as an <see cref="IProxyDiskSource"/> for a backup there (spec 2026-11-24-1246, stage 3).
/// </param>
/// <param name="DirectSources">
/// That proxy also reads sources itself (stage 4): the disks of an array snapshot LUN open there, and the hypervisor's
/// NBD exports (a source that offers them returns their description instead of connecting).
/// </param>
public sealed record DiskReaderOptions(
    int Connections = 4, int MaxInFlightPerConnection = 4, DiskTransportMode Transport = DiskTransportMode.Automatic, Guid? DirectProxyId = null, bool DirectSources = false);

/// <summary>The data of a snapshot disk: either random access (<see cref="IDiskReader"/>) or a stream (<see cref="ISequentialDiskReader"/>).</summary>
public interface IDiskSource : IAsyncDisposable
{
    long Capacity { get; }

    /// <summary>Short transport name for statistics ("nbd", "http-export-vhd", ...).</summary>
    string TransportName { get; }
}

/// <summary>
/// A source read over the network from one host (an NBD export): its address, for the data path's network interfaces
/// (spec 2026-11-27-1346).
/// </summary>
public interface INetworkDiskSource
{
    /// <summary>The host the data comes from, as connected (an address or a name).</summary>
    string RemoteHost { get; }
}

/// <summary>
/// A source the proxy holding the repository reads itself, for a backup there without the data passing the server (spec
/// 2026-11-24-1246): a disk open on that proxy (a hot-added disk, stage 3; an array snapshot LUN, stage 4), or one the
/// proxy reaches on its own (the hypervisor's NBD export, stage 4).
/// </summary>
public interface IProxyDiskSource : IDiskSource
{
    /// <summary>
    /// Where it is open on a proxy, or the proxy that reads it as <see cref="Direct"/> says (its handle empty when that
    /// proxy opens the source itself: a Hyper-V host's files); null: open nowhere yet, the proxy holding the repository
    /// reads it as <see cref="Direct"/> says.
    /// </summary>
    Proxies.ProxyDiskLocation? Location { get; }

    /// <summary>How the proxy reads it; null: the device under <see cref="Location"/>'s handle as it is.</summary>
    Repository.DirectDiskSource? Direct => null;

    /// <summary>The source for reading here after all (a tunnel that waited is opened now); a source not readable here stays as it is.</summary>
    ValueTask<IDiskSource> OpenHereAsync(CancellationToken cancellationToken) => ValueTask.FromResult<IDiskSource>(this);
}

/// <summary>Random-access, thread-safe reader for a (snapshot) disk.</summary>
public interface IDiskReader : IDiskSource
{
    /// <summary>Largest single read the transport accepts.</summary>
    int MaxRequestBytes { get; }

    /// <summary>How many reads may usefully be in flight at once.</summary>
    int MaxConcurrentRequests { get; }

    /// <summary>Fills <paramref name="destination"/> completely with the bytes at <paramref name="offset"/>.</summary>
    ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken);
}

/// <summary>Receives disk data from an <see cref="ISequentialDiskReader"/>. The data is only valid during the call.</summary>
public delegate ValueTask DiskDataSink(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken);

/// <summary>Forward-only reader for transports that can only stream a disk (e.g. an HTTP export).</summary>
public interface ISequentialDiskReader : IDiskSource
{
    /// <summary>
    /// Streams the disk to <paramref name="sink"/>: data regions in strictly increasing, non-overlapping offset order,
    /// never concurrently. Regions that are never passed to the sink are zeros. Can be called once.
    /// </summary>
    Task StreamAsync(DiskDataSink sink, CancellationToken cancellationToken);
}

/// <summary>
/// A source that reads and hashes the disk itself and sends only what the repository lacks ("hash first"; an agent on a
/// computer without changed block tracking). It offers every chunk of the disk by its id, uploads the chunks the sink asks
/// for as stored records, and returns once the disk is done.
/// </summary>
public interface IPrehashedDiskSource : IDiskSource
{
    Task RunAsync(IPrehashedDiskSink sink, CancellationToken cancellationToken);
}

/// <summary>
/// The receiving side of a source that cuts and hashes its chunks itself (a computer's agent): decides what to upload and
/// checks what arrives. Chunks are numbered by the source (a disk's position, or a file tree's running number).
/// </summary>
public interface IPrehashedChunkSink
{
    int ChunkSize { get; }

    /// <summary>
    /// Takes offered chunks (any order, each once; offering one again with the same id is harmless). Returns the chunks to
    /// upload: those the previous restore point and the repository lack, and a few others picked to check the source.
    /// </summary>
    ValueTask<IReadOnlyList<ChunkRequest>> OfferAsync(IReadOnlyList<ChunkOffer> offers, CancellationToken cancellationToken);

    /// <summary>Stores a requested chunk from its stored record; one that was not requested or does not match its id throws.</summary>
    ValueTask ReceiveAsync(long chunk, ChunkId id, ReadOnlyMemory<byte> record, CancellationToken cancellationToken);

    /// <summary>The restore point the chunks go into (a source that sends them to the repository's proxy gets it lent there).</summary>
    Repository.IRepositoryWriter Writer { get; }

    /// <summary>
    /// The source stored requested chunks itself, into the writer lent to it on the proxy that holds the repository (spec
    /// 2026-12-03-1937): those the repository now holds count as received (<paramref name="sending"/> as the target's time);
    /// the others stay requested and are returned, to be sent again. One not requested, or under another id, throws.
    /// </summary>
    ValueTask<IReadOnlyList<long>> ConfirmStoredAsync(IReadOnlyList<SourceStoredChunk> stored, TimeSpan sending, CancellationToken cancellationToken);
}

/// <summary>The receiving side of an <see cref="IPrehashedDiskSource"/>.</summary>
public interface IPrehashedDiskSink : IPrehashedChunkSink
{
    /// <summary>The source's own time reading the disk and hashing/compressing (for the bottleneck).</summary>
    void ReportSource(TimeSpan reading, TimeSpan processing);
}

/// <summary>
/// A source that may send its data straight to the proxy that holds the repository (a computer's agent, spec
/// 2026-12-03-1937): it says when it does, and when it sends through the server again (for the data path).
/// </summary>
public interface IDirectSendingSource
{
    Action<SourceDirectPath?>? DirectChanged { get; set; }
}

/// <summary>The proxy a source sends its data to, and the address (host:port) that took it.</summary>
public sealed record SourceDirectPath(Guid ProxyId, string ProxyName, string Endpoint);

/// <summary>A requested chunk the source stored itself: <paramref name="New"/> when the repository took it now (else it held it), with its stored size.</summary>
public readonly record struct SourceStoredChunk(long Chunk, Repository.ChunkId Id, bool New, long StoredBytes);

/// <summary>
/// A chunk the source read and hashed. <see cref="ChunkId.Zero"/> stands for <paramref name="Count"/> all-zero chunks from
/// <paramref name="Chunk"/> on (free space, or data that read as zeros); <paramref name="ReadBytes"/> is what the source read for it.
/// </summary>
public readonly record struct ChunkOffer(long Chunk, ChunkId Id, int Count = 1, long ReadBytes = 0);

/// <param name="Audit">Requested only to check the source: the chunk matched the previous restore point or the repository.</param>
public readonly record struct ChunkRequest(long Chunk, bool Audit);

/// <summary>
/// A way of reading snapshot disks ("transport mode"): XAPI NBD now; array snapshots over SAN or HotAdd later.
/// The engine picks the transport with the highest priority that can handle a disk.
/// </summary>
public interface IDiskTransport
{
    string Name { get; }

    int Priority { get; }

    ValueTask<bool> CanHandleAsync(SnapshotDisk disk, CancellationToken cancellationToken);

    Task<IDiskSource> OpenReaderAsync(SnapshotDisk disk, DiskReaderOptions options, CancellationToken cancellationToken);
}

/// <summary>
/// The engine's hook around the VM snapshot (backup from storage-array snapshots): called right after the VM snapshot was
/// taken (the guest is thawed already) and once the backup is finished. Null from <see cref="OnVmSnapshotCreatedAsync"/>
/// means the disks are read the normal way.
/// </summary>
public interface ISnapshotLifecycleHook
{
    Task<ArrayReadLease?> OnVmSnapshotCreatedAsync(VmSnapshotContext context, IOperationLog log, CancellationToken cancellationToken);

    /// <summary>
    /// A VM of a planned group will not come (its snapshot failed, it was skipped): the group's array snapshot waits for
    /// one VM less.
    /// </summary>
    void Withdraw(Guid sessionId, int attempt, Guid groupId)
    {
    }
}

/// <summary>What the hook needs of a VM's backup: its job run, connection, session and the previous change tokens.</summary>
/// <param name="Previous">The change token of each disk's previous restore point (null: none).</param>
/// <param name="MaxPeers">How many VMs of the job run can be at this point at once (a batch waits for no more).</param>
/// <param name="RunVms">How many VMs this attempt of the job run backs up (0: unknown): once all have come to this point, wherever their
/// disks are read from, a batch waits for no more.</param>
/// <param name="Attempt">The attempt of the job run (retries come later and are counted on their own).</param>
/// <param name="GroupId">The planned group of VMs on the same volumes the VM belongs to (null: none; it joins whatever batch is open).</param>
/// <param name="GroupSize">How many VMs the group has: its array snapshot is taken once all of them came or dropped out.</param>
/// <param name="FailoverToStandard">
/// When the array path fails for the VM (snapshot, presentation, the disks on the LUN, verify mode, the early release), read it
/// from its VM snapshot as usual (true) or fail it (false: the job's "Failover to standard backup" is off).
/// </param>
/// <param name="PreferredProxyId">
/// The proxy that holds the target repository: preferred for reading the array snapshot, so the disks are backed up there
/// (spec 2026-11-24-1246, stage 4); null: none.
/// </param>
public sealed record VmSnapshotContext(
    Guid SessionId, Guid JobId, Guid ConnectionId, IHypervisorSession Hypervisor, IVmBackupSession Session, IReadOnlyDictionary<string, ChangeToken?> Previous, int MaxPeers = 1,
    int RunVms = 0, int Attempt = 1, Guid? GroupId = null, int GroupSize = 0, bool FailoverToStandard = true, Guid? PreferredProxyId = null,
    IReadOnlyList<Guid>? AllowedProxyIds = null);

/// <summary>
/// The disks of one VM read from an array snapshot instead of from the VM snapshot: their changed extents (asked while the
/// VM snapshot still existed) and readers. Disposing it gives the VM's share of the array snapshot back; the last VM of a
/// batch unpresents and deletes it.
/// </summary>
public abstract class ArrayReadLease : IAsyncDisposable
{
    /// <summary>"array snapshot bdfu-1a2b3c4d-01 of vdi-ds1 on alletra-test", for messages.</summary>
    public abstract string Description { get; }

    /// <summary>The transport recorded for the disks: <c>array-esxi-hotadd</c>, <c>array-vmfs</c> or <c>array-lvhd</c>.</summary>
    public abstract string Transport { get; }

    /// <summary>For the restore point's manifest: which array snapshots, how, and how long the VM snapshot lived.</summary>
    public abstract Repository.ArraySnapshotInfo Info { get; }

    /// <summary>The array's iSCSI portals ("address:port") the reading proxy reaches; empty: Fibre Channel, or not known.</summary>
    public virtual IReadOnlyList<string> Portals => [];

    public abstract ChangedExtents GetChangedExtents(SnapshotDisk disk);

    public abstract ChangeToken? GetNewChangeToken(SnapshotDisk disk);

    public abstract Task<IDiskSource> OpenReaderAsync(SnapshotDisk disk, DiskReaderOptions options, CancellationToken cancellationToken);

    /// <summary>The verify-mode check of one disk (compared with the VM snapshot before it was released); null if none was made.</summary>
    public virtual DiskVerification? GetVerification(SnapshotDisk disk) => null;

    /// <summary>The reader, for messages: "LVHD (XCP-ng LVM storage)".</summary>
    public virtual string Reader => Transport;

    /// <summary>
    /// The reader read a disk wrongly (a check after the VM snapshot was released found it): it is switched off for this
    /// storage system until an administrator turns it back on.
    /// </summary>
    public virtual Task ReportMismatchAsync(SnapshotDisk disk, string details, CancellationToken cancellationToken) => Task.CompletedTask;

    public abstract ValueTask DisposeAsync();
}

/// <summary>A disk read from an array snapshot, checked against another reading: how many regions were compared and how many differed.</summary>
public sealed record DiskVerification(string Method, int Regions, int Mismatches)
{
    public bool Passed => Mismatches == 0;
}

/// <summary>A disk of a restore point exposed as a virtual disk image.</summary>
public interface IDiskImageSource
{
    long Capacity { get; }

    int ChunkSize { get; }

    /// <summary>Regions that contain non-zero data (everything else reads as zeros).</summary>
    IReadOnlyList<DiskExtent> DataExtents { get; }

    /// <summary>Sequential stream over the whole image with parallel prefetch and verification.</summary>
    Stream OpenSequential(int prefetchChunks = 16, int workers = 8);

    ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken);
}

public enum DiskWriterCapabilities
{
    Sequential = 1,
    RandomAccess = 2,
    SkipsZeroRegions = 4,
}

/// <summary>A disk written at any offset (e.g. a disk attached to a proxy, written over NBD).</summary>
public interface IDiskBlockWriter : IAsyncDisposable
{
    long Capacity { get; }

    /// <summary>The largest write in one request.</summary>
    int MaxRequestBytes { get; }

    /// <summary>How many writes may be in flight at once.</summary>
    int MaxConcurrentRequests { get; }

    ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken);

    /// <summary>Makes every acknowledged write durable.</summary>
    ValueTask FlushAsync(CancellationToken cancellationToken);
}

/// <summary>Writes a restored disk to the target platform. The writer pulls the data from the image.</summary>
public interface IDiskWriter : IAsyncDisposable
{
    string DiskId { get; }

    long Capacity { get; }

    DiskWriterCapabilities Capabilities { get; }

    /// <summary>Bytes sent to the platform so far (less than the disk size when empty regions are skipped).</summary>
    long TransferredBytes { get; }

    /// <summary>Writes the whole image; <paramref name="processed"/> receives the image bytes done so far.</summary>
    Task WriteAsync(IDiskImageSource image, IProgress<long>? processed, CancellationToken cancellationToken);
}

/// <summary>
/// A disk written as files instead of blocks, e.g. a Kubernetes volume into a StorageClass without snapshots: the restore
/// reads the file system of the image and streams its files to <see cref="OpenFilesAsync"/>'s channel (in the format of
/// <see cref="MoverFileWriter"/>); <see cref="FinishFilesAsync"/> waits for what the mover put in place.
/// </summary>
public interface IFileLevelDiskWriter : IDiskWriter
{
    /// <summary>For messages, e.g. <c>PVC shop/data-redis-0 (cluster …)</c>.</summary>
    string Description { get; }

    /// <summary>Starts the mover on the new volume; the channel is ready to write once it is connected.</summary>
    Task<IMoverFilesChannel> OpenFilesAsync(CancellationToken cancellationToken);

    /// <summary>Waits for the mover's report of what it put in place, then stops it (the volume stays).</summary>
    Task<MoverFileReport> FinishFilesAsync(CancellationToken cancellationToken);
}
