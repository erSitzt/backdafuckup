using System.Globalization;
using System.Text;

namespace Backdafuckup.Server.Proxies;

/// <summary>
/// Reads one file out of a tar stream, front to back: POSIX ustar and GNU entries, GNU long names, and GNU sparse files
/// in the old format (type 'S', as the Debian cloud images pack <c>disk.raw</c>), whose holes come out as zeros. PAX
/// sparse files are refused; the image is pinned, so its format is known.
/// </summary>
internal static class TarFileReader
{
    private const int Block = 512;

    /// <summary>The file <paramref name="name"/>: its full length and a stream of its content (the tar stream stays owned by the caller).</summary>
    public static async Task<(long Length, Stream Content)> OpenAsync(Stream tar, string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tar);
        var header = new byte[Block];
        string? longName = null;
        while (true)
        {
            if (!await ReadBlockAsync(tar, header, cancellationToken).ConfigureAwait(false) || header.All(b => b == 0))
            {
                throw new FileNotFoundException($"The archive has no file {name}.");
            }

            CheckSum(header);
            var type = (char)header[156];
            var size = Number(header, 124, 12);
            var gnu = Encoding.ASCII.GetString(header, 257, 8) == "ustar  \0";
            var entryName = longName ?? EntryName(header, gnu);
            longName = null;
            switch (type)
            {
                case 'L':
                    longName = Encoding.UTF8.GetString(await ReadDataAsync(tar, size, cancellationToken).ConfigureAwait(false)).TrimEnd('\0');
                    continue;
                case 'x':
                    var pax = Encoding.UTF8.GetString(await ReadDataAsync(tar, size, cancellationToken).ConfigureAwait(false));
                    if (pax.Contains("GNU.sparse", StringComparison.Ordinal))
                    {
                        throw new NotSupportedException("The archive holds a sparse file in the PAX format, which the server does not read.");
                    }

                    longName = Pax(pax, "path");
                    continue;
                case '0' or '\0' or 'S' when !string.Equals(Strip(entryName), name, StringComparison.Ordinal):
                    if (type == 'S')
                    {
                        await SparseMapAsync(tar, header, cancellationToken).ConfigureAwait(false);
                    }

                    await SkipAsync(tar, Padded(size), cancellationToken).ConfigureAwait(false);
                    continue;
                case '0' or '\0':
                    return (size, new Window(tar, [(0, size)], size, size));
                case 'S':
                    var map = await SparseMapAsync(tar, header, cancellationToken).ConfigureAwait(false);
                    var real = Number(header, 483, 12);
                    if (map.Sum(m => m.Length) != size || map.Any(m => m.Offset < 0 || m.Length < 0 || m.Offset + m.Length > real))
                    {
                        throw new InvalidDataException($"The sparse map of {name} in the archive does not fit its sizes.");
                    }

                    return (real, new Window(tar, map, real, size));
                default:
                    await SkipAsync(tar, Padded(size), cancellationToken).ConfigureAwait(false);
                    continue;
            }
        }
    }

    private static string Strip(string entryName) => entryName.StartsWith("./", StringComparison.Ordinal) ? entryName[2..] : entryName;

    private static string EntryName(byte[] header, bool gnu)
    {
        var name = Text(header, 0, 100);
        var prefix = gnu ? string.Empty : Text(header, 345, 155);
        return prefix.Length > 0 ? prefix + "/" + name : name;
    }

    private static string? Pax(string records, string key)
    {
        foreach (var line in records.Split('\n'))
        {
            var space = line.IndexOf(' ', StringComparison.Ordinal);
            if (space > 0 && line[(space + 1)..] is var record && record.StartsWith(key + "=", StringComparison.Ordinal))
            {
                return record[(key.Length + 1)..];
            }
        }

        return null;
    }

    /// <summary>The map of an old-style GNU sparse entry: four places in the header, 21 in each extension block.</summary>
    private static async Task<List<(long Offset, long Length)>> SparseMapAsync(Stream tar, byte[] header, CancellationToken cancellationToken)
    {
        var map = new List<(long Offset, long Length)>();
        Add(map, header, 386, 4);
        var extended = header[482] != 0;
        var block = new byte[Block];
        while (extended)
        {
            if (!await ReadBlockAsync(tar, block, cancellationToken).ConfigureAwait(false))
            {
                throw new EndOfStreamException("The archive ends inside a sparse map.");
            }

            Add(map, block, 0, 21);
            extended = block[504] != 0;
        }

        return map;
    }

    private static void Add(List<(long Offset, long Length)> map, byte[] block, int start, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var at = start + (i * 24);
            if (block[at] == 0)
            {
                break;
            }

            map.Add((Number(block, at, 12), Number(block, at + 12, 12)));
        }
    }

    /// <summary>A numeric field: octal text, or big-endian binary when the first byte's top bit is set (GNU, large values).</summary>
    internal static long Number(byte[] block, int offset, int length)
    {
        if ((block[offset] & 0x80) != 0)
        {
            long value = block[offset] & 0x7F;
            for (var i = 1; i < length; i++)
            {
                value = checked((value << 8) | block[offset + i]);
            }

            return value;
        }

        var text = Encoding.ASCII.GetString(block, offset, length).Trim(' ', '\0');
        return text.Length == 0 ? 0 : Convert.ToInt64(text, 8);
    }

    private static void CheckSum(byte[] header)
    {
        var expected = Number(header, 148, 8);
        long sum = 0;
        for (var i = 0; i < Block; i++)
        {
            sum += i is >= 148 and < 156 ? (byte)' ' : header[i];
        }

        if (sum != expected)
        {
            throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture, $"A tar header has checksum {expected}, but its bytes sum to {sum}: the archive is damaged."));
        }
    }

    private static string Text(byte[] block, int offset, int length)
    {
        var end = Array.IndexOf(block, (byte)0, offset, length);
        return Encoding.UTF8.GetString(block, offset, (end < 0 ? offset + length : end) - offset);
    }

    private static long Padded(long size) => (size + Block - 1) / Block * Block;

    private static async Task<bool> ReadBlockAsync(Stream tar, byte[] block, CancellationToken cancellationToken) =>
        await tar.ReadAtLeastAsync(block, Block, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false) == Block;

    private static async Task<byte[]> ReadDataAsync(Stream tar, long size, CancellationToken cancellationToken)
    {
        if (size > 1 << 20)
        {
            throw new InvalidDataException("A tar header entry is larger than 1 MiB.");
        }

        var data = new byte[Padded(size)];
        await tar.ReadExactlyAsync(data, cancellationToken).ConfigureAwait(false);
        return data[..(int)size];
    }

    private static async Task SkipAsync(Stream tar, long count, CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        while (count > 0)
        {
            var read = await tar.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException("The archive ends inside an entry.");
            }

            count -= read;
        }
    }

    /// <summary>The file's content: the stored pieces at their offsets, zeros in between and up to its full length.</summary>
    private sealed class Window(Stream tar, IReadOnlyList<(long Offset, long Length)> map, long length, long stored) : Stream
    {
        private long _position;
        private long _consumed;
        private int _index;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => length;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var (inData, count) = Next(buffer.Length);
            if (count == 0)
            {
                return 0;
            }

            if (!inData)
            {
                buffer[..count].Clear();
                _position += count;
                return count;
            }

            var read = tar.Read(buffer[..count]);
            return Advance(read);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var (inData, count) = Next(buffer.Length);
            if (count == 0)
            {
                return 0;
            }

            if (!inData)
            {
                buffer.Span[..count].Clear();
                _position += count;
                return count;
            }

            var read = await tar.ReadAsync(buffer[..count], cancellationToken).ConfigureAwait(false);
            return Advance(read);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        /// <summary>Whether the next bytes are stored data or a hole, and how many fit.</summary>
        private (bool InData, int Count) Next(int wanted)
        {
            if (_position >= length || wanted == 0)
            {
                return (false, 0);
            }

            while (_index < map.Count && map[_index].Offset + map[_index].Length <= _position)
            {
                _index++;
            }

            if (_index < map.Count && _position >= map[_index].Offset)
            {
                return (true, (int)Math.Min(wanted, map[_index].Offset + map[_index].Length - _position));
            }

            var next = _index < map.Count ? map[_index].Offset : length;
            return (false, (int)Math.Min(wanted, next - _position));
        }

        private int Advance(int read)
        {
            if (read == 0)
            {
                throw new EndOfStreamException(string.Create(CultureInfo.InvariantCulture, $"The archive ends after {_consumed} of the file's {stored} stored bytes."));
            }

            _position += read;
            _consumed += read;
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
