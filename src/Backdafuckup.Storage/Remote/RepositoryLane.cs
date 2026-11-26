using System.Buffers;
using System.Buffers.Binary;
using System.Net.WebSockets;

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

/// <summary>A failed operation, as the host reports it: the exception's kind (to throw the same on the caller's side) and message.</summary>
public sealed record RemoteError(string Type, string Message)
{
    /// <summary>The restore point or SQL backup a "pinned" error is about.</summary>
    public Guid? Id { get; init; }

    /// <summary>The chunk a "corrupt" or "missing" error is about.</summary>
    public string? Chunk { get; init; }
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
/// operation, length of the JSON part), the JSON part (arguments or answer), then the data part (chunk records, index
/// files) sent as a second fragment, so it is not copied. Sends are serialized per lane; frames are received into
/// rented buffers.
/// </summary>
public sealed class RepositoryLane(WebSocket socket) : IAsyncDisposable
{
    public const int HeaderSize = 16;

    /// <summary>The largest frame: a chunk record of the largest chunk size (16 MiB) with room for its header and arguments.</summary>
    public const int MaxFrame = 17 << 20;

    private readonly SemaphoreSlim _send = new(1, 1);

    public WebSocketState State => socket.State;

    public async Task SendAsync(long id, FrameKind kind, ushort op, ReadOnlyMemory<byte> json, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        if (HeaderSize + json.Length + data.Length > MaxFrame)
        {
            throw new InvalidDataException($"A repository frame of {HeaderSize + json.Length + data.Length} bytes exceeds the limit of {MaxFrame}.");
        }

        var head = ArrayPool<byte>.Shared.Rent(HeaderSize + json.Length);
        try
        {
            BinaryPrimitives.WriteInt64LittleEndian(head, id);
            head[8] = (byte)kind;
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(9), op);
            head[11] = 0;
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
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        var length = 0;
        try
        {
            while (true)
            {
                if (length == buffer.Length)
                {
                    if (buffer.Length >= MaxFrame)
                    {
                        throw new InvalidDataException($"A repository frame exceeds the limit of {MaxFrame} bytes.");
                    }

                    var larger = ArrayPool<byte>.Shared.Rent(Math.Min(MaxFrame, buffer.Length * 2));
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
