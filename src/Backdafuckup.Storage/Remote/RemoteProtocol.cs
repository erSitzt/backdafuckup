using Backdafuckup.Core.Repository;

namespace Backdafuckup.Storage.Remote;

// Arguments and answers of the repository protocol (spec 2026-11-24-1246). Manifests travel as their own JSON
// (CoreJsonContext / SqlBackupJsonContext) in the data part, chunk id lists as 32 bytes each, indexes in their file format.

/// <summary>
/// Open (or create) a repository at <paramref name="Path"/> on the host; <paramref name="Expected"/> must match its
/// repo.json. With <paramref name="ObjectStore"/> it is on object storage, which the host reaches itself (spec
/// 2026-11-27-0924); <paramref name="Path"/> then only names it.
/// </summary>
/// <param name="Encryption">The key of an encrypted repository (spec 2026-12-09-2316); hosts announce <c>repository-encryption-v1</c>.</param>
public sealed record OpenArgs(
    Guid RepositoryId, string Path, Guid? Expected, int RepackUnusedPercent, long RepackMaxBytesPerRun, ObjectStoreArgs? ObjectStore = null, RepositoryKeyArgs? Encryption = null);

/// <param name="Encryption">Creates the repository encrypted with this key (for the repository id it names), or opens the encrypted repository found there.</param>
public sealed record CreateArgs(
    Guid RepositoryId, string Path, int ChunkSize, int CompressionLevel, long PackTargetSize, ObjectStoreArgs? ObjectStore = null, RepositoryKeyArgs? Encryption = null);

/// <summary>
/// The key of one encrypted repository as it travels to its host (over the repository connection, TLS): the
/// repository key derived for <paramref name="RepositoryUuid"/>, never the key encryption key it comes from, and how
/// <c>repo.json</c> describes that key (fingerprint and Argon2id parameters, no key material). It stays in the host's
/// memory. <see cref="ToString"/> never shows the key.
/// </summary>
public sealed record RepositoryKeyArgs(Guid RepositoryUuid, string Key, string Fingerprint, string Kdf, int MemoryKiB, int Iterations, int Parallelism, string Salt)
{
    public static RepositoryKeyArgs From(Crypto.RepositoryEncryptionSetup setup)
    {
        ArgumentNullException.ThrowIfNull(setup);
        var key = setup.Key.Export();
        try
        {
            return new RepositoryKeyArgs(setup.RepositoryId, Convert.ToBase64String(key), setup.Fingerprint, setup.Kdf, setup.MemoryKiB, setup.Iterations, setup.Parallelism, setup.Salt);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>The repository key; the caller disposes it.</summary>
    public Crypto.RepositoryKey ToKey()
    {
        var bytes = Convert.FromBase64String(Key);
        try
        {
            return new Crypto.RepositoryKey(bytes);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
        }
    }

    /// <summary>What a new repository is created with; the caller disposes its key.</summary>
    public Crypto.RepositoryEncryptionSetup ToSetup() => new(RepositoryUuid, ToKey(), Fingerprint, Kdf, MemoryKiB, Iterations, Parallelism, Salt);

    /// <summary>Never the key.</summary>
    public override string ToString() => $"key {Fingerprint} of repository {RepositoryUuid}";
}

/// <summary>
/// A repository on S3-compatible object storage held by the host: where it is, its keys (they travel only over the
/// repository connection, TLS, and stay in the host's memory), and how the host holds it (its lease, quota, repacking).
/// </summary>
public sealed record ObjectStoreArgs(
    string Endpoint,
    string Region,
    string Bucket,
    string Prefix,
    bool PathStyle,
    bool ChecksumsWhenRequired,
    string TrustMode,
    IReadOnlyList<string> PinnedSpkiSha256,
    string AccessKey,
    string SecretKey,
    Guid OwnerId,
    string OwnerName,
    bool TakeOver,
    int MinRepackAgeDays,
    long? QuotaBytes,
    int RepackUnusedPercent,
    string? ObjectLockMode = null,
    int ImmutableDays = 0)
{
    /// <summary>S3 Object Lock for a new repository there; null: none (one found there keeps its own).</summary>
    public RepositoryObjectLock? LockSettings() => ObjectLockMode is { } mode ? new RepositoryObjectLock(mode, ImmutableDays) : null;

    /// <summary>Never the secret.</summary>
    public override string ToString() => $"s3://{Bucket}{(Prefix.Length > 0 ? "/" + Prefix : string.Empty)} at {Endpoint}";

    public ObjectStoreOptions Options() => new()
    {
        OwnerId = OwnerId,
        OwnerName = OwnerName,
        TakeOver = TakeOver,
        MinRepackAge = TimeSpan.FromDays(MinRepackAgeDays),
        QuotaBytes = QuotaBytes,
    };
}

/// <summary>A repository as its host sees it once open.</summary>
/// <param name="Imported">Create found a repository at the path and opened it instead (its restore points are imported then).</param>
public sealed record OpenedRepository(
    Guid RepositoryUuid, string Location, int ChunkSize, string Hash, string Compression, int CompressionLevel,
    int FormatVersion, long PackTargetSize, bool LooseChunksMayExist, IReadOnlyList<string> OpenReport, long TotalBytes, long FreeBytes, bool Imported = false)
{
    /// <summary>The fingerprint of the key it is encrypted with; null: not encrypted (or a host from before encryption).</summary>
    public string? EncryptionFingerprint { get; init; }

    /// <summary>Its S3 Object Lock; null: none (or a host from before Object Lock).</summary>
    public RepositoryObjectLock? ObjectLock { get; init; }
}

public sealed record RepoArgs(Guid RepositoryId);

public sealed record IdArgs(Guid RepositoryId, Guid Id);

public sealed record VerifyArgs(Guid RepositoryId, Guid Id, VerifyDepth Depth);

public sealed record HandleArgs(long Handle);

public sealed record HandleAnswer(long Handle);

public sealed record KeyArgs(long Handle, string Key)
{
    /// <summary>
    /// For a read of an index: the caller takes an answer larger than a frame as items (<see cref="RepositoryCaller.CallJoinedAsync"/>).
    /// Hosts before this ignore it and answer in one frame, which fails for an index above <see cref="RepositoryCaller.WholeData"/>.
    /// </summary>
    public bool Pieces { get; init; }
}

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

/// <summary>What <see cref="RepoOp.CopyObject"/> copies.</summary>
public enum CopyObjectKind
{
    RestorePoint,
    SqlBackup,
}

/// <summary>
/// Copy object <paramref name="SourceId"/> from one repository of the host into another under <paramref name="TargetId"/>
/// (the same id for a move between extents, a new one for a copy).
/// </summary>
/// <param name="Mark">The copy job's mark the manifest gets (<see cref="CopyMark"/>); null: the manifest stays as it is.</param>
/// <param name="MaxMBps">At most this many MB/s for the chunks sent (null: no limit).</param>
/// <param name="What">The object in words, for messages.</param>
/// <param name="SourceName">The source in words, for messages.</param>
public sealed record CopyObjectArgs(
    CopyObjectKind Kind, Guid SourceRepositoryId, Guid SourceId, Guid TargetRepositoryId, Guid TargetId, CopyMark? Mark, int? MaxMBps, string What, string SourceName);

/// <summary>The copy as <see cref="CopyOutcome"/> has it; the data part carries the manifest the target committed.</summary>
public sealed record CopyObjectAnswer(string? Path, long Bytes, int Chunks, int ReusedChunks, bool AlreadyThere);

/// <summary>
/// Push the chunks named in the data part (32 bytes each) from repository <paramref name="SourceRepositoryId"/> of this
/// host into the import held attached under <paramref name="Handle"/> (<see cref="RepoOp.PushToAttached"/>).
/// </summary>
public sealed record PushArgs(long Handle, Guid SourceRepositoryId, int? MaxMBps, string What, string SourceName);

/// <summary>The stored bytes pushed.</summary>
public sealed record PushAnswer(long Bytes, int Chunks);

/// <summary>The progress lines of <see cref="RepoOp.CopyObject"/> and <see cref="RepoOp.PushToAttached"/>: "planned N" once, then "sent N" (stored bytes so far).</summary>
public static class CopyProgress
{
    public const string Planned = "planned ";

    public const string Sent = "sent ";
}

/// <summary>Turns the progress lines of a copy or a push (<see cref="CopyProgress"/>) into byte counts: the bytes sent since the line before, and the plan.</summary>
public sealed class CopyProgressReader(Action<long>? copied, Action<long>? planned) : IProgress<string>
{
    private long _sent;

    public void Report(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.StartsWith(CopyProgress.Planned, StringComparison.Ordinal) && Parse(value[CopyProgress.Planned.Length..]) is { } total)
        {
            planned?.Invoke(total);
        }
        else if (value.StartsWith(CopyProgress.Sent, StringComparison.Ordinal) && Parse(value[CopyProgress.Sent.Length..]) is { } sent && sent > _sent)
        {
            copied?.Invoke(sent - _sent);
            _sent = sent;
        }
    }

    /// <summary>The operation ended having sent <paramref name="total"/>: what its last lines did not say yet.</summary>
    public void Finish(long total) => Report(CopyProgress.Sent + total.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static long? Parse(string text) =>
        long.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : null;
}

public sealed record PlanSummary(int Count, long StoredBytes, long RawBytes);

public sealed record DeleteArgs(Guid RepositoryId, Guid Id, long WaitMilliseconds);

public sealed record UpgradeArgs(Guid RepositoryId, long PackTargetSize);

/// <summary>A rollback of a repository on object storage to <paramref name="To"/>; a preview changes nothing.</summary>
public sealed record RollbackArgs(Guid RepositoryId, ObjectStoreArgs ObjectStore, DateTimeOffset To, bool Preview)
{
    public override string ToString() => $"rollback of {RepositoryId} ({ObjectStore}) to {To:yyyy-MM-dd HH:mm:ss} UTC{(Preview ? ", preview" : string.Empty)}";
}

public sealed record PackLooseArgs(Guid RepositoryId, long MaxMilliseconds);

public sealed record FileListing(IReadOnlyList<FileEntry> Files);

public sealed record FileEntry(string Name, int Length);

/// <summary>The stored records of a read plan: per item 32-byte id, 4-byte raw length, then the record.</summary>
public static class StoredItem
{
    public const int HeaderSize = ChunkId.Size + 4;
}

/// <summary>
/// An archive file of a tape set, written on the repository's machine from its repository to a tape drive open there
/// (spec 2026-11-24-1246, tape on the proxy): the chunks never cross the network.
/// </summary>
/// <param name="DeviceId">The drive as the machine's tape channel opened it for the server.</param>
/// <param name="BlockSize">The media pool's block size.</param>
/// <param name="HeaderJson">The file's header, as the tape format writes it.</param>
/// <param name="Key">The set's key for software encryption, or null (the key travels only over the server's TLS connection).</param>
/// <param name="Limit">Bytes the file may take at most (the tape's room less the reserve).</param>
/// <param name="Sequence">The tape's number in its set (for the chunk locations).</param>
public sealed record TapeArchiveArgs(
    Guid RepositoryId, Guid DeviceId, int BlockSize, string HeaderJson, byte[]? Key, Guid SetId, long Limit, int Sequence, int FileNumber);

/// <summary>
/// The archive file written: its summary as the tape format reports it, the stored bytes of its chunks, whether it
/// stopped before every chunk was in (the tape nearly full, or its early warning), and how long the drive took. With
/// <paramref name="TapeFull"/> the file was cut off by the end of the tape and counts for nothing.
/// </summary>
/// <param name="StartBlock">The block the file starts at.</param>
public sealed record TapeArchiveAnswer(
    long StartBlock, ulong FileId, uint Blocks, long Bytes, long Records, string Sha256, long ChunkBytes, bool Stopped, bool EarlyWarning, double DriveSeconds, string? TapeFull = null);

/// <summary>Writes tape archive files from the machine's repositories to its own tape drives (the proxy's agent).</summary>
public interface IHostedTapeArchives
{
    /// <summary>
    /// Writes one archive file with as many of <paramref name="chunks"/> as fit, in that order; the reply's data is the
    /// tape format's chunk location table of those written. Progress reports the stored bytes written so far.
    /// </summary>
    Task<(TapeArchiveAnswer Answer, byte[] Locations)> WriteAsync(
        IChunkLocator repository, TapeArchiveArgs args, IReadOnlyList<ChunkId> chunks, IProgress<string>? progress, CancellationToken cancellationToken);
}
