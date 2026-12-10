using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;

namespace Backdafuckup.Storage.Remote;

/// <summary>The operations a repository host serves (spec 2026-11-24-1246).</summary>
public enum RepoOp : ushort
{
    // Repository
    Open = 1,
    Create = 2,
    Close = 3,
    Stats = 4,
    ListRestorePoints = 5,
    TryGetManifest = 6,
    Pin = 7,
    PinSqlBackup = 8,
    Release = 9,
    DeleteRestorePoint = 10,
    CollectGarbage = 11,
    Verify = 12,
    ListSqlBackups = 13,
    DeleteSqlBackup = 14,
    VerifySqlBackup = 15,
    PackStats = 16,
    UpgradeToPacks = 17,
    PackLoose = 18,
    Activity = 19,

    // Chunks
    ReadChunk = 30,

    // Restore point readers
    OpenRestorePoint = 40,
    ReadDiskIndex = 41,
    ReadFileTreeIndex = 42,
    ReadBlob = 43,

    // Writers
    BeginWrite = 50,
    TryReuse = 51,
    PutEncoded = 52,
    WriteDiskIndex = 53,
    WriteFileTreeIndex = 54,
    WriteBlob = 55,
    Commit = 56,

    /// <summary>Back up a disk open on the host's machine into the writer (stage 3, direct); progress frames carry the pipeline's progress.</summary>
    BackupDisk = 57,

    /// <summary>
    /// Proxy to proxy (stage 5), on the repository's host: a one-time token that lets another proxy's connection to this
    /// host's data port write into the writer (and read the base restore point's indexes).
    /// </summary>
    GrantWriter = 58,

    /// <summary>
    /// Proxy to proxy (stage 5), on the reading proxy: connect to the repository host's data port with a token and hold
    /// its writer here, for <see cref="BackupDisk"/> into it.
    /// </summary>
    AttachWriter = 59,

    // SQL backups
    BeginSqlBackup = 60,
    SqlWriteFile = 61,
    SqlCommit = 62,
    OpenSqlBackup = 63,
    SqlReadFile = 64,

    // Bulk reads and copies
    PlanRead = 70,
    ReadStored = 71,
    ReadRestorePointFiles = 72,
    ListRestorePointChunks = 73,
    ReadSqlBackupFiles = 74,
    ListSqlBackupChunks = 75,
    ContainsRestorePoint = 76,
    ContainsSqlBackup = 77,
    TryDeleteRestorePoint = 78,
    TryDeleteSqlBackup = 79,
    BeginImport = 80,
    BeginSqlImport = 81,
    ImportWriteFile = 82,
    ImportCommit = 83,

    // Tape on the proxy
    WriteTapeArchive = 90,

    /// <summary>
    /// Rolls a repository on object storage with S3 Object Lock back to a point in time (spec 2026-12-09-2316, P7), on
    /// the host that reaches its bucket: closed there first, its cache dropped after a real run. Part of
    /// repository-object-lock-v1.
    /// </summary>
    RollbackObjectStore = 93,

    /// <summary>
    /// Copies a restore point or SQL Server backup between two repositories of the host, on the host (backup copy jobs,
    /// moves between extents): only the chunks the target lacks, verified there; progress frames carry the bytes.
    /// </summary>
    CopyObject = 91,

    /// <summary>
    /// Proxy to proxy for copies, on the source's proxy: reads chunks from a repository there and puts them into the import
    /// of another proxy it holds attached (<see cref="AttachWriter"/>, lent with <see cref="GrantWriter"/>); progress
    /// frames carry the bytes. The server writes the files and commits.
    /// </summary>
    PushToAttached = 92,
}

/// <summary>The operation failed on the host; <see cref="RemoteType"/> names the host's exception.</summary>
public sealed class RemoteRepositoryException(string remoteType, string message) : IOException(message)
{
    public string RemoteType { get; } = remoteType;
}

/// <summary>
/// The caller's side of a repository connection (the backup server): requests over several lanes, answers matched by
/// request id. Streamed answers are paced by credits; uploads are sent as pieces after the request. Losing any lane ends
/// the connection: every waiting call fails, and the host drops what the connection held (writers, pins, plans).
/// </summary>
public sealed class RepositoryCaller : IAsyncDisposable
{
    /// <summary>Items a stream may send ahead before the caller has taken them.</summary>
    public const int StreamCredit = 16;

    /// <summary>Upload piece size.</summary>
    public const int UploadPiece = 4 << 20;

    /// <summary>
    /// The most data sent in one frame along with a request or a reply (an index); larger data goes in pieces, since a frame
    /// holds at most <see cref="RepositoryLane.MaxFrame"/> (a 1 TB disk's index is about 32 MB at 1 MiB chunks).
    /// </summary>
    public const int WholeData = 16 << 20;

    private readonly RepositoryLane[] _lanes;
    private readonly ConcurrentDictionary<long, Pending> _pending = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task[] _receivers;
    private long _nextId;
    private int _nextLane;
    private Exception? _lost;

    public RepositoryCaller(IReadOnlyList<RepositoryLane> lanes, string name)
    {
        ArgumentNullException.ThrowIfNull(lanes);
        if (lanes.Count == 0)
        {
            throw new ArgumentException("At least one lane.", nameof(lanes));
        }

        Name = name;
        _lanes = [.. lanes];
        RepositoryLane.ShareAnnouncements(_lanes);
        _receivers = [.. _lanes.Select(lane => Task.Run(() => ReceiveAsync(lane)))];
    }

    /// <summary>For messages: "proxy proxy01".</summary>
    public string Name { get; }

    /// <summary>Completes when the connection ends (a lane closed or failed).</summary>
    public Task Completion => Task.WhenAny(_receivers);

    public bool Connected => _lost is null;

    /// <summary>A request with one answer. The caller disposes the reply frame.</summary>
    public async Task<ReceivedFrame> CallAsync(RepoOp op, object? args, ReadOnlyMemory<byte> data, CancellationToken cancellationToken, IProgress<string>? progress = null)
    {
        var (id, pending, lane) = Register(progress);
        try
        {
            await lane.SendAsync(id, FrameKind.Request, (ushort)op, Json(args), data, cancellationToken).ConfigureAwait(false);
            using (cancellationToken.Register(() => _ = CancelAsync(lane, id, op)))
            {
                return await ReplyAsync(pending.Frames.Reader, op, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>
    /// Like <see cref="CallAsync(RepoOp, object?, ReadOnlyMemory{byte}, CancellationToken, IProgress{string}?)"/>, for a long
    /// operation that holds something on the host (a copy's import): cancelled, it waits for the host to stop it (its
    /// answer), at most <paramref name="grace"/>, so that what it held is let go before the caller goes on.
    /// </summary>
    public async Task<ReceivedFrame> CallToEndAsync(RepoOp op, object? args, ReadOnlyMemory<byte> data, TimeSpan grace, CancellationToken cancellationToken, IProgress<string>? progress = null)
    {
        var (id, pending, lane) = Register(progress);
        try
        {
            await lane.SendAsync(id, FrameKind.Request, (ushort)op, Json(args), data, cancellationToken).ConfigureAwait(false);
            using var stopped = new CancellationTokenSource();
            using (cancellationToken.Register(() =>
                   {
                       _ = CancelAsync(lane, id, op);
                       stopped.CancelAfter(grace);
                   }))
            {
                try
                {
                    return await ReplyAsync(pending.Frames.Reader, op, stopped.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (cancellationToken.IsCancellationRequested && ex is not OutOfMemoryException)
                {
                    // The host stopped it (its error), or did not within the grace: cancelled either way.
                    throw new OperationCanceledException($"{op} on {Name} was cancelled.", ex, cancellationToken);
                }
            }
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    public async Task<T> CallAsync<T>(RepoOp op, object? args, CancellationToken cancellationToken, IProgress<string>? progress = null)
    {
        using var reply = await CallAsync(op, args, default, cancellationToken, progress).ConfigureAwait(false);
        return Read<T>(reply);
    }

    public async Task CallAsync(RepoOp op, object? args, CancellationToken cancellationToken)
    {
        using var reply = await CallAsync(op, args, default, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A request whose answer is a stream of items, then a reply. Each item frame is disposed by the caller.</summary>
    public async IAsyncEnumerable<ReceivedFrame> StreamAsync(RepoOp op, object? args, ReadOnlyMemory<byte> data, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var (id, pending, lane) = Register(null);
        var done = false;
        try
        {
            await lane.SendAsync(id, FrameKind.Request, (ushort)op, Json(args), data, cancellationToken).ConfigureAwait(false);
            await lane.SendAsync(id, FrameKind.Credit, (ushort)op, Json(StreamCredit), default, cancellationToken).ConfigureAwait(false);
            while (true)
            {
                var frame = await NextAsync(pending.Frames.Reader, cancellationToken).ConfigureAwait(false);
                if (frame.Kind == FrameKind.Item)
                {
                    yield return frame;
                    await lane.SendAsync(id, FrameKind.Credit, (ushort)op, Json(1), default, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                using (frame)
                {
                    done = true;
                    Throw(frame, op);
                    yield break;
                }
            }
        }
        finally
        {
            // Left early (a reader stopped): the host stops sending and drops what is still on the way.
            if (!done && Connected)
            {
                await CancelAsync(lane, id, op).ConfigureAwait(false);
            }

            if (_pending.TryRemove(id, out var left))
            {
                while (left.Frames.Reader.TryRead(out var frame))
                {
                    frame.Dispose();
                }
            }
        }
    }

    /// <summary>A request followed by the content of <paramref name="upload"/> in pieces; the answer comes after the upload's end.</summary>
    public async Task<ReceivedFrame> UploadAsync(RepoOp op, object? args, Stream upload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(upload);
        var (id, pending, lane) = Register(null);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(UploadPiece);
        try
        {
            await lane.SendAsync(id, FrameKind.Request, (ushort)op, Json(args), default, cancellationToken).ConfigureAwait(false);
            int read;
            while ((read = await upload.ReadAsync(buffer.AsMemory(0, UploadPiece), cancellationToken).ConfigureAwait(false)) > 0)
            {
                // A host that failed early answers before the end: stop sending.
                if (pending.Frames.Reader.TryPeek(out _))
                {
                    break;
                }

                await lane.SendAsync(id, FrameKind.Upload, (ushort)op, default, buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }

            await lane.SendAsync(id, FrameKind.UploadEnd, (ushort)op, default, default, cancellationToken).ConfigureAwait(false);
            return await ReplyAsync(pending.Frames.Reader, op, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>
    /// A request with data of any size and one answer: the data in the request when it fits (<see cref="WholeData"/>), as
    /// every host takes it, else as an upload after it (hosts that know an empty request means an upload).
    /// </summary>
    public Task<ReceivedFrame> CallWithDataAsync(RepoOp op, object? args, byte[] data, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);
        return data.Length <= WholeData
            ? CallAsync(op, args, data, cancellationToken)
            : UploadAsync(op, args, new MemoryStream(data, writable: false), cancellationToken);
    }

    /// <summary>
    /// A request whose answer may come as items before its reply (a host sends an index larger than <see cref="WholeData"/>
    /// in pieces): the data of the items and of the reply, joined. A host that answers in one reply gives its data alone.
    /// </summary>
    public async Task<byte[]> CallJoinedAsync(RepoOp op, object? args, CancellationToken cancellationToken)
    {
        var (id, pending, lane) = Register(null);
        var done = false;
        try
        {
            await lane.SendAsync(id, FrameKind.Request, (ushort)op, Json(args), default, cancellationToken).ConfigureAwait(false);
            await lane.SendAsync(id, FrameKind.Credit, (ushort)op, Json(StreamCredit), default, cancellationToken).ConfigureAwait(false);
            using var joined = new MemoryStream();
            while (true)
            {
                using var frame = await NextAsync(pending.Frames.Reader, cancellationToken).ConfigureAwait(false);
                if (frame.Kind == FrameKind.Item)
                {
                    joined.Write(frame.Data.Span);
                    await lane.SendAsync(id, FrameKind.Credit, (ushort)op, Json(1), default, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                done = true;
                Throw(frame, op);
                joined.Write(frame.Data.Span);
                return joined.ToArray();
            }
        }
        finally
        {
            // Left early (cancelled): the host stops sending and drops what is still on the way.
            if (!done && Connected)
            {
                await CancelAsync(lane, id, op).ConfigureAwait(false);
            }

            if (_pending.TryRemove(id, out var left))
            {
                while (left.Frames.Reader.TryRead(out var frame))
                {
                    frame.Dispose();
                }
            }
        }
    }

    public static T Read<T>(ReceivedFrame frame) =>
        JsonSerializer.Deserialize<T>(frame.Json.Span, RemoteJson.Options) ?? throw new InvalidDataException("A repository answer is empty.");

    public static ReadOnlyMemory<byte> Json(object? value) =>
        value is null ? ReadOnlyMemory<byte>.Empty : JsonSerializer.SerializeToUtf8Bytes(value, value.GetType(), RemoteJson.Options);

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        foreach (var lane in _lanes)
        {
            await lane.DisposeAsync().ConfigureAwait(false);
        }

        try
        {
            await Task.WhenAll(_receivers).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Ended.
        }

        Fail(new IOException($"The repository connection to {Name} was closed."));
        _stop.Dispose();
    }

    private (long Id, Pending Pending, RepositoryLane Lane) Register(IProgress<string>? progress)
    {
        if (_lost is { } lost)
        {
            throw new IOException($"The repository connection to {Name} is lost: {lost.Message}", lost);
        }

        var id = Interlocked.Increment(ref _nextId);
        var pending = new Pending(Channel.CreateUnbounded<ReceivedFrame>(new UnboundedChannelOptions { SingleReader = true }), progress);
        _pending[id] = pending;
        var lane = _lanes[(int)((uint)Interlocked.Increment(ref _nextLane) % (uint)_lanes.Length)];
        return (id, pending, lane);
    }

    private async Task ReceiveAsync(RepositoryLane lane)
    {
        try
        {
            while (await lane.ReceiveAsync(_stop.Token).ConfigureAwait(false) is { } frame)
            {
                if (!_pending.TryGetValue(frame.Id, out var pending))
                {
                    frame.Dispose(); // an answer to a call that gave up
                    continue;
                }

                if (frame.Kind == FrameKind.Progress)
                {
                    using (frame)
                    {
                        pending.Progress?.Report(System.Text.Encoding.UTF8.GetString(frame.Json.Span));
                    }

                    continue;
                }

                if (!pending.Frames.Writer.TryWrite(frame))
                {
                    frame.Dispose();
                }
            }

            Fail(new IOException($"{Name} closed a repository lane."));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Fail(_stop.IsCancellationRequested ? new IOException($"The repository connection to {Name} was closed.") : ex);
        }
    }

    private void Fail(Exception reason)
    {
        Interlocked.CompareExchange(ref _lost, reason, null);
        foreach (var (_, pending) in _pending)
        {
            pending.Frames.Writer.TryComplete(new IOException($"The repository connection to {Name} is lost: {_lost!.Message}", _lost));
        }
    }

    private static async Task<ReceivedFrame> NextAsync(ChannelReader<ReceivedFrame> reader, CancellationToken cancellationToken)
    {
        try
        {
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException ex) when (ex.InnerException is IOException io)
        {
            throw io;
        }
    }

    private static async Task<ReceivedFrame> ReplyAsync(ChannelReader<ReceivedFrame> reader, RepoOp op, CancellationToken cancellationToken)
    {
        var frame = await NextAsync(reader, cancellationToken).ConfigureAwait(false);
        if (frame.Kind == FrameKind.Reply)
        {
            return frame;
        }

        using (frame)
        {
            Throw(frame, op);
            throw new InvalidDataException($"Repository operation {op}: unexpected answer {frame.Kind}.");
        }
    }

    /// <summary>An error frame as the exception the host threw (the kinds callers handle), else <see cref="RemoteRepositoryException"/>.</summary>
    private static void Throw(ReceivedFrame frame, RepoOp op)
    {
        if (frame.Kind is FrameKind.Reply)
        {
            return;
        }

        if (frame.Kind != FrameKind.Error)
        {
            throw new InvalidDataException($"Repository operation {op}: unexpected answer {frame.Kind}.");
        }

        var error = JsonSerializer.Deserialize<RemoteError>(frame.Json.Span, RemoteJson.Options) ?? new RemoteError("IOException", $"{op} failed.");
        throw RemoteJson.ToException(error);
    }

    private async Task CancelAsync(RepositoryLane lane, long id, RepoOp op)
    {
        try
        {
            await lane.SendAsync(id, FrameKind.Cancel, (ushort)op, default, default, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The connection is gone; the host drops the operation with it.
        }
    }

    private sealed record Pending(Channel<ReceivedFrame> Frames, IProgress<string>? Progress);
}
