namespace Backdafuckup.Core.Repository;

/// <summary>What a proxy holding the repository backs up directly: a disk open on that proxy into a writer of the repository.</summary>
/// <param name="DiskKey">The disk's key in the restore point (its index is written under it).</param>
/// <param name="DeviceHandle">The proxy agent's handle of the open disk (<see cref="Proxies.ProxyDiskLocation.Handle"/>).</param>
/// <param name="BaseRestorePointId">The restore point whose index of <paramref name="BaseDiskKey"/> the changes apply to; null for a full read.</param>
public sealed record DirectDiskRequest(string DiskKey, string DeviceHandle, long CapacityBytes, int ChunkSize, Guid? BaseRestorePointId, string? BaseDiskKey, int Parallelism);

/// <summary>
/// A writer whose repository is held by a backup proxy (spec 2026-11-24-1246): it can back up a disk open on that proxy
/// there, reading, hashing, compressing and storing on the proxy (stage 3, direct).
/// </summary>
public interface IProxyHostedWriter
{
    Guid HostProxyId { get; }

    /// <summary>
    /// Runs the disk backup on the proxy and writes the disk's index into the restore point; returns the proxy's answer
    /// (JSON: the index reference, statistics and counters). <paramref name="changes"/> are the changed extents as JSON;
    /// <paramref name="progress"/> gets the proxy's progress (JSON) as it comes.
    /// </summary>
    Task<ReadOnlyMemory<byte>> BackupDiskOnHostAsync(DirectDiskRequest request, ReadOnlyMemory<byte> changes, IProgress<string>? progress, CancellationToken cancellationToken);
}
