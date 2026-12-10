using System.Buffers;
using System.Buffers.Binary;
using System.Net.WebSockets;
using Backdafuckup.Core.Repository;

namespace Backdafuckup.Storage.Remote;

/// <summary>What a frame on a repository lane is (spec 2026-11-24-1246).</summary>
public enum FrameKind : byte
{
    /// <summary>Caller → host: starts an operation.</summary>
    Request = 1,

    /// <summary>Host → caller: the operation's answer (its last frame).</summary>
    Reply = 2,

    /// <summary>Host → caller: the operation failed (<see cref="RemoteError"/> as JSON); its last frame.</summary>
    Error = 3,

    /// <summary>Host → caller: one item of a streamed answer (each needs a credit).</summary>
    Item = 4,

    /// <summary>Host → caller: a progress line of a long operation.</summary>
    Progress = 5,

    /// <summary>Caller → host: the host may send this many more items (count in the JSON part as a number).</summary>
    Credit = 6,

    /// <summary>Caller → host: stop the operation.</summary>
    Cancel = 7,

    /// <summary>Caller → host: a piece of the operation's upload (its data part).</summary>
    Upload = 8,

    /// <summary>Caller → host: the upload is complete.</summary>
    UploadEnd = 9,
}

/// <summary>Byte 11 of a frame's header. Before 2026-12-07 it was always 0 and never read, so older sides ignore it.</summary>
[Flags]
public enum FrameFlags : byte
{
    None = 0,

    /// <summary>
    /// The sender takes frames larger than <see cref="RepositoryLane.MaxFrame"/>, up to <see cref="RepositoryLane.MaxLargeFrame"/>:
    /// a lane sends such a frame only to a side that announced this (an older side would drop the connection).
    /// </summary>
    TakesLargeFrames = 1,
}

/// <summary>A failed operation, as the host reports it: the exception's kind (to throw the same on the caller's side) and message.</summary>
public sealed record RemoteError(string Type, string Message)
{
    /// <summary>The restore point or SQL backup a "pinned" error is about.</summary>
    public Guid? Id { get; init; }

    /// <summary>The chunk a "corrupt" or "missing" error is about.</summary>
    public string? Chunk { get; init; }

    /// <summary>Until when an "immutable" error's object is kept, and what it is.</summary>
    public DateTimeOffset? Until { get; init; }

    public string? What { get; init; }

    /// <summary>Where the repository is that a "key required" or "key mismatch" error is about.</summary>
    public string? Location { get; init; }

    /// <summary>The key a "key required" error asks for (fingerprint and derivation; a "key mismatch" names only the fingerprint).</summary>
    public RepositoryEncryption? Encryption { get; init; }
}

/// <summary>
/// One received frame. Its buffer is rented: dispose it once <see cref="Json"/> and <see cref="Data"/> are consumed.
/// </summary>
public sealed class ReceivedFrame : IDisposable
{
    private byte[]? _buffer;

    internal ReceivedFrame(byte[] buffer, int length)
    {
        _buffer = buffer;
        Id = BinaryPrimitives.ReadInt64LittleEndian(buffer);
        Kind = (FrameKind)buffer[8];
        Op = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(9));
        var jsonLength = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(12));
        if (jsonLength < 0 || RepositoryLane.HeaderSize + jsonLength > length)
        {
            throw new InvalidDataException($"A repository frame names {jsonLength} bytes of JSON, but has {length - RepositoryLane.HeaderSize}.");
        }

        Json = buffer.AsMemory(RepositoryLane.HeaderSize, jsonLength);
        Data = buffer.AsMemory(RepositoryLane.HeaderSize + jsonLength, length - RepositoryLane.HeaderSize - jsonLength);
    }

    public long Id { get; }

    public FrameKind Kind { get; }

    public ushort Op { get; }

    public ReadOnlyMemory<byte> Json { get; }

    public ReadOnlyMemory<byte> Data { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _buffer, null) is { } buffer)
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}

/// <summary>
/// One WebSocket of a repository connection. A frame is one binary message: a 16-byte header (request id, kind,
/// operation, flags, length of the JSON part), the JSON part (arguments or answer), then the data part (chunk records,
/// index files) sent as a second fragment, so it is not copied. Sends are serialized per lane; frames are received into
/// rented buffers.
/// </summary>
/// <param name="takesLargeFrames">
/// Whether this side takes and announces frames above <see cref="MaxFrame"/>; false behaves as a side from before them
/// (for tests of mixed versions).
/// </param>
public sealed class RepositoryLane(WebSocket socket, bool takesLargeFrames = true) : IAsyncDisposable
{
    public const int HeaderSize = 16;

    /// <summary>
    /// The largest frame every side takes: a chunk record of the largest chunk size (16 MiB) with room for its header and
    /// arguments.
    /// </summary>
    public const int MaxFrame = 17 << 20;

    /// <summary>
    /// The largest frame between sides that announced <see cref="FrameFlags.TakesLargeFrames"/>: data that travels whole,
    /// such as the index files of a restore point (32 bytes per chunk; 17 MiB are passed at about 540 GB of disks with
    /// 1 MiB chunks).
    /// </summary>
    public const int MaxLargeFrame = 1 << 30;

    private readonly SemaphoreSlim _send = new(1, 1);
    private Announcements _peer = new();

    public WebSocketState State => socket.State;

    /// <summary>The other side announced that it takes frames above <see cref="MaxFrame"/> (on this lane or another of its connection).</summary>
    public bool PeerTakesLargeFrames => _peer.TakesLargeFrames;

    /// <summary>
    /// Lets the lanes of one connection share what the other side announced, so a lane that has received nothing yet
    /// knows it from another. Call before the lanes are used.
    /// </summary>
    public static void ShareAnnouncements(IReadOnlyList<RepositoryLane> lanes)
    {
        ArgumentNullException.ThrowIfNull(lanes);
        if (lanes.Count == 0)
        {
            return;
        }

        var shared = lanes[0]._peer;
        foreach (var lane in lanes)
        {
            shared.TakesLargeFrames |= lane._peer.TakesLargeFrames;
            lane._peer = shared;
        }
    }

    public async Task SendAsync(long id, FrameKind kind, ushort op, ReadOnlyMemory<byte> json, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        var length = (long)HeaderSize + json.Length + data.Length;
        if (length > MaxFrame && !(takesLargeFrames && _peer.TakesLargeFrames))
        {
            throw new InvalidDataException(
                $"A repository frame of {length} bytes exceeds the limit of {MaxFrame}: the other side has not announced larger frames (an agent from before 2026-12-07 takes none; update it).");
        }

        if (length > MaxLargeFrame)
        {
            throw new InvalidDataException($"A repository frame of {length} bytes exceeds the limit of {MaxLargeFrame}.");
        }

        var head = ArrayPool<byte>.Shared.Rent(HeaderSize + json.Length);
        try
        {
            BinaryPrimitives.WriteInt64LittleEndian(head, id);
            head[8] = (byte)kind;
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(9), op);
            head[11] = (byte)(takesLargeFrames ? FrameFlags.TakesLargeFrames : FrameFlags.None);
            BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(12), json.Length);
            json.CopyTo(head.AsMemory(HeaderSize));
            await _send.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // Cancellation ends only the wait for the lane: a frame once started is sent whole. A cancelled WebSocket
                // send aborts the socket, and with it every other request on this connection (other sessions using the
                // same proxy); a cancelled request is withdrawn with a cancel frame instead.
                await socket.SendAsync(head.AsMemory(0, HeaderSize + json.Length), WebSocketMessageType.Binary, data.IsEmpty, CancellationToken.None).ConfigureAwait(false);
                if (!data.IsEmpty)
                {
                    await socket.SendAsync(data, WebSocketMessageType.Binary, true, CancellationToken.None).ConfigureAwait(false);
                }
            }
            finally
            {
                _send.Release();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(head);
        }
    }

    /// <summary>The next frame, or null when the other side closed the lane.</summary>
    public async Task<ReceivedFrame?> ReceiveAsync(CancellationToken cancellationToken)
    {
        var limit = takesLargeFrames ? MaxLargeFrame : MaxFrame;
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        var length = 0;
        try
        {
            while (true)
            {
                if (length == buffer.Length)
                {
                    if (buffer.Length >= limit)
                    {
                        throw new InvalidDataException($"A repository frame exceeds the limit of {limit} bytes.");
                    }

                    var larger = ArrayPool<byte>.Shared.Rent((int)Math.Min(limit, buffer.Length * 2L));
                    buffer.AsSpan(0, length).CopyTo(larger);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = larger;
                }

                var result = await socket.ReceiveAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                    return null;
                }

                length += result.Count;
                if (result.EndOfMessage)
                {
                    break;
                }
            }

            if (length < HeaderSize)
            {
                throw new InvalidDataException($"A repository frame of {length} bytes is shorter than its header.");
            }

            if (takesLargeFrames && ((FrameFlags)buffer[11] & FrameFlags.TakesLargeFrames) != 0)
            {
                _peer.TakesLargeFrames = true;
            }

            return new ReceivedFrame(buffer, length);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(buffer);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (socket.State == WebSocketState.Open)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException or IOException)
        {
            // Already gone.
        }

        socket.Dispose();
        _send.Dispose();
    }
}

/// <summary>What the other side of a connection announced in its frames' flags.</summary>
internal sealed class Announcements
{
    private volatile bool _takesLargeFrames;

    public bool TakesLargeFrames
    {
        get => _takesLargeFrames;
        set => _takesLargeFrames = value;
    }
}
