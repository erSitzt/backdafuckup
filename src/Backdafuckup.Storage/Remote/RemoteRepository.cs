using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Backdafuckup.Core.Repository;

namespace Backdafuckup.Storage.Remote;

/// <summary>
/// A repository held by a host elsewhere (a backup proxy), as the backup server uses it (spec 2026-11-24-1246). Every
/// call goes to the host through the current connection (<paramref name="connection"/>; null while the host is not
/// connected, which fails the call at once). Chunks travel as stored records: the server encodes what it writes and
/// decodes and checks what it reads; the host decodes and checks every record it is given. Writers, pins and readers
/// belong to the connection they were made on.
/// </summary>
/// <param name="name">For messages: "proxy proxy01".</param>
/// <param name="objectStore">For a repository on object storage that the host reaches itself: where it is and its keys (sent with each open).</param>
/// <param name="encryption">For an encrypted repository: its key (sent with each open; the host must announce <c>repository-encryption-v1</c>).</param>
public sealed class RemoteRepository(
    Guid repositoryId, string path, Guid expectedUuid, Func<RepositoryCaller?> connection, string name, int repackUnusedPercent = 20, long repackMaxBytesPerRun = 256L << 30,
    Guid? hostProxyId = null, ObjectStoreArgs? objectStore = null, RepositoryKeyArgs? encryption = null)
    : IBackupRepository, IChunkLocator, IRepositoryTransfer, IRepositoryMaintenance
{
    /// <summary>The proxy that holds the repository (its writers can back up disks open there); null when not known.</summary>
    public Guid? HostProxyId => hostProxyId;

    private readonly SemaphoreSlim _opening = new(1, 1);
    private RepositoryCaller? _openedOn;
    private OpenedRepository? _opened;
    private StorageStats _stats = new(0, 0);

    /// <summary>The server's id of the repository (its catalog row).</summary>
    public Guid RepositoryId => repositoryId;

    /// <summary>"proxy proxy01".</summary>
    public string HostName => name;

    public RepositoryInfo Info
    {
        get
        {
            var opened = _opened ?? throw new InvalidOperationException($"The repository at {path} on {name} was not opened.");
            return new RepositoryInfo(opened.RepositoryUuid, $"{name}:{opened.Location}", opened.ChunkSize, opened.Hash, opened.Compression, opened.CompressionLevel);
        }
    }

    public IChunkReader Chunks => new RemoteChunkReader(this);

    public int FormatVersion => _opened?.FormatVersion ?? 0;

    public long PackTargetSize => _opened?.PackTargetSize ?? 0;

    public bool LooseChunksMayExist => _opened?.LooseChunksMayExist ?? false;

    public IReadOnlyList<string> OpenReport => _opened?.OpenReport ?? [];

    /// <summary>The fingerprint of the key the repository is encrypted with, as its host opened it; null: not encrypted.</summary>
    public string? EncryptionFingerprint => _opened?.EncryptionFingerprint;

    public int RepackUnusedPercent { get; set; } = repackUnusedPercent;

    public long RepackMaxBytesPerRun { get; set; } = repackMaxBytesPerRun;

    /// <summary>Opens the repository on its host (on this connection); the server's repository manager calls it once before use.</summary>
    public async Task<RepositoryCaller> EnsureOpenAsync(CancellationToken cancellationToken)
    {
        var caller = connection() ?? throw new IOException($"{name} is not connected: the repository at {path} cannot be reached.");
        if (ReferenceEquals(caller, _openedOn) && caller.Connected)
        {
            return caller;
        }

        await _opening.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(caller, _openedOn))
            {
                var opened = await caller.CallAsync<OpenedRepository>(
                    RepoOp.Open, new OpenArgs(repositoryId, path, expectedUuid, RepackUnusedPercent, RepackMaxBytesPerRun, objectStore, encryption), cancellationToken).ConfigureAwait(false);
                if (encryption is not null && !string.Equals(opened.EncryptionFingerprint, encryption.Fingerprint, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"{name} opened the repository at {path} without its encryption (key {encryption.Fingerprint}); its agent is older than encryption at rest. Update the agent.");
                }

                _opened = opened;
                _stats = new StorageStats(_opened.TotalBytes, _opened.FreeBytes);
                _openedOn = caller;
            }

            return caller;
        }
        finally
        {
            _opening.Release();
        }
    }

    // ---- Repository ----

    public IRepositoryWriter BeginWrite(Guid restorePointId, string vmId, IRestorePointPin? basePin) =>
        BeginWriteAsync(restorePointId, vmId, basePin, CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public async ValueTask<IRepositoryWriter> BeginWriteAsync(Guid restorePointId, string vmId, IRestorePointPin? basePin, CancellationToken cancellationToken)
    {
        var caller = await EnsureOpenAsync(cancellationToken).ConfigureAwait(false);
        var basePinHandle = basePin is RemotePin pin && ReferenceEquals(pin.Caller, caller) ? pin.Handle : (long?)null;
        var handle = (await caller.CallAsync<HandleAnswer>(RepoOp.BeginWrite, new BeginWriteArgs(repositoryId, restorePointId, vmId, basePinHandle), cancellationToken).ConfigureAwait(false)).Handle;
        return new RemoteWriter(this, caller, handle, restorePointId);
    }

    /// <summary>
    /// A writer the host holds for this connection already (lent with a token: proxy to proxy, stage 5), not begun here;
    /// releasing it only lets go of it on this connection.
    /// </summary>
    public IRepositoryWriter AttachWriter(long handle, Guid restorePointId) =>
        new RemoteWriter(this, _openedOn ?? throw new InvalidOperationException($"The repository on {name} is not open on this connection."), handle, restorePointId);

    public async IAsyncEnumerable<ManifestInfo> ListRestorePointsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var caller = await EnsureOpenAsync(cancellationToken).ConfigureAwait(false);
        await foreach (var item in caller.StreamAsync(RepoOp.ListRestorePoints, new RepoArgs(repositoryId), default, cancellationToken).ConfigureAwait(false))
        {
            using (item)
            {
                var info = RepositoryCaller.Read<CommitAnswer>(item);
                yield return new ManifestInfo(Manifest(item.Data.Span).RestorePointId, $"{name}:{info.Path}", Manifest(item.Data.Span));
            }
        }
    }

    public async Task<ManifestInfo?> TryGetManifestAsync(Guid restorePointId, CancellationToken cancellationToken)
    {
        var caller = await EnsureOpenAsync(cancellationToken).ConfigureAwait(false);
        using var reply = await caller.CallAsync(RepoOp.TryGetManifest, new IdArgs(repositoryId, restorePointId), default, cancellationToken).ConfigureAwait(false);
        var found = RepositoryCaller.Read<ManifestFound>(reply);
        return found.Found ? new ManifestInfo(restorePointId, $"{name}:{found.Path}", Manifest(reply.Data.Span)) : null;
    }

    public async Task<IRestorePointReader> OpenRestorePointAsync(Guid restorePointId, CancellationToken cancellationToken)
    {
        var caller = await EnsureOpenAsync(cancellationToken).ConfigureAwait(false);
        using var reply = await caller.CallAsync(RepoOp.OpenRestorePoint, new IdArgs(repositoryId, restorePointId), default, cancellationToken).ConfigureAwait(false);
        return new RemoteReader(this, caller, RepositoryCaller.Read<HandleAnswer>(reply).Handle, Manifest(reply.Data.Span));
    }

    public IRestorePointPin Pin(Guid restorePointId) => PinAsync(restorePointId, CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public async ValueTask<IRestorePointPin> PinAsync(Guid restorePointId, CancellationToken cancellationToken)
    {
        var caller = await EnsureOpenAsync(cancellationToken).ConfigureAwait(false);
        var handle = (await caller.CallAsync<HandleAnswer>(RepoOp.Pin, new IdArgs(repositoryId, restorePointId), cancellationToken).ConfigureAwait(false)).Handle;
        return new RemotePin(caller, handle, restorePointId);
    }

    public async Task DeleteRestorePointAsync(Guid restorePointId, CancellationToken cancellationToken) =>
        await (await EnsureOpenAsync(cancellationToken).ConfigureAwait(false)).CallAsync(RepoOp.DeleteRestorePoint, new IdArgs(repositoryId, restorePointId), cancellationToken).ConfigureAwait(false);

    public async Task<GcResult> CollectGarbageAsync(IProgress<string>? progress, CancellationToken cancellationToken) =>
        await (await EnsureOpenAsync(cancellationToken).ConfigureAwait(false)).CallAsync<GcResult>(RepoOp.CollectGarbage, new RepoArgs(repositoryId), cancellationToken, progress).ConfigureAwait(false);

    public async Task<VerifyResult> VerifyAsync(Guid restorePointId, VerifyDepth depth, IProgress<string>? progress, CancellationToken cancellationToken) =>
        await (await EnsureOpenAsync(cancellationToken).ConfigureAwait(false)).CallAsync<VerifyResult>(RepoOp.Verify, new VerifyArgs(repositoryId, restorePointId, depth), cancellationToken, progress).ConfigureAwait(false);

    public ISqlBackupWriter BeginSqlBackup(Guid sqlBackupId, string vmId) => BeginSqlBackupAsync(sqlBackupId, vmId, CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public async ValueTask<ISqlBackupWriter> BeginSqlBackupAsync(Guid sqlBackupId, string vmId, CancellationToken cancellationToken)
    {
        var caller = await EnsureOpenAsync(cancellationToken).ConfigureAwait(false);
        var handle = (await caller.CallAsync<HandleAnswer>(RepoOp.BeginSqlBackup, new BeginWriteArgs(repositoryId, sqlBackupId, vmId, null), cancellationToken).ConfigureAwait(false)).Handle;
        return new RemoteSqlWriter(this, caller, handle, sqlBackupId);
    }

    public async IAsyncEnumerable<SqlBackupInfo> ListSqlBackupsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var caller = await EnsureOpenAsync(cancellationToken).ConfigureAwait(false);
        await foreach (var item in caller.StreamAsync(RepoOp.ListSqlBackups, new RepoArgs(repositoryId), default, cancellationToken).ConfigureAwait(false))
        {
            using (item)
            {
                var info = RepositoryCaller.Read<CommitAnswer>(item);
                var manifest = SqlManifest(item.Data.Span);
                yield return new SqlBackupInfo(manifest.SqlBackupId, $"{name}:{info.Path}", manifest);
            }
        }
    }

    public async Task<ISqlBackupReader> OpenSqlBackupAsync(Guid sqlBackupId, CancellationToken cancellationToken)
    {
        var caller = await EnsureOpenAsync(cancellationToken).ConfigureAwait(false);
        using var reply = await caller.CallAsync(RepoOp.OpenSqlBackup, new IdArgs(repositoryId, sqlBackupId), default, cancellationToken).ConfigureAwait(false);
        return new RemoteSqlReader(this, caller, RepositoryCaller.Read<HandleAnswer>(reply).Handle, SqlManifest(reply.Data.Span));
    }

    public IRestorePointPin PinSqlBackup(Guid sqlBackupId) => PinSqlBackupAsync(sqlBackupId, CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public async ValueTask<IRestorePointPin> PinSqlBackupAsync(Guid sqlBackupId, CancellationToken cancellationToken)
    {
        var caller = await EnsureOpenAsync(cancellationToken).ConfigureAwait(false);
        var handle = (await caller.CallAsync<HandleAnswer>(RepoOp.PinSqlBackup, new IdArgs(repositoryId, sqlBackupId), cancellationToken).ConfigureAwait(false)).Handle;
        return new RemotePin(caller, handle, sqlBackupId);
    }

    public async Task DeleteSqlBackupAsync(Guid sqlBackupId, CancellationToken cancellationToken) =>
        await (await EnsureOpenAsync(cancellationToken).ConfigureAwait(false)).CallAsync(RepoOp.DeleteSqlBackup, new IdArgs(repositoryId, sqlBackupId), cancellationToken).ConfigureAwait(false);

    public async Task<VerifyResult> VerifySqlBackupAsync(Guid sqlBackupId, VerifyDepth depth, IProgress<string>? progress, CancellationToken cancellationToken) =>
        await (await EnsureOpenAsync(cancellationToken).ConfigureAwait(false)).CallAsync<VerifyResult>(RepoOp.VerifySqlBackup, new VerifyArgs(repositoryId, sqlBackupId, depth), cancellationToken, progress).ConfigureAwait(false);

    /// <summary>The last known space (it never waits on the network); <see cref="GetStorageStatsAsync"/> asks the host.</summary>
    public StorageStats GetStorageStats() => _stats;

    public async ValueTask<StorageStats> GetStorageStatsAsync(CancellationToken cancellationToken) =>
        _stats = await (await EnsureOpenAsync(cancellationToken).ConfigureAwait(false)).CallAsync<StorageStats>(RepoOp.Stats, new RepoArgs(repositoryId), cancellationToken).ConfigureAwait(false);

    /// <summary>Has the host close the repository (it is removed from the catalog): its directory is free then.</summary>
    public async Task CloseOnHostAsync(CancellationToken cancellationToken)
    {
        if (connection() is { } caller)
        {
            await caller.CallAsync(RepoOp.Close, new RepoArgs(repositoryId), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Nothing to release here: the host keeps the repository open; writers and pins end with their own dispose.</summary>
    public ValueTask DisposeAsync()
    {
        _opening.Dispose();
        return ValueTask.CompletedTask;
    }

    // ---- Maintenance ----

    public async ValueTask<RepositoryPackStats?> GetPackStatsAsync(CancellationToken cancellationToken) =>
        await (await EnsureOpenAsync(cancellationToken).ConfigureAwait(false)).CallAsync<RepositoryPackStats?>(RepoOp.PackStats, new RepoArgs(repositoryId), cancellationToken).ConfigureAwait(false);

    public async Task UpgradeToPacksAsync(long packTargetSize, CancellationToken cancellationToken) =>
        _opened = await (await EnsureOpenAsync(cancellationToken).ConfigureAwait(false)).CallAsync<OpenedRepository>(RepoOp.UpgradeToPacks, new UpgradeArgs(repositoryId, packTargetSize), cancellationToken).ConfigureAwait(false);

    public async Task<PackLooseResult> PackLooseChunksAsync(TimeSpan maxDuration, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var result = await (await EnsureOpenAsync(cancellationToken).ConfigureAwait(false)).CallAsync<PackLooseResult>(
            RepoOp.PackLoose, new PackLooseArgs(repositoryId, (long)maxDuration.TotalMilliseconds), cancellationToken, progress).ConfigureAwait(false);
        if (_opened is { } opened)
        {
            _opened = opened with { LooseChunksMayExist = result.LooseChunksRemain || !result.Finished };
        }

        return result;
    }

    // ---- Bulk reads and copies ----

    public ChunkReadPlan PlanRead(IEnumerable<ChunkId> ids) => PlanReadAsync([.. ids], CancellationToken.None).AsTask().GetAwaiter().GetResult();

    /// <summary>
    /// Has the proxy write one tape archive file from this repository to a drive it has open (tape on the proxy); the
    /// answer and the chunk location table of the chunks written.
    /// </summary>
    public async Task<(TapeArchiveAnswer Answer, byte[] Locations)> WriteTapeArchiveAsync(
        TapeArchiveArgs args, IReadOnlyList<ChunkId> chunks, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(chunks);
        var caller = await EnsureOpenAsync(cancellationToken).ConfigureAwait(false);
        using var reply = await caller.CallAsync(
            RepoOp.WriteTapeArchive, args with { RepositoryId = repositoryId }, ChunkIds.Pack([.. chunks]), cancellationToken, progress).ConfigureAwait(false);
        return (RepositoryCaller.Read<TapeArchiveAnswer>(reply), reply.Data.ToArray());
    }

    /// <summary>
    /// Has the host copy an object from <paramref name="source"/>, another repository it holds, into this one, on the host
    /// (<see cref="RepoOp.CopyObject"/>): only the chunks this repository lacks, verified here; nothing passes the caller.
    /// <paramref name="copied"/> hears the stored bytes sent so far (in steps), <paramref name="planned"/> those to send.
    /// </summary>
    public async Task<CopyOutcome> CopyHereAsync(
        RemoteRepository source, CopyObjectKind kind, Guid sourceId, Guid targetId, CopyMark? mark, int? maxMBps, Action<long>? copied, Action<long>? planned,
        string what, string sourceName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.HostProxyId != HostProxyId || HostProxyId is null)
        {
            throw new InvalidOperationException($"The repositories are held by different hosts ({source.HostName}, {name}): the copy cannot run on one of them.");
        }

        await source.EnsureOpenAsync(cancellationToken).ConfigureAwait(false);
        var caller = await EnsureOpenAsync(cancellationToken).ConfigureAwait(false);
        var progress = new CopyProgressReader(copied, planned);
        using var reply = await caller.CallToEndAsync(
            RepoOp.CopyObject,
            new CopyObjectArgs(kind, source.RepositoryId, sourceId, repositoryId, targetId, mark, maxMBps, what, sourceName),
            default,
            CopyStopGrace,
            cancellationToken,
            progress).ConfigureAwait(false);
        var answer = RepositoryCaller.Read<CopyObjectAnswer>(reply);
        progress.Finish(answer.Bytes);
        var path = answer.Path is { } p ? $"{name}:{p}" : null;
        return kind == CopyObjectKind.RestorePoint
            ? new CopyOutcome(path, answer.Bytes, answer.Chunks, answer.ReusedChunks, answer.AlreadyThere) { RestorePoint = Manifest(reply.Data.Span) }
            : new CopyOutcome(path, answer.Bytes, answer.Chunks, answer.ReusedChunks, answer.AlreadyThere) { SqlBackup = SqlManifest(reply.Data.Span) };
    }

    private static async Task<ProxyWriterGrant> GrantImportAsync(RepositoryCaller caller, long handle, CancellationToken cancellationToken)
    {
        var answer = await caller.CallAsync<GrantAnswer>(RepoOp.GrantWriter, new GrantArgs(handle, null), cancellationToken).ConfigureAwait(false);
        return new ProxyWriterGrant(answer.Token, answer.WriterHandle);
    }

    /// <summary>How long a stopped copy on the host may take to let go of its import (sealing what arrived).</summary>
    private static readonly TimeSpan CopyStopGrace = TimeSpan.FromMinutes(1);

    /// <summary>The host plans; the summary comes back, and the plan carries the ids, which the host plans again when it is read.</summary>
    public async ValueTask<ChunkReadPlan> PlanReadAsync(IReadOnlyCollection<ChunkId> ids, CancellationToken cancellationToken)
    {
        var caller = await EnsureOpenAsync(cancellationToken).ConfigureAwait(false);
        var wanted = ids.Where(i => !i.IsZero).Distinct().ToArray();
        using var reply = await caller.CallAsync(RepoOp.PlanRead, new RepoArgs(repositoryId), ChunkIds.Pack(wanted), cancellationToken).ConfigureAwait(false);
        var summary = RepositoryCaller.Read<PlanSummary>(reply);
        var missing = ChunkIds.Unpack(reply.Data.Span);
        var missingSet = missing.ToHashSet();
        return new ChunkReadPlan([], [], missing)
        {
            Count = summary.Count, StoredBytes = summary.StoredBytes, RawBytes = summary.RawBytes, Handle = wanted.Where(i => !missingSet.Contains(i)).ToArray(),
        };
    }

    public async IAsyncEnumerable<StoredChunk> ReadStoredAsync(ChunkReadPlan plan, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var ids = plan.Handle as ChunkId[] ?? [.. plan.Chunks.Select(c => c.Id)];
        if (ids.Length == 0)
        {
            yield break;
        }

        var caller = await EnsureOpenAsync(cancellationToken).ConfigureAwait(false);
        await foreach (var item in caller.StreamAsync(RepoOp.ReadStored, new RepoArgs(repositoryId), ChunkIds.Pack(ids), cancellationToken).ConfigureAwait(false))
        {
            using (item)
            {
                var id = ChunkId.FromBytes(item.Data.Span[..ChunkId.Size]);
                var raw = BinaryPrimitives.ReadInt32LittleEndian(item.Data.Span.Slice(ChunkId.Size, 4));
                yield return new StoredChunk(id, item.Data[StoredItem.HeaderSize..], raw);
            }
        }
    }

    public async Task<IReadOnlyList<RepositoryFile>> ReadRestorePointFilesAsync(Guid restorePointId, CancellationToken cancellationToken) =>
        await ReadFilesAsync(RepoOp.ReadRestorePointFiles, restorePointId, cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<ChunkId>> ListRestorePointChunksAsync(Guid restorePointId, CancellationToken cancellationToken)
    {
        var caller = await EnsureOpenAsync(cancellationToken).ConfigureAwait(false);
        using var reply = await caller.CallAsync(RepoOp.ListRestorePointChunks, new IdArgs(repositoryId, restorePointId), default, cancellationToken).ConfigureAwait(false);
        return ChunkIds.Unpack(reply.Data.Span);
    }

    public IRestorePointImport BeginImport(Guid restorePointId, RestorePointManifest original)
    {
        ArgumentNullException.ThrowIfNull(original);
        return Task.Run(async () =>
        {
            var caller = await EnsureOpenAsync(CancellationToken.None).ConfigureAwait(false);
            using var reply = await caller.CallAsync(
                RepoOp.BeginImport, new IdArgs(repositoryId, restorePointId), JsonSerializer.SerializeToUtf8Bytes(original, CoreJsonContext.Default.RestorePointManifest),
                CancellationToken.None).ConfigureAwait(false);
            return new RemoteImport(this, caller, RepositoryCaller.Read<HandleAnswer>(reply).Handle, restorePointId, original);
        }).GetAwaiter().GetResult();
    }

    public async Task<IReadOnlyList<RepositoryFile>> ReadSqlBackupFilesAsync(Guid sqlBackupId, CancellationToken cancellationToken) =>
        await ReadFilesAsync(RepoOp.ReadSqlBackupFiles, sqlBackupId, cancellationToken).ConfigureAwait(false);

    public async Task<IReadOnlyList<ChunkId>> ListSqlBackupChunksAsync(Guid sqlBackupId, CancellationToken cancellationToken)
    {
        var caller = await EnsureOpenAsync(cancellationToken).ConfigureAwait(false);
        using var reply = await caller.CallAsync(RepoOp.ListSqlBackupChunks, new IdArgs(repositoryId, sqlBackupId), default, cancellationToken).ConfigureAwait(false);
        return ChunkIds.Unpack(reply.Data.Span);
    }

    public ISqlBackupImport BeginSqlImport(Guid sqlBackupId, SqlBackupManifest original)
    {
        ArgumentNullException.ThrowIfNull(original);
        return Task.Run(async () =>
        {
            var caller = await EnsureOpenAsync(CancellationToken.None).ConfigureAwait(false);
            using var reply = await caller.CallAsync(
                RepoOp.BeginSqlImport, new IdArgs(repositoryId, sqlBackupId), JsonSerializer.SerializeToUtf8Bytes(original, SqlBackupJsonContext.Default.SqlBackupManifest),
                CancellationToken.None).ConfigureAwait(false);
            return new RemoteSqlImport(this, caller, RepositoryCaller.Read<HandleAnswer>(reply).Handle, sqlBackupId, original);
        }).GetAwaiter().GetResult();
    }

    public bool ContainsRestorePoint(Guid restorePointId) => ContainsRestorePointAsync(restorePointId, CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public async ValueTask<bool> ContainsRestorePointAsync(Guid restorePointId, CancellationToken cancellationToken) =>
        await (await EnsureOpenAsync(cancellationToken).ConfigureAwait(false)).CallAsync<bool>(RepoOp.ContainsRestorePoint, new IdArgs(repositoryId, restorePointId), cancellationToken).ConfigureAwait(false);

    public bool ContainsSqlBackup(Guid sqlBackupId) => ContainsSqlBackupAsync(sqlBackupId, CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public async ValueTask<bool> ContainsSqlBackupAsync(Guid sqlBackupId, CancellationToken cancellationToken) =>
        await (await EnsureOpenAsync(cancellationToken).ConfigureAwait(false)).CallAsync<bool>(RepoOp.ContainsSqlBackup, new IdArgs(repositoryId, sqlBackupId), cancellationToken).ConfigureAwait(false);

    public async Task<DeleteOutcome> TryDeleteRestorePointAsync(Guid restorePointId, TimeSpan wait, CancellationToken cancellationToken) =>
        await (await EnsureOpenAsync(cancellationToken).ConfigureAwait(false)).CallAsync<DeleteOutcome>(
            RepoOp.TryDeleteRestorePoint, new DeleteArgs(repositoryId, restorePointId, (long)wait.TotalMilliseconds), cancellationToken).ConfigureAwait(false);

    public async Task<DeleteOutcome> TryDeleteSqlBackupAsync(Guid sqlBackupId, TimeSpan wait, CancellationToken cancellationToken) =>
        await (await EnsureOpenAsync(cancellationToken).ConfigureAwait(false)).CallAsync<DeleteOutcome>(
            RepoOp.TryDeleteSqlBackup, new DeleteArgs(repositoryId, sqlBackupId, (long)wait.TotalMilliseconds), cancellationToken).ConfigureAwait(false);

    /// <summary>What the repository is doing (asked of the host; idle while it is not connected).</summary>
    public RepositoryActivity Activity
    {
        get
        {
            try
            {
                return EnsureOpenAsync(CancellationToken.None).GetAwaiter().GetResult()
                    .CallAsync<RepositoryActivity>(RepoOp.Activity, new RepoArgs(repositoryId), CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (IOException)
            {
                return default;
            }
        }
    }

    private async Task<IReadOnlyList<RepositoryFile>> ReadFilesAsync(RepoOp op, Guid id, CancellationToken cancellationToken)
    {
        var caller = await EnsureOpenAsync(cancellationToken).ConfigureAwait(false);
        using var reply = await caller.CallAsync(op, new IdArgs(repositoryId, id), default, cancellationToken).ConfigureAwait(false);
        var listing = RepositoryCaller.Read<FileListing>(reply);
        var files = new List<RepositoryFile>(listing.Files.Count);
        var offset = 0;
        foreach (var file in listing.Files)
        {
            files.Add(new RepositoryFile(file.Name, reply.Data.Slice(offset, file.Length).ToArray()));
            offset += file.Length;
        }

        return files;
    }

    internal static RestorePointManifest Manifest(ReadOnlySpan<byte> json) =>
        JsonSerializer.Deserialize(json, CoreJsonContext.Default.RestorePointManifest) ?? throw new InvalidDataException("A manifest from the repository host is empty.");

    internal static SqlBackupManifest SqlManifest(ReadOnlySpan<byte> json) =>
        JsonSerializer.Deserialize(json, SqlBackupJsonContext.Default.SqlBackupManifest) ?? throw new InvalidDataException("A SQL backup manifest from the repository host is empty.");

    /// <summary>Releases a handle on the host (best effort: a lost connection dropped it there already).</summary>
    internal static async Task ReleaseAsync(RepositoryCaller caller, long handle)
    {
        try
        {
            await caller.CallAsync(RepoOp.Release, new HandleArgs(handle), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or KeyNotFoundException or OperationCanceledException)
        {
            // Gone with its connection.
        }
    }

    /// <summary>Reads a chunk: its stored record from the host, decoded and checked here.</summary>
    internal async ValueTask<int> ReadChunkAsync(ChunkId id, Memory<byte> destination, CancellationToken cancellationToken)
    {
        var caller = await EnsureOpenAsync(cancellationToken).ConfigureAwait(false);
        using var reply = await caller.CallAsync(RepoOp.ReadChunk, new IdArgs(repositoryId, Guid.Empty), Encoding.UTF8.GetBytes(ChunkIds.Hex(id)), cancellationToken).ConfigureAwait(false);
        return ChunkCodec.Decode(id, reply.Data.Span, destination.Span);
    }

    internal int CompressionLevel => _opened?.CompressionLevel ?? 3;

    private sealed class RemoteChunkReader(RemoteRepository repository) : IChunkReader
    {
        public ValueTask<int> ReadAsync(ChunkId id, Memory<byte> destination, CancellationToken cancellationToken) => repository.ReadChunkAsync(id, destination, cancellationToken);

        /// <summary>
        /// Synchronous readers (file system parsers, previous file trees) wait for the host here; the answer is received
        /// by the connection's own receive loops, so this does not wait on work it would block.
        /// </summary>
        public int Read(ChunkId id, Span<byte> destination)
        {
            var size = destination.Length;
            var buffer = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                var length = Task.Run(() => repository.ReadChunkAsync(id, buffer.AsMemory(0, size), CancellationToken.None).AsTask()).GetAwaiter().GetResult();
                buffer.AsSpan(0, length).CopyTo(destination);
                return length;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    internal sealed class RemotePin(RepositoryCaller caller, long handle, Guid id) : IRestorePointPin
    {
        private int _released;

        public RepositoryCaller Caller => caller;

        public long Handle => handle;

        public Guid RestorePointId => id;

        /// <summary>Released on the host before this returns, so that a delete right after it is not refused.</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                Task.Run(() => ReleaseAsync(caller, handle)).GetAwaiter().GetResult();
            }
        }
    }

    private sealed class RemoteReader(RemoteRepository repository, RepositoryCaller caller, long handle, RestorePointManifest manifest) : IRestorePointReader
    {
        public RestorePointManifest Manifest => manifest;

        public IChunkReader Chunks => repository.Chunks;

        public async Task<ChunkIndex> ReadDiskIndexAsync(string diskKey, CancellationToken cancellationToken)
        {
            var raw = await caller.CallJoinedAsync(RepoOp.ReadDiskIndex, new KeyArgs(handle, diskKey) { Pieces = true }, cancellationToken).ConfigureAwait(false);
            return ChunkIndexFormat.Deserialize(raw);
        }

        public async Task<ChunkIndex> ReadFileTreeIndexAsync(string key, CancellationToken cancellationToken)
        {
            var raw = await caller.CallJoinedAsync(RepoOp.ReadFileTreeIndex, new KeyArgs(handle, key) { Pieces = true }, cancellationToken).ConfigureAwait(false);
            return ChunkIndexFormat.Deserialize(raw);
        }

        public async Task<Stream> OpenBlobAsync(ManifestBlob blob, CancellationToken cancellationToken)
        {
            using var reply = await caller.CallAsync(
                RepoOp.ReadBlob, new HandleArgs(handle), JsonSerializer.SerializeToUtf8Bytes(blob, CoreJsonContext.Default.ManifestBlob), cancellationToken).ConfigureAwait(false);
            return new MemoryStream(reply.Data.ToArray(), writable: false);
        }

        public async ValueTask DisposeAsync() => await ReleaseAsync(caller, handle).ConfigureAwait(false);
    }

    /// <summary>
    /// A restore point being written on the host. A put asks first whether the host has the chunk (then it is protected
    /// for this commit and not sent); otherwise the chunk is compressed here and sent as its stored record.
    /// </summary>
    private sealed class RemoteWriter : IRepositoryWriter, IProxyHostedWriter
    {
        private readonly RemoteRepository repository;
        private readonly RepositoryCaller caller;
        private readonly long handle;
        private readonly Guid id;

        /// <summary>The parallel puts' questions whether the host has a chunk, a few round trips for many chunks.</summary>
        private readonly ReuseBatcher _reuse;

        public RemoteWriter(RemoteRepository repository, RepositoryCaller caller, long handle, Guid id)
        {
            (this.repository, this.caller, this.handle, this.id) = (repository, caller, handle, id);
            _reuse = new ReuseBatcher(TryReuseChunksAsync);
        }

        public Guid RestorePointId => id;

        public Guid HostProxyId => repository.HostProxyId ?? Guid.Empty;

        public string HostName => repository.HostName;

        public async Task<ReadOnlyMemory<byte>> BackupDiskOnHostAsync(DirectDiskRequest request, ReadOnlyMemory<byte> changes, IProgress<string>? progress, CancellationToken cancellationToken)
        {
            using var reply = await caller.CallAsync(RepoOp.BackupDisk, new BackupDiskArgs(handle, repository.RepositoryId, request), changes, cancellationToken, progress).ConfigureAwait(false);
            return reply.Data.ToArray();
        }

        public async Task<ProxyWriterGrant> GrantAsync(Guid? baseRestorePointId, CancellationToken cancellationToken)
        {
            var answer = await caller.CallAsync<GrantAnswer>(RepoOp.GrantWriter, new GrantArgs(handle, baseRestorePointId), cancellationToken).ConfigureAwait(false);
            return new ProxyWriterGrant(answer.Token, answer.WriterHandle);
        }

        public async ValueTask<ChunkPutResult> PutChunkAsync(ChunkId chunk, ReadOnlyMemory<byte> plaintext, CancellationToken cancellationToken)
        {
            if (await _reuse.HasAsync(chunk, cancellationToken).ConfigureAwait(false))
            {
                return new ChunkPutResult(ChunkPutOutcome.Deduplicated, 0);
            }

            var start = Stopwatch.GetTimestamp();
            var (record, length) = ChunkCodec.Encode(plaintext.Span, repository.CompressionLevel);
            var ticks = Stopwatch.GetTimestamp() - start;
            try
            {
                var result = await PutEncodedChunkAsync(chunk, record.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
                return result with { CompressTicks = ticks };
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(record);
            }
        }

        public async ValueTask<ChunkPutResult> PutEncodedChunkAsync(ChunkId chunk, ReadOnlyMemory<byte> stored, CancellationToken cancellationToken)
        {
            using var reply = await caller.CallAsync(RepoOp.PutEncoded, new ChunkArgs(handle, ChunkIds.Hex(chunk)), stored, cancellationToken).ConfigureAwait(false);
            return RepositoryCaller.Read<ChunkPutResult>(reply);
        }

        public bool TryReuseChunk(ChunkId chunk) => Task.Run(() => _reuse.HasAsync(chunk, CancellationToken.None)).GetAwaiter().GetResult();

        public async ValueTask TryReuseChunksAsync(ReadOnlyMemory<ChunkId> ids, Memory<bool> reused, CancellationToken cancellationToken)
        {
            if (ids.IsEmpty)
            {
                return;
            }

            using var reply = await caller.CallAsync(RepoOp.TryReuse, new HandleArgs(handle), ChunkIds.Pack(ids.Span), cancellationToken).ConfigureAwait(false);
            if (reply.Data.Length != ids.Length)
            {
                throw new InvalidDataException($"The repository host answered {reply.Data.Length} reuse answers for {ids.Length} chunks.");
            }

            for (var i = 0; i < ids.Length; i++)
            {
                reused.Span[i] = reply.Data.Span[i] != 0;
            }
        }

        public async Task<ManifestIndexRef> WriteDiskIndexAsync(string diskKey, ChunkIndex index, CancellationToken cancellationToken)
        {
            using var reply = await caller.CallWithDataAsync(RepoOp.WriteDiskIndex, new KeyArgs(handle, diskKey), ChunkIndexFormat.Serialize(index), cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize(reply.Data.Span, CoreJsonContext.Default.ManifestIndexRef) ?? throw new InvalidDataException("No index reference.");
        }

        public async Task<ManifestIndexRef> WriteFileTreeIndexAsync(string key, ChunkIndex root, CancellationToken cancellationToken)
        {
            using var reply = await caller.CallWithDataAsync(RepoOp.WriteFileTreeIndex, new KeyArgs(handle, key), ChunkIndexFormat.Serialize(root), cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize(reply.Data.Span, CoreJsonContext.Default.ManifestIndexRef) ?? throw new InvalidDataException("No index reference.");
        }

        public async Task<ManifestBlob> WriteBlobAsync(string name, string format, Stream content, CancellationToken cancellationToken)
        {
            using var reply = await caller.UploadAsync(RepoOp.WriteBlob, new BlobArgs(handle, name, format), content, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize(reply.Data.Span, CoreJsonContext.Default.ManifestBlob) ?? throw new InvalidDataException("No blob reference.");
        }

        public async Task<ManifestInfo> CommitAsync(RestorePointManifest manifest, CancellationToken cancellationToken)
        {
            using var reply = await caller.CallAsync(
                RepoOp.Commit, new HandleArgs(handle), JsonSerializer.SerializeToUtf8Bytes(manifest, CoreJsonContext.Default.RestorePointManifest), cancellationToken).ConfigureAwait(false);
            return new ManifestInfo(id, $"{repository.HostName}:{RepositoryCaller.Read<CommitAnswer>(reply).Path}", Manifest(reply.Data.Span));
        }

        /// <summary>Uncommitted, the host discards the restore point.</summary>
        public async ValueTask DisposeAsync() => await ReleaseAsync(caller, handle).ConfigureAwait(false);
    }

    /// <summary>Chunk ids per reuse check of an import (32 bytes each): few round trips, small frames.</summary>
    private const int ReuseBatch = 4096;

    /// <summary>Asks the host which chunks it holds (and keeps them for the import), <see cref="ReuseBatch"/> ids per round trip.</summary>
    private static async ValueTask<bool[]> ReuseInBatchesAsync(RepositoryCaller caller, string host, long handle, IReadOnlyList<ChunkId> ids, CancellationToken cancellationToken)
    {
        var answer = new bool[ids.Count];
        for (var start = 0; start < ids.Count; start += ReuseBatch)
        {
            var batch = ids.Skip(start).Take(ReuseBatch).ToArray();
            using var reply = await caller.CallAsync(RepoOp.TryReuse, new HandleArgs(handle), ChunkIds.Pack(batch), cancellationToken).ConfigureAwait(false);
            if (reply.Data.Length != batch.Length)
            {
                throw new InvalidDataException($"The repository on {host} answered {reply.Data.Length} of {batch.Length} chunk reuse checks.");
            }

            for (var i = 0; i < batch.Length; i++)
            {
                answer[start + i] = reply.Data.Span[i] != 0;
            }
        }

        return answer;
    }

    /// <summary>
    /// A restore point coming in on the host (a move, a restore from tape, a copy): chunks as stored records, its files, then
    /// the manifest, adjusted here (the adjustment cannot travel) and written there under the new id.
    /// </summary>
    private sealed class RemoteImport(RemoteRepository repository, RepositoryCaller caller, long handle, Guid id, RestorePointManifest original) : IRestorePointImport, IProxyHostedWriter
    {
        public Guid RestorePointId => id;

        public Guid HostProxyId => repository.HostProxyId ?? Guid.Empty;

        public string HostName => repository.HostName;

        public Task<ReadOnlyMemory<byte>> BackupDiskOnHostAsync(DirectDiskRequest request, ReadOnlyMemory<byte> changes, IProgress<string>? progress, CancellationToken cancellationToken) =>
            throw new NotSupportedException("A copy coming in backs up no disks.");

        /// <summary>A token with which another proxy pushes the copy's chunks into this import through the host's data port.</summary>
        public Task<ProxyWriterGrant> GrantAsync(Guid? baseRestorePointId, CancellationToken cancellationToken) => GrantImportAsync(caller, handle, cancellationToken);

        public bool TryReuseChunk(ChunkId chunk) => Task.Run(async () =>
        {
            using var reply = await caller.CallAsync(RepoOp.TryReuse, new HandleArgs(handle), ChunkIds.Pack([chunk]), CancellationToken.None).ConfigureAwait(false);
            return reply.Data.Length == 1 && reply.Data.Span[0] != 0;
        }).GetAwaiter().GetResult();

        public ValueTask<bool[]> TryReuseChunksAsync(IReadOnlyList<ChunkId> ids, CancellationToken cancellationToken) =>
            ReuseInBatchesAsync(caller, repository.HostName, handle, ids, cancellationToken);

        public async ValueTask<ChunkPutResult> PutEncodedChunkAsync(ChunkId chunk, ReadOnlyMemory<byte> stored, CancellationToken cancellationToken)
        {
            using var reply = await caller.CallAsync(RepoOp.PutEncoded, new ChunkArgs(handle, ChunkIds.Hex(chunk)), stored, cancellationToken).ConfigureAwait(false);
            return RepositoryCaller.Read<ChunkPutResult>(reply);
        }

        public async Task WriteFileAsync(string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
        {
            using var reply = await caller.CallAsync(RepoOp.ImportWriteFile, new KeyArgs(handle, name), content, cancellationToken).ConfigureAwait(false);
        }

        public async Task<ManifestInfo> CommitAsync(Func<RestorePointManifest, RestorePointManifest>? adjust, CancellationToken cancellationToken)
        {
            var manifest = original with { RestorePointId = id, RepositoryId = repository.Info.RepositoryId };
            manifest = adjust?.Invoke(manifest) ?? manifest;
            using var reply = await caller.CallAsync(
                RepoOp.ImportCommit, new HandleArgs(handle), JsonSerializer.SerializeToUtf8Bytes(manifest, CoreJsonContext.Default.RestorePointManifest), cancellationToken).ConfigureAwait(false);
            return new ManifestInfo(id, $"{repository.HostName}:{RepositoryCaller.Read<CommitAnswer>(reply).Path}", Manifest(reply.Data.Span));
        }

        /// <summary>Uncommitted, the host discards what came in.</summary>
        public async ValueTask DisposeAsync() => await ReleaseAsync(caller, handle).ConfigureAwait(false);
    }

    private sealed class RemoteSqlImport(RemoteRepository repository, RepositoryCaller caller, long handle, Guid id, SqlBackupManifest original) : ISqlBackupImport, IProxyHostedWriter
    {
        public Guid SqlBackupId => id;

        public Guid HostProxyId => repository.HostProxyId ?? Guid.Empty;

        public string HostName => repository.HostName;

        public Task<ReadOnlyMemory<byte>> BackupDiskOnHostAsync(DirectDiskRequest request, ReadOnlyMemory<byte> changes, IProgress<string>? progress, CancellationToken cancellationToken) =>
            throw new NotSupportedException("A copy coming in backs up no disks.");

        public Task<ProxyWriterGrant> GrantAsync(Guid? baseRestorePointId, CancellationToken cancellationToken) => GrantImportAsync(caller, handle, cancellationToken);

        public bool TryReuseChunk(ChunkId chunk) => Task.Run(async () =>
        {
            using var reply = await caller.CallAsync(RepoOp.TryReuse, new HandleArgs(handle), ChunkIds.Pack([chunk]), CancellationToken.None).ConfigureAwait(false);
            return reply.Data.Length == 1 && reply.Data.Span[0] != 0;
        }).GetAwaiter().GetResult();

        public ValueTask<bool[]> TryReuseChunksAsync(IReadOnlyList<ChunkId> ids, CancellationToken cancellationToken) =>
            ReuseInBatchesAsync(caller, repository.HostName, handle, ids, cancellationToken);

        public async ValueTask<ChunkPutResult> PutEncodedChunkAsync(ChunkId chunk, ReadOnlyMemory<byte> stored, CancellationToken cancellationToken)
        {
            using var reply = await caller.CallAsync(RepoOp.PutEncoded, new ChunkArgs(handle, ChunkIds.Hex(chunk)), stored, cancellationToken).ConfigureAwait(false);
            return RepositoryCaller.Read<ChunkPutResult>(reply);
        }

        public async Task WriteFileAsync(string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
        {
            using var reply = await caller.CallAsync(RepoOp.ImportWriteFile, new KeyArgs(handle, name), content, cancellationToken).ConfigureAwait(false);
        }

        public async Task<SqlBackupInfo> CommitAsync(Func<SqlBackupManifest, SqlBackupManifest>? adjust, CancellationToken cancellationToken)
        {
            var manifest = original with { SqlBackupId = id, RepositoryId = repository.Info.RepositoryId };
            manifest = adjust?.Invoke(manifest) ?? manifest;
            using var reply = await caller.CallAsync(
                RepoOp.ImportCommit, new HandleArgs(handle), JsonSerializer.SerializeToUtf8Bytes(manifest, SqlBackupJsonContext.Default.SqlBackupManifest), cancellationToken).ConfigureAwait(false);
            return new SqlBackupInfo(id, $"{repository.HostName}:{RepositoryCaller.Read<CommitAnswer>(reply).Path}", SqlManifest(reply.Data.Span));
        }

        public async ValueTask DisposeAsync() => await ReleaseAsync(caller, handle).ConfigureAwait(false);
    }

    /// <summary>A SQL Server backup read from the host: each file's index from there, its chunks read (and the file checked) here.</summary>
    private sealed class RemoteSqlReader(RemoteRepository repository, RepositoryCaller caller, long handle, SqlBackupManifest manifest) : ISqlBackupReader
    {
        public SqlBackupManifest Manifest => manifest;

        public async Task<Stream> OpenFileAsync(string key, CancellationToken cancellationToken)
        {
            var file = manifest.Files.FirstOrDefault(f => f.Key == key) ?? throw new KeyNotFoundException($"SQL backup {manifest.SqlBackupId} has no file '{key}'.");
            var raw = await caller.CallJoinedAsync(RepoOp.SqlReadFile, new KeyArgs(handle, key) { Pieces = true }, cancellationToken).ConfigureAwait(false);
            return new LocalDirectoryRepository.SqlBackupFileStream(repository.Chunks, ChunkIndexFormat.Deserialize(raw), file, manifest.SqlBackupId);
        }

        public async ValueTask DisposeAsync() => await ReleaseAsync(caller, handle).ConfigureAwait(false);
    }

    private sealed class RemoteSqlWriter(RemoteRepository repository, RepositoryCaller caller, long handle, Guid id) : ISqlBackupWriter
    {
        public Guid SqlBackupId => id;

        public async Task<SqlBackupStoredFile> WriteFileAsync(string key, Stream content, CancellationToken cancellationToken)
        {
            using var reply = await caller.UploadAsync(RepoOp.SqlWriteFile, new KeyArgs(handle, key), content, cancellationToken).ConfigureAwait(false);
            return RepositoryCaller.Read<SqlBackupStoredFile>(reply);
        }

        public async Task<SqlBackupInfo> CommitAsync(SqlBackupManifest manifest, CancellationToken cancellationToken)
        {
            using var reply = await caller.CallAsync(
                RepoOp.SqlCommit, new HandleArgs(handle), JsonSerializer.SerializeToUtf8Bytes(manifest, SqlBackupJsonContext.Default.SqlBackupManifest), cancellationToken).ConfigureAwait(false);
            return new SqlBackupInfo(id, $"{repository.HostName}:{RepositoryCaller.Read<CommitAnswer>(reply).Path}", SqlManifest(reply.Data.Span));
        }

        public async ValueTask DisposeAsync() => await ReleaseAsync(caller, handle).ConfigureAwait(false);
    }
}
