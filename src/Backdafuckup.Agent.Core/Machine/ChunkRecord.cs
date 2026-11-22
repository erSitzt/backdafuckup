using System;
using ZstdSharp;

namespace Backdafuckup.Agent.Core.Machine;

/// <summary>
/// A chunk as the repository stores it (<c>BDCK</c> record, version 1): a 16-byte header (magic, version, codec, flags,
/// raw length and payload length, big-endian) and the zstd-compressed payload, or the raw bytes when compression does not
/// help. The server decodes it and checks its hash before keeping it as it is.
/// </summary>
public sealed class ChunkRecord : IDisposable
{
    public const int HeaderSize = 16;

    private readonly Compressor _compressor;

    public ChunkRecord(int level)
    {
        _compressor = new Compressor(level);
    }

    public static int MaxLength(int chunkSize) => HeaderSize + Math.Max(Compressor.GetCompressBound(chunkSize), chunkSize);

    /// <summary>Encodes <paramref name="length"/> bytes of <paramref name="data"/> into <paramref name="output"/>; returns the record's length.</summary>
    public int Encode(byte[] data, int length, byte[] output)
    {
        var compressed = _compressor.Wrap(new ReadOnlySpan<byte>(data, 0, length), new Span<byte>(output, HeaderSize, output.Length - HeaderSize));
        byte codec = 1;
        var payload = compressed;
        if (compressed >= length)
        {
            Buffer.BlockCopy(data, 0, output, HeaderSize, length);
            codec = 0;
            payload = length;
        }

        output[0] = (byte)'B';
        output[1] = (byte)'D';
        output[2] = (byte)'C';
        output[3] = (byte)'K';
        output[4] = 1;
        output[5] = codec;
        output[6] = 0;
        output[7] = 0;
        WriteBigEndian(output, 8, (uint)length);
        WriteBigEndian(output, 12, (uint)payload);
        return HeaderSize + payload;
    }

    private static void WriteBigEndian(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    public void Dispose() => _compressor.Dispose();
}
