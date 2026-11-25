using Backdafuckup.Core.Repository;

namespace Backdafuckup.Storage.Remote;

// Arguments and answers of the repository protocol (spec 2026-11-24-1246). Manifests travel as their own JSON
// (CoreJsonContext / SqlBackupJsonContext) in the data part, chunk id lists as 32 bytes each, indexes in their file format.

/// <summary>Open (or create) a repository at <paramref name="Path"/> on the host; <paramref name="Expected"/> must match its repo.json.</summary>
public sealed record OpenArgs(Guid RepositoryId, string Path, Guid? Expected, int RepackUnusedPercent, long RepackMaxBytesPerRun);

public sealed record CreateArgs(Guid RepositoryId, string Path, int ChunkSize, int CompressionLevel, long PackTargetSize);

/// <summary>A repository as its host sees it once open.</summary>
/// <param name="Imported">Create found a repository at the path and opened it instead (its restore points are imported then).</param>
public sealed record OpenedRepository(
    Guid RepositoryUuid, string Location, int ChunkSize, string Hash, string Compression, int CompressionLevel,
    int FormatVersion, long PackTargetSize, bool LooseChunksMayExist, IReadOnlyList<string> OpenReport, long TotalBytes, long FreeBytes, bool Imported = false);

public sealed record RepoArgs(Guid RepositoryId);

public sealed record IdArgs(Guid RepositoryId, Guid Id);

public sealed record VerifyArgs(Guid RepositoryId, Guid Id, VerifyDepth Depth);

public sealed record HandleArgs(long Handle);

public sealed record HandleAnswer(long Handle);

public sealed record KeyArgs(long Handle, string Key);

public sealed record BlobArgs(long Handle, string Name, string Format);

public sealed record ChunkArgs(long Handle, string Chunk);

public sealed record BeginWriteArgs(Guid RepositoryId, Guid Id, string VmId, long? BasePin);

public sealed record ManifestFound(bool Found, string? Path);

/// <summary>Back up a disk open on the host into the writer <paramref name="Handle"/>; the data part carries the changed extents (JSON).</summary>
public sealed record BackupDiskArgs(long Handle, Guid RepositoryId, DirectDiskRequest Request);

/// <summary>A token for the writer <paramref name="Handle"/>; the base restore point's indexes may be read with it too.</summary>
public sealed record GrantArgs(long Handle, Guid? BaseRestorePointId);

/// <param name="Token">Presented once on the data port, within <see cref="RepositoryHost.TokenLifetime"/>.</param>
/// <param name="WriterHandle">The writer's handle on a connection made with the token.</param>
public sealed record GrantAnswer(string Token, long WriterHandle);

/// <summary>
/// Connect to a repository host's data port (<paramref name="Endpoints"/> "address:port", tried in order; its TLS key
/// pinned by <paramref name="Pin"/>) with <paramref name="Token"/>, and hold its writer <paramref name="WriterHandle"/>.
/// </summary>
/// <param name="HostName">"proxy proxy02", for messages.</param>
public sealed record AttachArgs(
    Guid RepositoryId, Guid RestorePointId, IReadOnlyList<string> Endpoints, string Pin, string Token, long WriterHandle, string HostName, Guid HostProxyId);

/// <summary>
/// Runs a disk backup on the machine that holds the repository (the proxy agent provides it: it has the open devices
/// and the disk pipeline). Returns the answer the server reads (JSON, opaque to the repository host).
/// </summary>
public interface IDirectDiskBackup
{
    /// <summary>Whether it also reads sources itself (<see cref="DirectDiskRequest.Source"/>: array snapshot LUNs, NBD exports), stage 4.</summary>
    bool ReadsSources => false;

    Task<ReadOnlyMemory<byte>> BackupAsync(
        DirectDiskRequest request, ReadOnlyMemory<byte> changes, IBackupRepository repository, IRepositoryWriter writer, IProgress<string> progress, CancellationToken cancellationToken);
}

public sealed record CommitAnswer(string Path);

public sealed record PlanSummary(int Count, long StoredBytes, long RawBytes);

public sealed record DeleteArgs(Guid RepositoryId, Guid Id, long WaitMilliseconds);

public sealed record UpgradeArgs(Guid RepositoryId, long PackTargetSize);

public sealed record PackLooseArgs(Guid RepositoryId, long MaxMilliseconds);

public sealed record FileListing(IReadOnlyList<FileEntry> Files);

public sealed record FileEntry(string Name, int Length);

/// <summary>The stored records of a read plan: per item 32-byte id, 4-byte raw length, then the record.</summary>
public static class StoredItem
{
    public const int HeaderSize = ChunkId.Size + 4;
}
