using System.Buffers.Binary;
using System.Text;
using Backdafuckup.Core.Repository;

namespace Backdafuckup.Storage.Remote;

/// <summary>
/// A computer's agent sending the chunks of its backup straight to the proxy that holds the repository (spec
/// 2026-12-03-1937), on that proxy's data port: after the preamble (<see cref="ProxyDataPreamble"/>, magic
/// <c>BDFUAGU1</c>) it sends the chunk records the server asked it for, and the proxy stores each into the restore point
/// the server lent with the token, after checking it against its id. Nothing else is possible on such a connection.
/// <para>Frames (little-endian):</para>
/// <list type="bullet">
/// <item>agent to proxy: sequence (4), chunk id (32), record length (4), the chunk's <c>BDCK</c> record;</item>
/// <item>proxy to agent: sequence (4), status (1, <see cref="Status"/>), stored bytes (8), reason length (2), reason (UTF-8).</item>
/// </list>
/// The proxy answers each frame once, in any order. A refusal ends the connection. When the agent has nothing more it
/// sends a header with record length 0; the proxy then answers what is left and closes.
/// </summary>
public static class AgentUpload
{
    /// <summary>Sequence, chunk id and record length.</summary>
    public const int HeaderLength = 4 + ChunkId.Size + 4;

    /// <summary>The largest record taken (a chunk of 16 MiB stored raw, and its header).</summary>
    public const int MaxRecordLength = (16 << 20) + 1024;

    /// <summary>Sequence, status, stored bytes and reason length.</summary>
    public const int AnswerHeaderLength = 4 + 1 + 8 + 2;

    /// <summary>What became of a record.</summary>
    public enum Status : byte
    {
        /// <summary>Stored now.</summary>
        Stored = 0,

        /// <summary>The repository held the chunk already (deduplicated).</summary>
        Present = 1,

        /// <summary>Refused (its reason says why); the connection ends.</summary>
        Refused = 2,
    }

    /// <summary>A frame's header.</summary>
    public readonly record struct Frame(uint Sequence, ChunkId Id, int Length);

    /// <summary>The proxy's answer to one frame.</summary>
    public readonly record struct Answer(uint Sequence, Status Status, long StoredBytes, string? Reason);

    /// <summary>The next frame's header; null when the agent said it has nothing more (or closed between frames).</summary>
    public static async Task<Frame?> ReadFrameAsync(Stream stream, byte[] header, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(header);
        var read = await stream.ReadAtLeastAsync(header.AsMemory(0, HeaderLength), HeaderLength, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
        if (read == 0)
        {
            return null;
        }

        if (read < HeaderLength)
        {
            throw new EndOfStreamException("The upload ended inside a frame.");
        }

        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4 + ChunkId.Size));
        if (length == 0)
        {
            return null;
        }

        if (length is < 0 or > MaxRecordLength)
        {
            throw new InvalidDataException($"A frame announces a record of {length} bytes; at most {MaxRecordLength} are taken.");
        }

        return new Frame(BinaryPrimitives.ReadUInt32LittleEndian(header), ChunkId.FromBytes(header.AsSpan(4, ChunkId.Size)), length);
    }

    /// <summary>Sends one record (the agent's side; tests and other callers in .NET use this).</summary>
    public static async Task WriteFrameAsync(Stream stream, uint sequence, ChunkId id, ReadOnlyMemory<byte> record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var header = new byte[HeaderLength];
        BinaryPrimitives.WriteUInt32LittleEndian(header, sequence);
        id.WriteTo(header.AsSpan(4, ChunkId.Size));
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4 + ChunkId.Size), record.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(record, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Says that no more records follow.</summary>
    public static async Task WriteEndAsync(Stream stream, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        await stream.WriteAsync(new byte[HeaderLength], cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task WriteAnswerAsync(Stream stream, Answer answer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var reason = Encoding.UTF8.GetBytes(answer.Reason is { Length: > 2000 } text ? text[..2000] : answer.Reason ?? string.Empty);
        var buffer = new byte[AnswerHeaderLength + reason.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, answer.Sequence);
        buffer[4] = (byte)answer.Status;
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(5), answer.StoredBytes);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(13), checked((ushort)reason.Length));
        reason.CopyTo(buffer, AnswerHeaderLength);
        await stream.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The next answer; null when the proxy has closed between answers.</summary>
    public static async Task<Answer?> ReadAnswerAsync(Stream stream, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var head = new byte[AnswerHeaderLength];
        var read = await stream.ReadAtLeastAsync(head, AnswerHeaderLength, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
        if (read == 0)
        {
            return null;
        }

        if (read < AnswerHeaderLength)
        {
            throw new EndOfStreamException("The proxy's answer ended early.");
        }

        var reason = new byte[BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(13))];
        await stream.ReadExactlyAsync(reason, cancellationToken).ConfigureAwait(false);
        return new Answer(BinaryPrimitives.ReadUInt32LittleEndian(head), (Status)head[4], BinaryPrimitives.ReadInt64LittleEndian(head.AsSpan(5)),
            reason.Length == 0 ? null : Encoding.UTF8.GetString(reason));
    }
}
