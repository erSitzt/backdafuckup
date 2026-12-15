using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using Backdafuckup.Core.Repository;

namespace Backdafuckup.Storage.Remote;

/// <summary>
/// The repository side of the repository protocol (spec 2026-11-24-1246): runs where the repositories are (a backup
/// proxy's agent). It is their only owner: it opens them once and keeps them open, and serves connections from the
/// backup server. Writers, pins and readers belong to the connection that made them; when it ends, they are dropped
/// (an uncommitted restore point is discarded, as when a local writer is disposed).
/// </summary>
/// <param name="connectData">
/// Proxy to proxy (stage 5): connects to another repository host's data port with a token (its lanes); null: this host
/// cannot write into repositories elsewhere.
/// </param>
/// <param name="objectStores">
/// Repositories on object storage (spec 2026-11-27-0924): the client of an S3-compatible store for its arguments; null:
/// this host holds directories only.
/// </param>
/// <param name="objectStoreCache">Where the local caches of repositories on object storage go (one directory per repository).</param>
public sealed class RepositoryHost(
    TimeProvider? time = null, Action<string>? log = null, Func<string, string?>? checkPath = null, IDirectDiskBackup? direct = null,
    Func<AttachArgs, CancellationToken, Task<IReadOnlyList<RepositoryLane>>>? connectData = null, IHostedTapeArchives? tapeArchives = null,
    Func<ObjectStoreArgs, IObjectStore>? objectStores = null, string? objectStoreCache = null)
    : IAsyncDisposable
{
    /// <summary>Whether this host can hold repositories on object storage.</summary>
    public bool HoldsObjectStores => objectStores is not null && objectStoreCache is not null;

    /// <summary>Tape archive files written here from a repository to a drive of this machine; null: not on this machine.</summary>
    internal IHostedTapeArchives? TapeArchives => tapeArchives;

    /// <summary>How long a token may wait for its connection.</summary>
    public static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(5);

    /// <summary>Disk backups run here (stage 3); null: this host stores only what the server sends.</summary>
    internal IDirectDiskBackup? Direct => direct;

    /// <summary>Whether its direct backups also read sources themselves (array snapshot LUNs, NBD exports; stage 4).</summary>
    public bool ReadsSources => direct?.ReadsSources == true;

    private readonly ConcurrentDictionary<Guid, Lazy<Task<LocalDirectoryRepository>>> _repositories = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Action<string> _log = log ?? (_ => { });
    private readonly ConcurrentDictionary<string, Grant> _grants = new(StringComparer.Ordinal);
    private int _sessions;
    private int _diskBackups;
    private int _localWork;

    /// <summary>
    /// Whether a connection is being served and a repository is in use, or a disk is being backed up here (an agent update
    /// waits for idle).
    /// </summary>
    public bool Busy => (Volatile.Read(ref _sessions) > 0 && _repositories.Values.Any(r => r.IsValueCreated && r.Value.IsCompletedSuccessfully && !r.Value.Result.Activity.Idle))
                        || Volatile.Read(ref _diskBackups) > 0 || Volatile.Read(ref _localWork) > 0;

    /// <summary>Whether this host can write into a repository held elsewhere (proxy to proxy, stage 5).</summary>
    public bool WritesElsewhere => connectData is not null;

    private Func<AttachArgs, CancellationToken, Task<IReadOnlyList<RepositoryLane>>>? ConnectData => connectData;

    /// <summary>
    /// Checks a token presented on the data port by lane of connection <paramref name="connection"/>: the first lane claims
    /// it for that connection, the others must name the same. Null: accepted; otherwise why not.
    /// </summary>
    public string? Claim(string token, Guid connection)
    {
        if (!_grants.TryGetValue(token, out var grant))
        {
            return "the token is unknown here (wrong host, or the backup it was made for has ended)";
        }

        lock (grant)
        {
            if (grant.Connection is { } claimed)
            {
                return claimed == connection ? null : "the token was used already";
            }

            if (_time.GetUtcNow() > grant.Expires)
            {
                _grants.TryRemove(KeyValuePair.Create(token, grant));
                return "the token expired";
            }

            grant.Connection = connection;
            return null;
        }
    }

    /// <summary>Serves a connection to the data port whose lanes claimed <paramref name="token"/>: it may only write into the granted restore point.</summary>
    public async Task ServeGrantedAsync(string token, IReadOnlyList<RepositoryLane> lanes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lanes);
        if (!_grants.TryGetValue(token, out var grant))
        {
            throw new UnauthorizedAccessException("The token is unknown here.");
        }

        Interlocked.Increment(ref _sessions);
        try
        {
            var session = new Session(this, lanes, grant);
            await using (session.ConfigureAwait(false))
            {
                grant.Served.Add(session);
                _log($"Proxy to proxy: a connection writes into {(grant.Lent is IRepositoryWriter ? "restore point" : "the copy")} {grant.ObjectId}.");
                await session.RunAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _sessions);
        }
    }

    /// <summary>Records an agent upload stores at the same time (decoding and checking each).</summary>
    public const int AgentUploadPutsInFlight = 4;

    /// <summary>
    /// Serves a computer agent's upload (<see cref="AgentUpload"/>, spec 2026-12-03-1937) on a data port connection that
    /// claimed <paramref name="token"/>: each record goes into the granted writer after it was checked against its id, and
    /// is answered; nothing else is possible. Ends when the agent says it has sent everything, the token is revoked (the
    /// server's writer ended) or a record is refused; then says what it stored and why it ended.
    /// </summary>
    public async Task<string> ServeAgentUploadAsync(string token, Stream stream, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!_grants.TryGetValue(token, out var grant))
        {
            // The data port calls this only after Claim accepted the token: gone since then, it was revoked.
            return "nothing stored (the server's writer ended)";
        }

        if (grant.Lent is not IRepositoryWriter writer)
        {
            throw new UnauthorizedAccessException($"The token lends {grant.ObjectId} for a copy; an agent writes only into a restore point being backed up.");
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (grant)
        {
            // Revoked between the claim and now: the upload ends at once, as a running one would.
            if (grant.Revoked)
            {
                stop.Cancel();
            }
            else
            {
                grant.Uploads.Add(stop);
            }
        }

        Interlocked.Increment(ref _sessions);
        using var send = new SemaphoreSlim(1, 1);
        using var slots = new SemaphoreSlim(AgentUploadPutsInFlight, AgentUploadPutsInFlight);
        var header = new byte[AgentUpload.HeaderLength];
        long chunks = 0;
        long stored = 0;
        string? refusal = null;

        async Task PutAsync(AgentUpload.Frame frame, byte[] record)
        {
            try
            {
                AgentUpload.Answer answer;
                try
                {
                    var put = await writer.PutEncodedChunkAsync(frame.Id, record, stop.Token).ConfigureAwait(false);
                    Interlocked.Increment(ref chunks);
                    Interlocked.Add(ref stored, put.StoredBytes);
                    answer = new AgentUpload.Answer(frame.Sequence, put.Outcome == ChunkPutOutcome.Stored ? AgentUpload.Status.Stored : AgentUpload.Status.Present, put.StoredBytes, null);
                }
                catch (Exception ex) when (ex is ChunkCorruptException or InvalidDataException or IOException or InvalidOperationException or UnauthorizedAccessException)
                {
                    answer = new AgentUpload.Answer(frame.Sequence, AgentUpload.Status.Refused, 0, $"chunk {frame.Id.Prefix}…: {ex.Message}");
                    Interlocked.CompareExchange(ref refusal, answer.Reason, null);
                }

                await send.WaitAsync(stop.Token).ConfigureAwait(false);
                try
                {
                    await AgentUpload.WriteAnswerAsync(stream, answer, stop.Token).ConfigureAwait(false);
                }
                finally
                {
                    send.Release();
                }

                if (answer.Status == AgentUpload.Status.Refused)
                {
                    await stop.CancelAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
                // The connection ends; the agent sends what it has no answer for through the server.
            }
            finally
            {
                slots.Release();
            }
        }

        try
        {
            while (await AgentUpload.ReadFrameAsync(stream, header, stop.Token).ConfigureAwait(false) is { } frame)
            {
                var record = new byte[frame.Length];
                await stream.ReadExactlyAsync(record, stop.Token).ConfigureAwait(false);
                await slots.WaitAsync(stop.Token).ConfigureAwait(false);
                _ = Task.Run(() => PutAsync(frame, record), CancellationToken.None);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidDataException or ObjectDisposedException)
        {
            if (!stop.IsCancellationRequested)
            {
                refusal ??= ex.Message;
            }
        }
        finally
        {
            // What is being stored still gets its answer.
            for (var i = 0; i < AgentUploadPutsInFlight; i++)
            {
                await slots.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            }

            Interlocked.Decrement(ref _sessions);
        }

        return $"{Interlocked.Read(ref chunks)} chunk(s), {Interlocked.Read(ref stored) / (1024.0 * 1024):0.#} MiB stored into restore point {grant.ObjectId}"
               + (refusal is not null ? $"; {refusal}" : stop.IsCancellationRequested && !cancellationToken.IsCancellationRequested ? " (the server's writer ended)" : string.Empty);
    }

    /// <summary>The owner's writer handle is gone: its tokens are void and the connections made with them end.</summary>
    private async Task RevokeAsync(Session owner, long? handle)
    {
        foreach (var (token, grant) in _grants)
        {
            if (ReferenceEquals(grant.Owner, owner) && (handle is null || grant.Handle == handle) && _grants.TryRemove(KeyValuePair.Create(token, grant)))
            {
                foreach (var served in grant.Served)
                {
                    await served.StopAsync().ConfigureAwait(false);
                }

                CancellationTokenSource[] uploads;
                lock (grant)
                {
                    grant.Revoked = true;
                    uploads = [.. grant.Uploads];
                }

                foreach (var upload in uploads)
                {
                    try
                    {
                        await upload.CancelAsync().ConfigureAwait(false);
                    }
                    catch (ObjectDisposedException)
                    {
                        // That upload has ended.
                    }
                }
            }
        }
    }

    /// <summary>The repositories this host holds (by the server's repository id).</summary>
    public IReadOnlyCollection<Guid> Repositories => [.. _repositories.Keys];

    /// <summary>Serves one connection (its lanes) until it ends; then drops what it held.</summary>
    public async Task ServeAsync(IReadOnlyList<RepositoryLane> lanes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lanes);
        RepositoryLane.ShareAnnouncements(lanes);
        Interlocked.Increment(ref _sessions);
        try
        {
            var session = new Session(this, lanes);
            await using (session.ConfigureAwait(false))
            {
                await session.RunAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _sessions);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var (_, lazy) in _repositories)
        {
            if (lazy.IsValueCreated && lazy.Value.IsCompletedSuccessfully)
            {
                await lazy.Value.Result.DisposeAsync().ConfigureAwait(false);
            }
        }

        _repositories.Clear();
    }

    private async Task<OpenedRepository> OpenAsync(OpenArgs args, CancellationToken cancellationToken)
    {
        var lazy = _repositories.GetOrAdd(args.RepositoryId, _ => new Lazy<Task<LocalDirectoryRepository>>(() => args.ObjectStore is null ? OpenNewAsync(args) : OpenObjectStoreAsync(args)));
        LocalDirectoryRepository repository;
        try
        {
            repository = await lazy.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _repositories.TryRemove(new KeyValuePair<Guid, Lazy<Task<LocalDirectoryRepository>>>(args.RepositoryId, lazy));
            throw;
        }

        if (args.ObjectStore is null && !string.Equals(Path.GetFullPath(repository.Root), Path.GetFullPath(args.Path), StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Repository {args.RepositoryId} is open at {repository.Root} on this host, not at {args.Path}.");
        }

        repository.RepackUnusedPercent = args.ObjectStore?.RepackUnusedPercent ?? args.RepackUnusedPercent;
        repository.RepackMaxBytesPerRun = args.RepackMaxBytesPerRun;
        return Describe(repository);
    }

    /// <summary>A repository on object storage this host reaches itself; its local cache is in <c>objectStoreCache</c>.</summary>
    private async Task<LocalDirectoryRepository> OpenObjectStoreAsync(OpenArgs args)
    {
        var (store, cache) = ObjectStore(args.RepositoryId, args.ObjectStore!);
        using var key = KeyFor(args.Encryption, args.Expected);
        var repository = await ObjectStoreRepository.OpenAsync(store, cache, args.ObjectStore!.Options(), CancellationToken.None, _time, key).ConfigureAwait(false);
        if (args.Expected is { } expected && repository.Info.RepositoryId != expected)
        {
            await repository.DisposeAsync().ConfigureAwait(false);
            throw new InvalidOperationException($"{args.ObjectStore} holds another repository ({repository.Info.RepositoryId}, not {expected}).");
        }

        foreach (var line in repository.OpenReport)
        {
            _log($"Repository {args.ObjectStore}: {line}");
        }

        _log($"Repository {args.ObjectStore} opened (cache {cache}).");
        return repository;
    }

    private (IObjectStore Store, string Cache) ObjectStore(Guid repositoryId, ObjectStoreArgs args)
    {
        if (objectStores is null || objectStoreCache is null)
        {
            throw new NotSupportedException("The agent on this machine cannot hold repositories on object storage; update it.");
        }

        return (objectStores(args), Path.Combine(objectStoreCache, repositoryId.ToString("N")));
    }

    /// <summary>Creates a repository on object storage in an empty folder, or opens the one there (<see cref="OpenedRepository.Imported"/>).</summary>
    private async Task<OpenedRepository> CreateObjectStoreAsync(CreateArgs args, CancellationToken cancellationToken)
    {
        if (_repositories.ContainsKey(args.RepositoryId))
        {
            throw new InvalidOperationException($"Repository {args.RepositoryId} is open on this host already.");
        }

        var settings = args.ObjectStore!;
        bool import;
        await using (var probe = ObjectStore(args.RepositoryId, settings).Store)
        {
            import = await probe.HeadAsync(LocalDirectoryRepository.DescriptorFileName, cancellationToken).ConfigureAwait(false) is not null;
        }

        var (store, cache) = ObjectStore(args.RepositoryId, settings);
        LocalDirectoryRepository repository;
        if (import)
        {
            repository = await OpenFoundAsync(args.Encryption, key => ObjectStoreRepository.OpenAsync(store, cache, settings.Options(), cancellationToken, _time, key)).ConfigureAwait(false);
        }
        else
        {
            var setup = args.Encryption?.ToSetup();
            try
            {
                repository = await ObjectStoreRepository.CreateAsync(
                    store, cache, settings.Options(), cancellationToken, args.ChunkSize, args.CompressionLevel, _time, args.PackTargetSize, setup, settings.LockSettings()).ConfigureAwait(false);
            }
            finally
            {
                setup?.Key.Dispose();
            }
        }

        repository.RepackUnusedPercent = settings.RepackUnusedPercent;
        _repositories[args.RepositoryId] = new Lazy<Task<LocalDirectoryRepository>>(Task.FromResult(repository));
        _log($"Repository {settings} {(import ? "found and opened" : "created")} (cache {cache}).");
        return Describe(repository) with { Imported = import };
    }

    private async Task<LocalDirectoryRepository> OpenNewAsync(OpenArgs args)
    {
        if (checkPath?.Invoke(args.Path) is { } refusal)
        {
            throw new InvalidOperationException(refusal);
        }

        using var key = KeyFor(args.Encryption, args.Expected);
        var repository = await LocalDirectoryRepository.OpenAsync(args.Path, CancellationToken.None, _time, key).ConfigureAwait(false);
        if (args.Expected is { } expected && repository.Info.RepositoryId != expected)
        {
            await repository.DisposeAsync().ConfigureAwait(false);
            throw new InvalidOperationException($"The directory {args.Path} holds another repository ({repository.Info.RepositoryId}, not {expected}).");
        }

        foreach (var line in repository.OpenReport)
        {
            _log($"Repository {args.Path}: {line}");
        }

        _log($"Repository {args.Path} opened.");
        return repository;
    }

    private async Task<OpenedRepository> CreateAsync(CreateArgs args, CancellationToken cancellationToken)
    {
        if (args.ObjectStore is not null)
        {
            return await CreateObjectStoreAsync(args, cancellationToken).ConfigureAwait(false);
        }

        if (checkPath?.Invoke(args.Path) is { } refusal)
        {
            throw new InvalidOperationException(refusal);
        }

        if (_repositories.ContainsKey(args.RepositoryId))
        {
            throw new InvalidOperationException($"Repository {args.RepositoryId} is open on this host already.");
        }

        // A repository there already is taken over (imported) as it is.
        var path = Path.GetFullPath(args.Path);
        var import = File.Exists(Path.Combine(path, LocalDirectoryRepository.DescriptorFileName));
        LocalDirectoryRepository repository;
        if (import)
        {
            repository = await OpenFoundAsync(args.Encryption, key => LocalDirectoryRepository.OpenAsync(path, cancellationToken, _time, key)).ConfigureAwait(false);
        }
        else
        {
            var setup = args.Encryption?.ToSetup();
            try
            {
                repository = await LocalDirectoryRepository.CreateAsync(path, cancellationToken, args.ChunkSize, args.CompressionLevel, _time, args.PackTargetSize, setup).ConfigureAwait(false);
            }
            finally
            {
                setup?.Key.Dispose();
            }
        }

        if (_repositories.Values.Any(r => r.IsValueCreated && r.Value.IsCompletedSuccessfully && r.Value.Result.Info.RepositoryId == repository.Info.RepositoryId))
        {
            await repository.DisposeAsync().ConfigureAwait(false);
            throw new InvalidOperationException($"The repository at {path} is open on this host already (under another id).");
        }

        _repositories[args.RepositoryId] = new Lazy<Task<LocalDirectoryRepository>>(Task.FromResult(repository));
        _log($"Repository {path} {(import ? "found and opened" : "created")}.");
        return Describe(repository) with { Imported = import };
    }

    /// <summary>
    /// Rolls a repository on object storage with S3 Object Lock back to a point in time (see <see cref="ObjectStoreRollback"/>):
    /// closed here first, its local cache dropped afterwards, so the next open rebuilds it from the bucket. A preview
    /// changes nothing.
    /// </summary>
    public async Task<ObjectStoreRollbackResult> RollbackObjectStoreAsync(RollbackArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (!args.Preview)
        {
            await CloseAsync(args.RepositoryId).ConfigureAwait(false);
        }

        var (store, cache) = ObjectStore(args.RepositoryId, args.ObjectStore);
        await using (store.ConfigureAwait(false))
        {
            var result = await ObjectStoreRollback.RunAsync(store, args.To, args.Preview, cancellationToken, _time).ConfigureAwait(false);
            if (!args.Preview)
            {
                if (Directory.Exists(cache))
                {
                    Directory.Delete(cache, recursive: true);
                }

                _log($"Repository {args.ObjectStore}: {result.Summary}");
            }

            return result;
        }
    }

    private async Task CloseAsync(Guid repositoryId)
    {
        if (_repositories.TryRemove(repositoryId, out var lazy) && lazy.IsValueCreated && lazy.Value.IsCompletedSuccessfully)
        {
            await lazy.Value.Result.DisposeAsync().ConfigureAwait(false);
            _log($"Repository {lazy.Value.Result.Root} closed.");
        }
    }

    /// <summary>
    /// A writer or an import of a session lent to connections on the data port (proxy to proxy): a disk backed up on
    /// another proxy, a copy pushed from another proxy.
    /// </summary>
    /// <param name="lent">The <see cref="IRepositoryWriter"/>, <see cref="IRestorePointImport"/> or <see cref="ISqlBackupImport"/>.</param>
    /// <param name="objectId">The restore point or SQL Server backup it writes.</param>
    private sealed class Grant(Session owner, long handle, object lent, Guid objectId, LocalDirectoryRepository repository, Guid repositoryId, Guid? baseRestorePointId, DateTimeOffset expires)
    {
        public Session Owner => owner;

        public long Handle => handle;

        public object Lent => lent;

        public Guid ObjectId => objectId;

        public LocalDirectoryRepository Repository => repository;

        public Guid RepositoryId => repositoryId;

        public Guid? BaseRestorePointId => baseRestorePointId;

        public DateTimeOffset Expires => expires;

        /// <summary>The connection that claimed the token.</summary>
        public Guid? Connection { get; set; }

        public ConcurrentBag<Session> Served { get; } = [];

        /// <summary>Agent uploads made with the token (<see cref="ServeAgentUploadAsync"/>): cancelled when it is revoked.</summary>
        public ConcurrentBag<CancellationTokenSource> Uploads { get; } = [];

        /// <summary>The owner's writer ended (under the grant's lock, as <see cref="Uploads"/> grows): an upload starting later ends at once.</summary>
        public bool Revoked { get; set; }
    }

    /// <summary>The granted writer as a connection on the data port holds it: releasing it there does not end it.</summary>
    private sealed class LentWriter(IRepositoryWriter writer) : IAsyncDisposable
    {
        public IRepositoryWriter Writer => writer;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>The granted import as a connection on the data port holds it: it may put chunks, and releasing it there does not end it.</summary>
    private sealed class LentImport(object import) : IAsyncDisposable
    {
        public object Import => import;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>On a reading proxy: a repository host's writer reached through its data port, held for disk backups into it.</summary>
    private sealed class Attachment(RepositoryCaller caller, RemoteRepository repository, IRepositoryWriter writer) : IAsyncDisposable
    {
        public RemoteRepository Repository => repository;

        public IRepositoryWriter Writer => writer;

        public async ValueTask DisposeAsync()
        {
            try
            {
                await writer.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException or System.Net.WebSockets.WebSocketException)
            {
                // The connection is gone already.
            }

            await caller.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Bytes between two progress lines of a copy here.</summary>
    private const long CopyProgressStep = 8L << 20;

    /// <summary>Puts at the same time into another proxy's import: each is a round trip over the network.</summary>
    private const int PushPutsInFlight = 16;

    /// <summary>
    /// Pushes chunks of a repository here into the import of another proxy held attached (<see cref="RepoOp.PushToAttached"/>):
    /// read here, sent straight to that proxy's data port. Returns the stored bytes sent.
    /// </summary>
    private async Task<long> PushAsync(LocalDirectoryRepository source, Attachment attached, IReadOnlyList<ChunkId> ids, PushArgs args, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var throttle = args.MaxMBps is { } mbps ? new TransferThrottle(mbps, _time) : null;
        long sent = 0;
        long reported = 0;
        void Copied(long bytes)
        {
            sent += bytes;
            if (sent - reported >= CopyProgressStep)
            {
                reported = sent;
                progress.Report(CopyProgress.Sent + sent.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        void Planned(long bytes) => progress.Report(CopyProgress.Planned + bytes.ToString(System.Globalization.CultureInfo.InvariantCulture));

        var started = _time.GetTimestamp();
        try
        {
            var bytes = await RepositoryCopier.PutStoredAsync(
                source, ids, attached.Writer.PutEncodedChunkAsync, throttle, Copied, Planned, args.What, args.SourceName, PushPutsInFlight, cancellationToken).ConfigureAwait(false);
            _log($"Pushed {ids.Count} chunk(s) of {args.What} from {source.Root} to {attached.Repository.HostName}: {bytes} stored bytes in {_time.GetElapsedTime(started).TotalSeconds:0.#} s.");
            return bytes;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _log($"Push of {args.What} from {source.Root} to {attached.Repository.HostName} stopped after {sent} stored bytes.");
            throw;
        }
    }

    /// <summary>
    /// Copies an object between two repositories of this host (<see cref="RepoOp.CopyObject"/>): the chunks never leave
    /// the machine. Returns the answer and the committed manifest's JSON.
    /// </summary>
    private async Task<(CopyObjectAnswer Answer, ReadOnlyMemory<byte> Manifest)> CopyHereAsync(
        CopyObjectArgs args, LocalDirectoryRepository source, LocalDirectoryRepository target, IProgress<string> progress, CancellationToken cancellationToken)
    {
        var throttle = args.MaxMBps is { } mbps ? new TransferThrottle(mbps, _time) : null;
        long sent = 0;
        long reported = 0;
        void Copied(long bytes)
        {
            sent += bytes;
            if (sent - reported >= CopyProgressStep)
            {
                reported = sent;
                progress.Report(CopyProgress.Sent + sent.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        void Planned(long bytes) => progress.Report(CopyProgress.Planned + bytes.ToString(System.Globalization.CultureInfo.InvariantCulture));

        var started = _time.GetTimestamp();
        CopyOutcome outcome;
        ReadOnlyMemory<byte> manifest;
        try
        {
            if (args.Kind == CopyObjectKind.RestorePoint)
            {
                outcome = await RepositoryCopier.CopyRestorePointAsync(
                    source, args.SourceId, target, args.TargetId, args.Mark is { } mark ? mark.Apply : null, throttle, Copied, args.What, args.SourceName, cancellationToken, Planned)
                    .ConfigureAwait(false);
                manifest = JsonSerializer.SerializeToUtf8Bytes(outcome.RestorePoint!, CoreJsonContext.Default.RestorePointManifest);
            }
            else
            {
                outcome = await RepositoryCopier.CopySqlBackupAsync(
                    source, args.SourceId, target, args.TargetId, args.Mark is null ? null : CopyMark.ApplySql, throttle, Copied, args.What, args.SourceName, cancellationToken, Planned)
                    .ConfigureAwait(false);
                manifest = JsonSerializer.SerializeToUtf8Bytes(outcome.SqlBackup!, SqlBackupJsonContext.Default.SqlBackupManifest);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _log($"Copy of {args.What} from {source.Root} to {target.Root} stopped after {sent} stored bytes; what arrived stays for the next try.");
            throw;
        }

        _log(outcome.AlreadyThere
            ? $"Copy of {args.What} from {source.Root} to {target.Root}: there already."
            : $"Copied {args.What} from {source.Root} to {target.Root} here: {outcome.Bytes} stored bytes in {_time.GetElapsedTime(started).TotalSeconds:0.#} s, {outcome.ReusedChunks} of {outcome.Chunks} chunk(s) were there already.");
        return (new CopyObjectAnswer(outcome.Path, outcome.Bytes, outcome.Chunks, outcome.ReusedChunks, outcome.AlreadyThere), manifest);
    }

    private LocalDirectoryRepository Repository(Guid repositoryId) =>
        _repositories.TryGetValue(repositoryId, out var lazy) && lazy.IsValueCreated && lazy.Value.IsCompletedSuccessfully
            ? lazy.Value.Result
            : throw new KeyNotFoundException($"Repository {repositoryId} is not open on this host.");

    /// <summary>
    /// Opens the repository found where a new one was to be created, with the key sent. That key was derived for the new
    /// repository's id and cannot open another one: then the repository found says which key it needs
    /// (<see cref="RepositoryKeyRequiredException"/>), so that the caller can send that one.
    /// </summary>
    private static async Task<LocalDirectoryRepository> OpenFoundAsync(RepositoryKeyArgs? encryption, Func<Crypto.RepositoryKey?, Task<LocalDirectoryRepository>> open)
    {
        using var key = encryption?.ToKey();
        try
        {
            return await open(key).ConfigureAwait(false);
        }
        catch (RepositoryKeyMismatchException ex) when (encryption is not null && ex.RepositoryId != encryption.RepositoryUuid)
        {
            return await open(null).ConfigureAwait(false);
        }
    }

    /// <summary>The key sent for the repository, if it is the one for <paramref name="expected"/> (a key derived for another repository cannot open it).</summary>
    private static Crypto.RepositoryKey? KeyFor(RepositoryKeyArgs? encryption, Guid? expected)
    {
        if (encryption is null)
        {
            return null;
        }

        if (expected is { } id && id != encryption.RepositoryUuid)
        {
            throw new ArgumentException($"The key sent ({encryption}) is for another repository than {id}.");
        }

        return encryption.ToKey();
    }

    private static OpenedRepository Describe(LocalDirectoryRepository repository)
    {
        var info = repository.Info;
        var stats = repository.GetStorageStats();
        return new OpenedRepository(
            info.RepositoryId, info.Location, info.ChunkSize, info.Hash, info.Compression, info.CompressionLevel, repository.FormatVersion, repository.PackTargetSize,
            repository.LooseChunksMayExist, repository.OpenReport, stats.TotalBytes, stats.FreeBytes)
        {
            EncryptionFingerprint = repository.Descriptor.Encryption?.Fingerprint,
            ObjectLock = repository.Descriptor.ObjectLock,
        };
    }

    /// <summary>One connection: its lanes, the operations running, and what they hold.</summary>
    /// <param name="grant">A connection on the data port: it holds the granted writer as handle 1 and may only write into it.</param>
    private sealed class Session(RepositoryHost host, IReadOnlyList<RepositoryLane> lanes, Grant? grant = null) : IAsyncDisposable
    {
        /// <summary>The granted writer's handle on a connection made with a token.</summary>
        public const long LentHandle = 1;

        private readonly ConcurrentDictionary<long, object> _handles = grant is null
            ? new()
            : new(new Dictionary<long, object> { [LentHandle] = grant.Lent is IRepositoryWriter writer ? new LentWriter(writer) : new LentImport(grant.Lent) });

        /// <summary>The imports begun on this connection: their repository and object (for a grant).</summary>
        private readonly ConcurrentDictionary<long, (Guid RepositoryId, Guid Id)> _imports = new();
        private readonly ConcurrentDictionary<long, Operation> _operations = new();
        private readonly ConcurrentDictionary<long, Guid> _writerRepositories = new();
        private readonly CancellationTokenSource _stop = new();
        private long _nextHandle = grant is null ? 0 : LentHandle;

        /// <summary>Ends the connection (its token was revoked).</summary>
        public async Task StopAsync()
        {
            try
            {
                await _stop.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // Ended already.
            }
        }

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
            var receivers = lanes.Select(lane => Task.Run(() => ReceiveAsync(lane, linked.Token), CancellationToken.None)).ToList();

            // One lane ending ends the connection: the caller fails what is waiting, and so the rest is dropped here.
            await Task.WhenAny(receivers).ConfigureAwait(false);
            await linked.CancelAsync().ConfigureAwait(false);
            try
            {
                await Task.WhenAll(receivers).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Ended.
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            await host.RevokeAsync(this, null).ConfigureAwait(false);
            foreach (var (_, operation) in _operations)
            {
                await operation.Cancel.CancelAsync().ConfigureAwait(false);
            }

            foreach (var (_, operation) in _operations)
            {
                try
                {
                    await operation.Running.ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Cancelled with the connection.
                }
            }

            foreach (var (_, handle) in _handles)
            {
                await DropAsync(handle).ConfigureAwait(false);
            }

            _handles.Clear();
            foreach (var lane in lanes)
            {
                await lane.DisposeAsync().ConfigureAwait(false);
            }

            _stop.Dispose();
        }

        private async Task ReceiveAsync(RepositoryLane lane, CancellationToken cancellationToken)
        {
            while (await lane.ReceiveAsync(cancellationToken).ConfigureAwait(false) is { } frame)
            {
                switch (frame.Kind)
                {
                    case FrameKind.Request:
                        var operation = new Operation(CancellationTokenSource.CreateLinkedTokenSource(cancellationToken), new SemaphoreSlim(0), new Pipe());
                        _operations[frame.Id] = operation;
                        operation.Running = Task.Run(() => RunAsync(lane, frame, operation), CancellationToken.None);
                        break;
                    case FrameKind.Credit when _operations.TryGetValue(frame.Id, out var streaming):
                        using (frame)
                        {
                            streaming.Credits.Release(JsonSerializer.Deserialize<int>(frame.Json.Span));
                        }

                        break;
                    case FrameKind.Cancel when _operations.TryGetValue(frame.Id, out var cancelled):
                        using (frame)
                        {
                            await cancelled.Cancel.CancelAsync().ConfigureAwait(false);
                        }

                        break;
                    case FrameKind.Upload when _operations.TryGetValue(frame.Id, out var uploading):
                        using (frame)
                        {
                            await uploading.Upload.Writer.WriteAsync(frame.Data, cancellationToken).ConfigureAwait(false);
                        }

                        break;
                    case FrameKind.UploadEnd when _operations.TryGetValue(frame.Id, out var uploaded):
                        using (frame)
                        {
                            await uploaded.Upload.Writer.CompleteAsync().ConfigureAwait(false);
                        }

                        break;
                    default:
                        frame.Dispose(); // for an operation that ended
                        break;
                }
            }
        }

        private async Task RunAsync(RepositoryLane lane, ReceivedFrame request, Operation operation)
        {
            var op = (RepoOp)request.Op;
            try
            {
                using (request)
                {
                    await HandleAsync(lane, request, op, operation).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                try
                {
                    await lane.SendAsync(request.Id, FrameKind.Error, (ushort)op, RepositoryCaller.Json(RemoteJson.FromException(ex)), default, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception sendFailed) when (sendFailed is System.Net.WebSockets.WebSocketException or IOException or ObjectDisposedException or OperationCanceledException)
                {
                    // The connection is gone.
                }
            }
            finally
            {
                _operations.TryRemove(request.Id, out _);
                await operation.Upload.Reader.CompleteAsync().ConfigureAwait(false);
                operation.Cancel.Dispose();
            }
        }

        private Task HandleAsync(RepositoryLane lane, ReceivedFrame request, RepoOp op, Operation operation) =>
            grant is null ? HandleAnyAsync(lane, request, op, operation) : HandleLentAsync(lane, request, op, operation);

        private async Task HandleAnyAsync(RepositoryLane lane, ReceivedFrame request, RepoOp op, Operation operation)
        {
            var ct = operation.Cancel.Token;
            var progress = new Progress(lane, request.Id, op);
            switch (op)
            {
                case RepoOp.Open:
                    await ReplyAsync(lane, request, await host.OpenAsync(Args<OpenArgs>(request), ct).ConfigureAwait(false)).ConfigureAwait(false);
                    break;
                case RepoOp.Create:
                    await ReplyAsync(lane, request, await host.CreateAsync(Args<CreateArgs>(request), ct).ConfigureAwait(false)).ConfigureAwait(false);
                    break;
                case RepoOp.Close:
                    await host.CloseAsync(Args<RepoArgs>(request).RepositoryId).ConfigureAwait(false);
                    await ReplyAsync(lane, request, null).ConfigureAwait(false);
                    break;
                case RepoOp.Stats:
                {
                    var stats = host.Repository(Args<RepoArgs>(request).RepositoryId).GetStorageStats();
                    await ReplyAsync(lane, request, stats).ConfigureAwait(false);
                    break;
                }

                case RepoOp.Activity:
                    await ReplyAsync(lane, request, host.Repository(Args<RepoArgs>(request).RepositoryId).Activity).ConfigureAwait(false);
                    break;
                case RepoOp.ListRestorePoints:
                {
                    var repository = host.Repository(Args<RepoArgs>(request).RepositoryId);
                    await foreach (var info in repository.ListRestorePointsAsync(ct).ConfigureAwait(false))
                    {
                        await ItemAsync(lane, request, operation, new CommitAnswer(info.Path), ManifestJson(info.Manifest), ct).ConfigureAwait(false);
                    }

                    await ReplyAsync(lane, request, null).ConfigureAwait(false);
                    break;
                }

                case RepoOp.TryGetManifest:
                {
                    var args = Args<IdArgs>(request);
                    var info = await ((IBackupRepository)host.Repository(args.RepositoryId)).TryGetManifestAsync(args.Id, ct).ConfigureAwait(false);
                    await ReplyAsync(lane, request, new ManifestFound(info is not null, info?.Path), info is null ? default : ManifestJson(info.Manifest)).ConfigureAwait(false);
                    break;
                }

                case RepoOp.Pin:
                {
                    var args = Args<IdArgs>(request);
                    await ReplyAsync(lane, request, Hold(host.Repository(args.RepositoryId).Pin(args.Id))).ConfigureAwait(false);
                    break;
                }

                case RepoOp.PinSqlBackup:
                {
                    var args = Args<IdArgs>(request);
                    await ReplyAsync(lane, request, Hold(host.Repository(args.RepositoryId).PinSqlBackup(args.Id))).ConfigureAwait(false);
                    break;
                }

                case RepoOp.Release:
                {
                    var handle = Args<HandleArgs>(request).Handle;
                    if (_handles.TryRemove(handle, out var held))
                    {
                        if (held is IRepositoryWriter or IRestorePointImport or ISqlBackupImport)
                        {
                            await host.RevokeAsync(this, handle).ConfigureAwait(false);
                        }

                        _imports.TryRemove(handle, out _);

                        await DropAsync(held).ConfigureAwait(false);
                    }

                    await ReplyAsync(lane, request, null).ConfigureAwait(false);
                    break;
                }

                case RepoOp.GrantWriter:
                {
                    var args = Args<GrantArgs>(request);
                    object lent;
                    Guid repositoryId;
                    Guid objectId;
                    if (_imports.TryGetValue(args.Handle, out var import) && _handles.TryGetValue(args.Handle, out var held))
                    {
                        (lent, repositoryId, objectId) = (held, import.RepositoryId, import.Id);
                    }
                    else
                    {
                        var writer = Held<IRepositoryWriter>(args.Handle);
                        repositoryId = _writerRepositories.TryGetValue(args.Handle, out var id) ? id : throw new KeyNotFoundException($"Handle {args.Handle} is no writer or import begun on this connection.");
                        (lent, objectId) = (writer, writer.RestorePointId);
                    }

                    var token = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                    host._grants[token] = new Grant(this, args.Handle, lent, objectId, host.Repository(repositoryId), repositoryId, args.BaseRestorePointId, host._time.GetUtcNow() + TokenLifetime);
                    await ReplyAsync(lane, request, new GrantAnswer(token, LentHandle)).ConfigureAwait(false);
                    break;
                }

                case RepoOp.AttachWriter:
                {
                    var args = Args<AttachArgs>(request);
                    var connect = host.ConnectData ?? throw new NotSupportedException("This host does not write into repositories elsewhere; update the agent.");
                    var connectedLanes = await connect(args, ct).ConfigureAwait(false);
                    var caller = new RepositoryCaller(connectedLanes, args.HostName);
                    try
                    {
                        var remote = new RemoteRepository(args.RepositoryId, string.Empty, Guid.Empty, () => caller, args.HostName, hostProxyId: args.HostProxyId);
                        await remote.EnsureOpenAsync(ct).ConfigureAwait(false);
                        var attached = new Attachment(caller, remote, remote.AttachWriter(args.WriterHandle, args.RestorePointId));
                        await ReplyAsync(lane, request, Hold(attached)).ConfigureAwait(false);
                    }
                    catch
                    {
                        await caller.DisposeAsync().ConfigureAwait(false);
                        throw;
                    }

                    break;
                }

                case RepoOp.DeleteRestorePoint:
                {
                    var args = Args<IdArgs>(request);
                    await host.Repository(args.RepositoryId).DeleteRestorePointAsync(args.Id, ct).ConfigureAwait(false);
                    await ReplyAsync(lane, request, null).ConfigureAwait(false);
                    break;
                }

                case RepoOp.DeleteSqlBackup:
                {
                    var args = Args<IdArgs>(request);
                    await host.Repository(args.RepositoryId).DeleteSqlBackupAsync(args.Id, ct).ConfigureAwait(false);
                    await ReplyAsync(lane, request, null).ConfigureAwait(false);
                    break;
                }

                case RepoOp.CollectGarbage:
                    await ReplyAsync(lane, request, await host.Repository(Args<RepoArgs>(request).RepositoryId).CollectGarbageAsync(progress, ct).ConfigureAwait(false)).ConfigureAwait(false);
                    break;
                case RepoOp.WriteTapeArchive:
                {
                    var args = Args<TapeArchiveArgs>(request);
                    var archives = host.TapeArchives ?? throw new NotSupportedException("The agent on this machine cannot write tape archives from its repositories.");
                    var (answer, locations) = await archives.WriteAsync(host.Repository(args.RepositoryId), args, ChunkIds.Unpack(request.Data.Span), progress, ct).ConfigureAwait(false);
                    await ReplyAsync(lane, request, answer, locations).ConfigureAwait(false);
                    break;
                }

                case RepoOp.CopyObject:
                {
                    var args = Args<CopyObjectArgs>(request);
                    var source = host.Repository(args.SourceRepositoryId);
                    var target = host.Repository(args.TargetRepositoryId);
                    Interlocked.Increment(ref host._localWork);
                    try
                    {
                        var (answer, manifest) = await host.CopyHereAsync(args, source, target, progress, ct).ConfigureAwait(false);
                        await ReplyAsync(lane, request, answer, manifest).ConfigureAwait(false);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref host._localWork);
                    }

                    break;
                }

                case RepoOp.PushToAttached:
                {
                    var args = Args<PushArgs>(request);
                    var attached = Held<Attachment>(args.Handle);
                    var source = host.Repository(args.SourceRepositoryId);
                    Interlocked.Increment(ref host._localWork);
                    try
                    {
                        var ids = ChunkIds.Unpack(request.Data.Span);
                        var bytes = await host.PushAsync(source, attached, ids, args, progress, ct).ConfigureAwait(false);
                        await ReplyAsync(lane, request, new PushAnswer(bytes, ids.Length)).ConfigureAwait(false);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref host._localWork);
                    }

                    break;
                }

                case RepoOp.Verify:
                {
                    var args = Args<VerifyArgs>(request);
                    await ReplyAsync(lane, request, await host.Repository(args.RepositoryId).VerifyAsync(args.Id, args.Depth, progress, ct).ConfigureAwait(false)).ConfigureAwait(false);
                    break;
                }

                case RepoOp.VerifySqlBackup:
                {
                    var args = Args<VerifyArgs>(request);
                    await ReplyAsync(lane, request, await host.Repository(args.RepositoryId).VerifySqlBackupAsync(args.Id, args.Depth, progress, ct).ConfigureAwait(false)).ConfigureAwait(false);
                    break;
                }

                case RepoOp.ListSqlBackups:
                {
                    var repository = host.Repository(Args<RepoArgs>(request).RepositoryId);
                    await foreach (var info in repository.ListSqlBackupsAsync(ct).ConfigureAwait(false))
                    {
                        await ItemAsync(lane, request, operation, new CommitAnswer(info.Path), SqlManifestJson(info.Manifest), ct).ConfigureAwait(false);
                    }

                    await ReplyAsync(lane, request, null).ConfigureAwait(false);
                    break;
                }

                case RepoOp.PackStats:
                    await ReplyAsync(lane, request, host.Repository(Args<RepoArgs>(request).RepositoryId).GetPackStats()).ConfigureAwait(false);
                    break;
                case RepoOp.RollbackObjectStore:
                    await ReplyAsync(lane, request, await host.RollbackObjectStoreAsync(Args<RollbackArgs>(request), ct).ConfigureAwait(false)).ConfigureAwait(false);
                    break;
                case RepoOp.UpgradeToPacks:
                {
                    var args = Args<UpgradeArgs>(request);
                    var repository = host.Repository(args.RepositoryId);
                    await repository.UpgradeToPacksAsync(args.PackTargetSize, ct).ConfigureAwait(false);
                    await ReplyAsync(lane, request, Describe(repository)).ConfigureAwait(false);
                    break;
                }

                case RepoOp.PackLoose:
                {
                    var args = Args<PackLooseArgs>(request);
                    var result = await host.Repository(args.RepositoryId).PackLooseChunksAsync(TimeSpan.FromMilliseconds(args.MaxMilliseconds), progress, ct).ConfigureAwait(false);
                    await ReplyAsync(lane, request, result).ConfigureAwait(false);
                    break;
                }

                case RepoOp.ReadChunk:
                {
                    // The stored record (compressed): the caller decodes and checks it.
                    var args = Args<IdArgs>(request);
                    var id = ChunkIds.FromHex(Encoding.UTF8.GetString(request.Data.Span));
                    var locator = (IChunkLocator)host.Repository(args.RepositoryId);
                    var plan = locator.PlanRead([id]);
                    if (plan.Missing.Count > 0)
                    {
                        throw new ChunkMissingException(id, host.Repository(args.RepositoryId).Root);
                    }

                    await foreach (var chunk in locator.ReadStoredAsync(plan, ct).ConfigureAwait(false))
                    {
                        await ReplyAsync(lane, request, chunk.RawLength, chunk.Record).ConfigureAwait(false);
                        break;
                    }

                    break;
                }

                case RepoOp.OpenRestorePoint:
                {
                    var args = Args<IdArgs>(request);
                    var reader = await host.Repository(args.RepositoryId).OpenRestorePointAsync(args.Id, ct).ConfigureAwait(false);
                    var answer = Hold(reader);
                    await ReplyAsync(lane, request, answer, ManifestJson(reader.Manifest)).ConfigureAwait(false);
                    break;
                }

                case RepoOp.ReadDiskIndex:
                {
                    var args = Args<KeyArgs>(request);
                    var index = await Held<IRestorePointReader>(args.Handle).ReadDiskIndexAsync(args.Key, ct).ConfigureAwait(false);
                    await ReplyIndexAsync(lane, request, operation, index, args.Pieces, ct).ConfigureAwait(false);
                    break;
                }

                case RepoOp.ReadFileTreeIndex:
                {
                    var args = Args<KeyArgs>(request);
                    var index = await Held<IRestorePointReader>(args.Handle).ReadFileTreeIndexAsync(args.Key, ct).ConfigureAwait(false);
                    await ReplyIndexAsync(lane, request, operation, index, args.Pieces, ct).ConfigureAwait(false);
                    break;
                }

                case RepoOp.ReadBlob:
                {
                    var args = Args<HandleArgs>(request);
                    var blob = JsonSerializer.Deserialize(request.Data.Span, CoreJsonContext.Default.ManifestBlob) ?? throw new InvalidDataException("No blob named.");
                    await using var stream = await Held<IRestorePointReader>(args.Handle).OpenBlobAsync(blob, ct).ConfigureAwait(false);
                    using var copy = new MemoryStream();
                    await stream.CopyToAsync(copy, ct).ConfigureAwait(false);
                    await ReplyAsync(lane, request, null, copy.GetBuffer().AsMemory(0, (int)copy.Length)).ConfigureAwait(false);
                    break;
                }

                case RepoOp.BeginWrite:
                {
                    var args = Args<BeginWriteArgs>(request);
                    var basePin = args.BasePin is { } pin ? Held<IRestorePointPin>(pin) : null;
                    var writer = await ((IBackupRepository)host.Repository(args.RepositoryId)).BeginWriteAsync(args.Id, args.VmId, basePin, ct).ConfigureAwait(false);
                    var answer = Hold(writer);
                    _writerRepositories[answer.Handle] = args.RepositoryId;
                    await ReplyAsync(lane, request, answer).ConfigureAwait(false);
                    break;
                }

                case RepoOp.TryReuse:
                {
                    var handle = Args<HandleArgs>(request).Handle;
                    var ids = ChunkIds.Unpack(request.Data.Span);
                    var reused = new bool[ids.Length];
                    if (Imported(handle) is { } import)
                    {
                        for (var i = 0; i < ids.Length; i++)
                        {
                            reused[i] = import.TryReuse(ids[i]);
                        }
                    }
                    else
                    {
                        await Held<IRepositoryWriter>(handle).TryReuseChunksAsync(ids, reused, ct).ConfigureAwait(false);
                    }

                    var answer = new byte[ids.Length];
                    for (var i = 0; i < ids.Length; i++)
                    {
                        answer[i] = reused[i] ? (byte)1 : (byte)0;
                    }

                    await ReplyAsync(lane, request, null, answer).ConfigureAwait(false);
                    break;
                }

                case RepoOp.PutEncoded:
                {
                    var args = Args<ChunkArgs>(request);
                    var result = Imported(args.Handle) is { } import
                        ? await import.Put(ChunkIds.FromHex(args.Chunk), request.Data, ct).ConfigureAwait(false)
                        : await Held<IRepositoryWriter>(args.Handle).PutEncodedChunkAsync(ChunkIds.FromHex(args.Chunk), request.Data, ct).ConfigureAwait(false);
                    await ReplyAsync(lane, request, result).ConfigureAwait(false);
                    break;
                }

                // SQL Server backups read by the caller: the manifest, then a file's index; the caller reads the chunks and checks the file.
                case RepoOp.OpenSqlBackup:
                {
                    var args = Args<IdArgs>(request);
                    var reader = await host.Repository(args.RepositoryId).OpenSqlBackupAsync(args.Id, ct).ConfigureAwait(false);
                    await ReplyAsync(lane, request, Hold(reader), SqlManifestJson(reader.Manifest)).ConfigureAwait(false);
                    break;
                }

                case RepoOp.SqlReadFile:
                {
                    var args = Args<KeyArgs>(request);
                    var (_, index) = await Held<LocalDirectoryRepository.SqlBackupReader>(args.Handle).ReadIndexAsync(args.Key, ct).ConfigureAwait(false);
                    await ReplyIndexAsync(lane, request, operation, index, args.Pieces, ct).ConfigureAwait(false);
                    break;
                }

                // Copies into a repository here (moves between extents, restores from tape, copies): stored chunks, files, then the manifest.
                case RepoOp.BeginImport:
                {
                    var args = Args<IdArgs>(request);
                    var original = JsonSerializer.Deserialize(request.Data.Span, CoreJsonContext.Default.RestorePointManifest) ?? throw new InvalidDataException("No manifest.");
                    var answer = Hold(host.Repository(args.RepositoryId).BeginImport(args.Id, original));
                    _imports[answer.Handle] = (args.RepositoryId, args.Id);
                    await ReplyAsync(lane, request, answer).ConfigureAwait(false);
                    break;
                }

                case RepoOp.BeginSqlImport:
                {
                    var args = Args<IdArgs>(request);
                    var original = JsonSerializer.Deserialize(request.Data.Span, SqlBackupJsonContext.Default.SqlBackupManifest) ?? throw new InvalidDataException("No manifest.");
                    var answer = Hold(host.Repository(args.RepositoryId).BeginSqlImport(args.Id, original));
                    _imports[answer.Handle] = (args.RepositoryId, args.Id);
                    await ReplyAsync(lane, request, answer).ConfigureAwait(false);
                    break;
                }

                case RepoOp.ImportWriteFile:
                {
                    var args = Args<KeyArgs>(request);
                    var import = Imported(args.Handle) ?? throw new KeyNotFoundException($"Handle {args.Handle} is no import on this host.");
                    await import.WriteFile(args.Key, request.Data, ct).ConfigureAwait(false);
                    await ReplyAsync(lane, request, null).ConfigureAwait(false);
                    break;
                }

                case RepoOp.ImportCommit:
                {
                    // The caller adjusted the manifest already (an adjustment cannot travel); the host sets this repository's ids again.
                    var args = Args<HandleArgs>(request);
                    switch (_handles.TryGetValue(args.Handle, out var held) ? held : null)
                    {
                        case IRestorePointImport points:
                        {
                            var manifest = JsonSerializer.Deserialize(request.Data.Span, CoreJsonContext.Default.RestorePointManifest) ?? throw new InvalidDataException("No manifest.");
                            var info = await points.CommitAsync(_ => manifest, ct).ConfigureAwait(false);
                            await ReplyAsync(lane, request, new CommitAnswer(info.Path), ManifestJson(info.Manifest)).ConfigureAwait(false);
                            break;
                        }

                        case ISqlBackupImport sql:
                        {
                            var manifest = JsonSerializer.Deserialize(request.Data.Span, SqlBackupJsonContext.Default.SqlBackupManifest) ?? throw new InvalidDataException("No manifest.");
                            var info = await sql.CommitAsync(_ => manifest, ct).ConfigureAwait(false);
                            await ReplyAsync(lane, request, new CommitAnswer(info.Path), SqlManifestJson(info.Manifest)).ConfigureAwait(false);
                            break;
                        }

                        default:
                            throw new KeyNotFoundException($"Handle {args.Handle} is no import on this host.");
                    }

                    break;
                }

                case RepoOp.BackupDisk:
                {
                    var args = Args<BackupDiskArgs>(request);
                    var backup = host.Direct ?? throw new NotSupportedException("This repository host does not back up disks itself.");

                    // Into a repository here (direct), or one held elsewhere and reached through its data port (proxy to proxy).
                    var (repository, writer) = _handles.TryGetValue(args.Handle, out var held) && held is Attachment attached
                        ? ((IBackupRepository)attached.Repository, attached.Writer)
                        : (host.Repository(args.RepositoryId), Held<IRepositoryWriter>(args.Handle));
                    Interlocked.Increment(ref host._diskBackups);
                    try
                    {
                        var answer = await backup.BackupAsync(args.Request, request.Data.ToArray(), repository, writer, progress, ct).ConfigureAwait(false);
                        await ReplyAsync(lane, request, null, answer).ConfigureAwait(false);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref host._diskBackups);
                    }

                    break;
                }

                case RepoOp.WriteDiskIndex:
                {
                    var args = Args<KeyArgs>(request);
                    var index = ChunkIndexFormat.Deserialize(await RequestDataAsync(request, operation, ct).ConfigureAwait(false));
                    var written = await Held<IRepositoryWriter>(args.Handle).WriteDiskIndexAsync(args.Key, index, ct).ConfigureAwait(false);
                    await ReplyAsync(lane, request, null, IndexRefJson(written)).ConfigureAwait(false);
                    break;
                }

                case RepoOp.WriteFileTreeIndex:
                {
                    var args = Args<KeyArgs>(request);
                    var index = ChunkIndexFormat.Deserialize(await RequestDataAsync(request, operation, ct).ConfigureAwait(false));
                    var written = await Held<IRepositoryWriter>(args.Handle).WriteFileTreeIndexAsync(args.Key, index, ct).ConfigureAwait(false);
                    await ReplyAsync(lane, request, null, IndexRefJson(written)).ConfigureAwait(false);
                    break;
                }

                case RepoOp.WriteBlob:
                {
                    var args = Args<BlobArgs>(request);
                    await using var upload = operation.Upload.Reader.AsStream();
                    var blob = await Held<IRepositoryWriter>(args.Handle).WriteBlobAsync(args.Name, args.Format, upload, ct).ConfigureAwait(false);
                    await ReplyAsync(lane, request, null, JsonSerializer.SerializeToUtf8Bytes(blob, CoreJsonContext.Default.ManifestBlob)).ConfigureAwait(false);
                    break;
                }

                case RepoOp.Commit:
                {
                    var args = Args<HandleArgs>(request);
                    var manifest = JsonSerializer.Deserialize(request.Data.Span, CoreJsonContext.Default.RestorePointManifest) ?? throw new InvalidDataException("No manifest.");
                    var info = await Held<IRepositoryWriter>(args.Handle).CommitAsync(manifest, ct).ConfigureAwait(false);
                    await ReplyAsync(lane, request, new CommitAnswer(info.Path), ManifestJson(info.Manifest)).ConfigureAwait(false);
                    break;
                }

                case RepoOp.BeginSqlBackup:
                {
                    var args = Args<BeginWriteArgs>(request);
                    await ReplyAsync(lane, request, Hold(host.Repository(args.RepositoryId).BeginSqlBackup(args.Id, args.VmId))).ConfigureAwait(false);
                    break;
                }

                case RepoOp.SqlWriteFile:
                {
                    var args = Args<KeyArgs>(request);
                    await using var upload = operation.Upload.Reader.AsStream();
                    await ReplyAsync(lane, request, await Held<ISqlBackupWriter>(args.Handle).WriteFileAsync(args.Key, upload, ct).ConfigureAwait(false)).ConfigureAwait(false);
                    break;
                }

                case RepoOp.SqlCommit:
                {
                    var args = Args<HandleArgs>(request);
                    var manifest = JsonSerializer.Deserialize(request.Data.Span, SqlBackupJsonContext.Default.SqlBackupManifest) ?? throw new InvalidDataException("No manifest.");
                    var info = await Held<ISqlBackupWriter>(args.Handle).CommitAsync(manifest, ct).ConfigureAwait(false);
                    await ReplyAsync(lane, request, new CommitAnswer(info.Path), SqlManifestJson(info.Manifest)).ConfigureAwait(false);
                    break;
                }

                case RepoOp.PlanRead:
                {
                    var args = Args<RepoArgs>(request);
                    var plan = host.Repository(args.RepositoryId).PlanRead(ChunkIds.Unpack(request.Data.Span));
                    await ReplyAsync(lane, request, new PlanSummary(plan.Count, plan.StoredBytes, plan.RawBytes), ChunkIds.Pack([.. plan.Missing])).ConfigureAwait(false);
                    break;
                }

                case RepoOp.ReadStored:
                {
                    var args = Args<RepoArgs>(request);
                    var repository = host.Repository(args.RepositoryId);
                    var plan = repository.PlanRead(ChunkIds.Unpack(request.Data.Span));
                    var buffer = ArrayPool<byte>.Shared.Rent(StoredItem.HeaderSize + (1 << 20));
                    try
                    {
                        await foreach (var chunk in repository.ReadStoredAsync(plan, ct).ConfigureAwait(false))
                        {
                            var length = StoredItem.HeaderSize + chunk.Record.Length;
                            if (buffer.Length < length)
                            {
                                ArrayPool<byte>.Shared.Return(buffer);
                                buffer = ArrayPool<byte>.Shared.Rent(length);
                            }

                            chunk.Id.WriteTo(buffer);
                            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(ChunkId.Size), chunk.RawLength);
                            chunk.Record.CopyTo(buffer.AsMemory(StoredItem.HeaderSize));
                            await ItemAsync(lane, request, operation, null, buffer.AsMemory(0, length), ct).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                    }

                    await ReplyAsync(lane, request, null).ConfigureAwait(false);
                    break;
                }

                case RepoOp.ReadRestorePointFiles:
                {
                    var args = Args<IdArgs>(request);
                    var files = await host.Repository(args.RepositoryId).ReadRestorePointFilesAsync(args.Id, ct).ConfigureAwait(false);
                    await ReplyFilesAsync(lane, request, files).ConfigureAwait(false);
                    break;
                }

                case RepoOp.ReadSqlBackupFiles:
                {
                    var args = Args<IdArgs>(request);
                    var files = await host.Repository(args.RepositoryId).ReadSqlBackupFilesAsync(args.Id, ct).ConfigureAwait(false);
                    await ReplyFilesAsync(lane, request, files).ConfigureAwait(false);
                    break;
                }

                case RepoOp.ListRestorePointChunks:
                {
                    var args = Args<IdArgs>(request);
                    var ids = await host.Repository(args.RepositoryId).ListRestorePointChunksAsync(args.Id, ct).ConfigureAwait(false);
                    await ReplyAsync(lane, request, null, ChunkIds.Pack([.. ids])).ConfigureAwait(false);
                    break;
                }

                case RepoOp.ListSqlBackupChunks:
                {
                    var args = Args<IdArgs>(request);
                    var ids = await host.Repository(args.RepositoryId).ListSqlBackupChunksAsync(args.Id, ct).ConfigureAwait(false);
                    await ReplyAsync(lane, request, null, ChunkIds.Pack([.. ids])).ConfigureAwait(false);
                    break;
                }

                case RepoOp.ContainsRestorePoint:
                {
                    var args = Args<IdArgs>(request);
                    await ReplyAsync(lane, request, host.Repository(args.RepositoryId).ContainsRestorePoint(args.Id)).ConfigureAwait(false);
                    break;
                }

                case RepoOp.ContainsSqlBackup:
                {
                    var args = Args<IdArgs>(request);
                    await ReplyAsync(lane, request, host.Repository(args.RepositoryId).ContainsSqlBackup(args.Id)).ConfigureAwait(false);
                    break;
                }

                case RepoOp.TryDeleteRestorePoint:
                {
                    var args = Args<DeleteArgs>(request);
                    var outcome = await host.Repository(args.RepositoryId).TryDeleteRestorePointAsync(args.Id, TimeSpan.FromMilliseconds(args.WaitMilliseconds), ct).ConfigureAwait(false);
                    await ReplyAsync(lane, request, outcome).ConfigureAwait(false);
                    break;
                }

                case RepoOp.TryDeleteSqlBackup:
                {
                    var args = Args<DeleteArgs>(request);
                    var outcome = await host.Repository(args.RepositoryId).TryDeleteSqlBackupAsync(args.Id, TimeSpan.FromMilliseconds(args.WaitMilliseconds), ct).ConfigureAwait(false);
                    await ReplyAsync(lane, request, outcome).ConfigureAwait(false);
                    break;
                }

                default:
                    throw new NotSupportedException($"The repository host does not know operation {op}; update the agent.");
            }
        }

        /// <summary>
        /// A connection on the data port: it sees the granted repository's description, writes chunks and disk indexes into
        /// the granted writer, and reads the base restore point's indexes; nothing else.
        /// </summary>
        private async Task HandleLentAsync(RepositoryLane lane, ReceivedFrame request, RepoOp op, Operation operation)
        {
            var lent = grant!;
            var ct = operation.Cancel.Token;
            switch (op)
            {
                case RepoOp.Open when Args<OpenArgs>(request).RepositoryId == lent.RepositoryId:
                    await ReplyAsync(lane, request, Describe(lent.Repository)).ConfigureAwait(false);
                    break;
                case RepoOp.TryReuse or RepoOp.PutEncoded or RepoOp.WriteDiskIndex when Args<HandleArgs>(request).Handle == LentHandle:
                case RepoOp.ReadDiskIndex or RepoOp.Release when Args<HandleArgs>(request).Handle != LentHandle || op == RepoOp.Release:
                    await HandleAnyAsync(lane, request, op, operation).ConfigureAwait(false);
                    break;
                case RepoOp.OpenRestorePoint when Args<IdArgs>(request) is var args && args.RepositoryId == lent.RepositoryId && args.Id == lent.BaseRestorePointId:
                {
                    var reader = await lent.Repository.OpenRestorePointAsync(args.Id, ct).ConfigureAwait(false);
                    await ReplyAsync(lane, request, Hold(reader), ManifestJson(reader.Manifest)).ConfigureAwait(false);
                    break;
                }

                default:
                    throw new UnauthorizedAccessException($"Operation {op} is not allowed on a connection that writes into {lent.ObjectId} of another host.");
            }
        }

        /// <summary>A restore point or SQL Server backup coming in under the handle, as its chunks and files are put; null: none.</summary>
        private ImportSink? Imported(long handle) => _handles.TryGetValue(handle, out var held)
            ? (held is LentImport lentImport ? lentImport.Import : held) switch
            {
                IRestorePointImport point => new ImportSink(point.TryReuseChunk, point.PutEncodedChunkAsync, point.WriteFileAsync),
                ISqlBackupImport sql => new ImportSink(sql.TryReuseChunk, sql.PutEncodedChunkAsync, sql.WriteFileAsync),
                _ => null,
            }
            : null;

        private sealed record ImportSink(
            Func<ChunkId, bool> TryReuse, Func<ChunkId, ReadOnlyMemory<byte>, CancellationToken, ValueTask<ChunkPutResult>> Put,
            Func<string, ReadOnlyMemory<byte>, CancellationToken, Task> WriteFile);

        private HandleAnswer Hold(object held)
        {
            var handle = Interlocked.Increment(ref _nextHandle);
            _handles[handle] = held;
            return new HandleAnswer(handle);
        }

        private T Held<T>(long handle)
        {
            if (_handles.TryGetValue(handle, out var held))
            {
                if (held is T typed)
                {
                    return typed;
                }

                if (held is LentWriter { Writer: T lent })
                {
                    return lent;
                }
            }

            throw new KeyNotFoundException($"Handle {handle} is unknown on this host (its connection ended, or it was released).");
        }

        private static async Task DropAsync(object held)
        {
            switch (held)
            {
                case IAsyncDisposable disposable:
                    await disposable.DisposeAsync().ConfigureAwait(false);
                    break;
                case IDisposable disposable:
                    disposable.Dispose();
                    break;
            }
        }

        private static T Args<T>(ReceivedFrame request) =>
            JsonSerializer.Deserialize<T>(request.Json.Span, RemoteJson.Options) ?? throw new InvalidDataException($"Operation {(RepoOp)request.Op} came without arguments.");

        private static Task ReplyAsync(RepositoryLane lane, ReceivedFrame request, object? answer, ReadOnlyMemory<byte> data = default) =>
            lane.SendAsync(request.Id, FrameKind.Reply, request.Op, RepositoryCaller.Json(answer), data, CancellationToken.None);

        private static async Task ReplyFilesAsync(RepositoryLane lane, ReceivedFrame request, IReadOnlyList<RepositoryFile> files)
        {
            var data = new byte[files.Sum(f => f.Content.Length)];
            var offset = 0;
            foreach (var file in files)
            {
                file.Content.CopyTo(data, offset);
                offset += file.Content.Length;
            }

            await ReplyAsync(lane, request, new FileListing([.. files.Select(f => new FileEntry(f.Name, f.Content.Length))]), data).ConfigureAwait(false);
        }

        /// <summary>
        /// Answers with an index: in the reply when it fits (<see cref="RepositoryCaller.WholeData"/>) or the caller does not take
        /// pieces (then a too large one fails as before), else as items of <see cref="RepositoryCaller.UploadPiece"/> bytes
        /// and an empty reply, which <see cref="RepositoryCaller.CallJoinedAsync"/> joins.
        /// </summary>
        private static async Task ReplyIndexAsync(RepositoryLane lane, ReceivedFrame request, Operation operation, ChunkIndex index, bool pieces, CancellationToken cancellationToken)
        {
            var raw = ChunkIndexFormat.Serialize(index);
            if (!pieces || raw.Length <= RepositoryCaller.WholeData)
            {
                await ReplyAsync(lane, request, null, raw).ConfigureAwait(false);
                return;
            }

            for (var offset = 0; offset < raw.Length; offset += RepositoryCaller.UploadPiece)
            {
                await ItemAsync(lane, request, operation, null, raw.AsMemory(offset, Math.Min(RepositoryCaller.UploadPiece, raw.Length - offset)), cancellationToken).ConfigureAwait(false);
            }

            await ReplyAsync(lane, request, null).ConfigureAwait(false);
        }

        /// <summary>
        /// The data of a request: sent with it, or, when the request has none, as an upload after it
        /// (<see cref="RepositoryCaller.CallWithDataAsync"/>, for data larger than a frame).
        /// </summary>
        private static async Task<byte[]> RequestDataAsync(ReceivedFrame request, Operation operation, CancellationToken cancellationToken)
        {
            if (!request.Data.IsEmpty)
            {
                return request.Data.ToArray();
            }

            await using var upload = operation.Upload.Reader.AsStream();
            using var data = new MemoryStream();
            await upload.CopyToAsync(data, cancellationToken).ConfigureAwait(false);
            return data.ToArray();
        }

        /// <summary>Sends an item once the caller gave a credit for it.</summary>
        private static async Task ItemAsync(RepositoryLane lane, ReceivedFrame request, Operation operation, object? answer, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            await operation.Credits.WaitAsync(cancellationToken).ConfigureAwait(false);
            await lane.SendAsync(request.Id, FrameKind.Item, request.Op, RepositoryCaller.Json(answer), data, cancellationToken).ConfigureAwait(false);
        }

        private static byte[] ManifestJson(RestorePointManifest manifest) => JsonSerializer.SerializeToUtf8Bytes(manifest, CoreJsonContext.Default.RestorePointManifest);

        private static byte[] SqlManifestJson(SqlBackupManifest manifest) => JsonSerializer.SerializeToUtf8Bytes(manifest, SqlBackupJsonContext.Default.SqlBackupManifest);

        private static byte[] IndexRefJson(ManifestIndexRef index) => JsonSerializer.SerializeToUtf8Bytes(index, CoreJsonContext.Default.ManifestIndexRef);

        private sealed class Operation(CancellationTokenSource cancel, SemaphoreSlim credits, Pipe upload)
        {
            public CancellationTokenSource Cancel { get; } = cancel;

            public SemaphoreSlim Credits { get; } = credits;

            public Pipe Upload { get; } = upload;

            public Task Running { get; set; } = Task.CompletedTask;
        }

        /// <summary>Progress lines of a long operation, sent as they come (best effort).</summary>
        private sealed class Progress(RepositoryLane lane, long id, RepoOp op) : IProgress<string>
        {
            public void Report(string value) =>
                _ = lane.SendAsync(id, FrameKind.Progress, (ushort)op, Encoding.UTF8.GetBytes(value), default, CancellationToken.None)
                    .ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
        }
    }
}
