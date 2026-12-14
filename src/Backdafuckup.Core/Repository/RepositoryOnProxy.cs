using Backdafuckup.Core.Arrays;

namespace Backdafuckup.Core.Repository;

/// <summary>What a proxy holding the repository backs up directly: a disk it reads itself into a writer of the repository.</summary>
/// <param name="DiskKey">The disk's key in the restore point (its index is written under it).</param>
/// <param name="DeviceHandle">
/// The proxy agent's handle of the open disk (<see cref="Proxies.ProxyDiskLocation.Handle"/>) when it is read as it is;
/// empty when <see cref="Source"/> says how the proxy reads it.
/// </param>
/// <param name="BaseRestorePointId">The restore point whose index of <paramref name="BaseDiskKey"/> the changes apply to; null for a full read.</param>
public sealed record DirectDiskRequest(string DiskKey, string DeviceHandle, long CapacityBytes, int ChunkSize, Guid? BaseRestorePointId, string? BaseDiskKey, int Parallelism)
{
    /// <summary>How the proxy reads the disk (spec 2026-11-24-1246, stage 4); null: the device under <see cref="DeviceHandle"/>.</summary>
    public DirectDiskSource? Source { get; init; }

    /// <summary>
    /// How many unchanged, stored chunks the proxy reads again and compares with the base restore point after the backup
    /// (the check of an experimental reader); 0: none.
    /// </summary>
    public int UnchangedCheckRegions { get; init; }
}

/// <summary>The kinds of <see cref="DirectDiskSource"/>.</summary>
public static class DirectSourceKinds
{
    /// <summary>An XCP-ng disk's VHD chain in the SR's volume group on an array snapshot LUN open on the proxy.</summary>
    public const string Lvhd = "lvhd";

    /// <summary>A vSphere disk in the VMFS6 datastore on an array snapshot LUN open on the proxy.</summary>
    public const string Vmfs = "vmfs";

    /// <summary>The hypervisor's NBD export of the snapshot disk, which the proxy connects to itself.</summary>
    public const string Nbd = "nbd";

    /// <summary>
    /// A Hyper-V recovery checkpoint's frozen VHDX with its differencing parents, read by the host agent of the node that
    /// has the VM with its own VHDX reader (spec 2026-12-13-2014, C).
    /// </summary>
    public const string HyperVVhdx = "hyperv-vhdx";
}

/// <summary>How a proxy reads a disk itself for a backup there (spec 2026-11-24-1246, stage 4).</summary>
public sealed record DirectDiskSource
{
    /// <summary>One of <see cref="DirectSourceKinds"/>.</summary>
    public required string Kind { get; init; }

    /// <summary>LVHD, VMFS: the proxy agent's handle of the array snapshot LUN.</summary>
    public string? Handle { get; init; }

    /// <summary>LVHD, VMFS: the disk as the platform reported it (the SR or datastore, the chain or the descriptor's path), checked on the LUN.</summary>
    public ArrayDiskFacts? Array { get; init; }

    /// <summary>LVHD, VMFS: the LUN, for messages ("array snapshot bdfu-1a2b3c4d on proxy01 /dev/sdc").</summary>
    /// <remarks>Hyper-V: the host whose files are read ("host HV01").</remarks>
    public string? Where { get; init; }

    /// <summary>Hyper-V: the checkpoint's frozen file, the leaf of the chain the host agent reads (its parents through their locators).</summary>
    public string? Path { get; init; }

    /// <summary>Hyper-V: the chain's files as the host reported them at the checkpoint, leaf first (for messages).</summary>
    public IReadOnlyList<string>? Chain { get; init; }

    /// <summary>Hyper-V: the virtual disk id the frozen file must carry (the disk's id, which stays over checkpoints); null: not checked.</summary>
    public Guid? DiskId { get; init; }

    /// <summary>NBD: the endpoints the platform offers, tried in this order.</summary>
    public IReadOnlyList<DirectNbdEndpoint>? Endpoints { get; init; }

    /// <summary>NBD: connections, and requests in flight per connection.</summary>
    public int Connections { get; init; } = 4;

    public int MaxInFlightPerConnection { get; init; } = 4;
}

/// <summary>An NBD export as the platform offers it.</summary>
/// <param name="TlsHost">The name the server's certificate is checked for (SNI); null: no TLS (only when the platform's settings allow it).</param>
/// <param name="PinnedKey">The base64 SHA-256 of the server certificate's public key the platform reported; null: no TLS.</param>
/// <param name="Description">"10.0.0.5:10809 (host xcp-ng1, network NBD, TLS)", for messages.</param>
public sealed record DirectNbdEndpoint(string Host, int Port, string ExportName, string? TlsHost, string? PinnedKey, string Description);

/// <summary>
/// The proxy cannot read the source it was asked to (no NBD endpoint reachable from there, the reader refused the disk):
/// thrown before anything is written, so the disk can still be read elsewhere.
/// </summary>
public sealed class DirectSourceUnavailableException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>
/// A writer whose repository is held by a backup proxy (spec 2026-11-24-1246): it can back up a disk the proxy reads
/// there, reading, hashing, compressing and storing on the proxy (stages 3 and 4, direct).
/// </summary>
public interface IProxyHostedWriter
{
    Guid HostProxyId { get; }

    /// <summary>"proxy proxy01", for messages.</summary>
    string HostName => $"proxy {HostProxyId}";

    /// <summary>
    /// Runs the disk backup on the proxy and writes the disk's index into the restore point; returns the proxy's answer
    /// (JSON: the index reference, statistics and counters). <paramref name="changes"/> are the changed extents as JSON;
    /// <paramref name="progress"/> gets the proxy's progress (JSON) as it comes.
    /// </summary>
    Task<ReadOnlyMemory<byte>> BackupDiskOnHostAsync(DirectDiskRequest request, ReadOnlyMemory<byte> changes, IProgress<string>? progress, CancellationToken cancellationToken);

    /// <summary>
    /// Proxy to proxy (stage 5): a one-time token with which another proxy's connection to the host's data port writes into
    /// this restore point (and reads the base restore point's indexes).
    /// </summary>
    Task<ProxyWriterGrant> GrantAsync(Guid? baseRestorePointId, CancellationToken cancellationToken) =>
        throw new NotSupportedException($"{HostName} lends no writers.");
}

/// <summary>A token for a repository host's data port, and the writer's handle on a connection made with it.</summary>
public sealed record ProxyWriterGrant(string Token, long WriterHandle);
