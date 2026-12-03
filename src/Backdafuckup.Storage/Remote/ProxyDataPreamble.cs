using System.Buffers.Binary;
using System.Text;

namespace Backdafuckup.Storage.Remote;

/// <summary>
/// The first bytes on a repository host's data port (proxy to proxy, spec 2026-11-24-1246, stage 5), inside TLS and
/// before the lane's WebSocket frames: which connection the lane belongs to, its index and count, and the token the
/// server issued. The host answers with a status byte and, when it refuses, why. A computer's agent that uploads chunk
/// records (spec 2026-12-03-1937, <see cref="AgentUpload"/>) says the same with its own magic: 8 bytes magic, 16 bytes
/// connection, lane, lane count, token length (2, big-endian), the token (ASCII).
/// </summary>
public static class ProxyDataPreamble
{
    private static readonly byte[] Magic = "BDFUP2P1"u8.ToArray();
    private static readonly byte[] AgentMagic = "BDFUAGU1"u8.ToArray();

    /// <summary>What a lane says first; <paramref name="AgentUpload"/>: an agent's upload (<see cref="AgentUpload"/>), not a lane.</summary>
    public sealed record Hello(Guid Connection, int Lane, int Lanes, string Token, bool AgentUpload = false);

    public static async Task WriteHelloAsync(Stream stream, Hello hello, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(hello);
        var token = Encoding.ASCII.GetBytes(hello.Token);
        var buffer = new byte[Magic.Length + 16 + 2 + 2 + token.Length];
        (hello.AgentUpload ? AgentMagic : Magic).CopyTo(buffer, 0);
        hello.Connection.TryWriteBytes(buffer.AsSpan(8, 16));
        buffer[24] = checked((byte)hello.Lane);
        buffer[25] = checked((byte)hello.Lanes);
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(26), checked((ushort)token.Length));
        token.CopyTo(buffer, 28);
        await stream.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<Hello> ReadHelloAsync(Stream stream, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var head = new byte[28];
        await stream.ReadExactlyAsync(head, cancellationToken).ConfigureAwait(false);
        var agent = head.AsSpan(0, 8).SequenceEqual(AgentMagic);
        if (!agent && !head.AsSpan(0, 8).SequenceEqual(Magic))
        {
            throw new InvalidDataException("This is no backdafuckup data port connection.");
        }

        var length = BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(26));
        if (length is 0 or > 512 || head[25] is 0 or > 16 || head[24] >= head[25])
        {
            throw new InvalidDataException("The connection's first bytes are malformed.");
        }

        var token = new byte[length];
        await stream.ReadExactlyAsync(token, cancellationToken).ConfigureAwait(false);
        return new Hello(new Guid(head.AsSpan(8, 16)), head[24], head[25], Encoding.ASCII.GetString(token), agent);
    }

    /// <summary>The host's answer: null accepted, otherwise why not.</summary>
    public static async Task WriteAnswerAsync(Stream stream, string? refusal, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var reason = Encoding.UTF8.GetBytes(refusal ?? string.Empty);
        var buffer = new byte[3 + reason.Length];
        buffer[0] = refusal is null ? (byte)0 : (byte)1;
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(1), checked((ushort)reason.Length));
        reason.CopyTo(buffer, 3);
        await stream.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<string?> ReadAnswerAsync(Stream stream, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var head = new byte[3];
        await stream.ReadExactlyAsync(head, cancellationToken).ConfigureAwait(false);
        var reason = new byte[BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(1))];
        await stream.ReadExactlyAsync(reason, cancellationToken).ConfigureAwait(false);
        return head[0] == 0 ? null : Encoding.UTF8.GetString(reason);
    }
}
