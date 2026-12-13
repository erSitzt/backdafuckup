using System.Buffers.Binary;

namespace Backdafuckup.Vhdx;

/// <summary>
/// The writes a non-empty log still owes the file, replayed in memory ([MS-VHDX] 2.3.3: a file opened read-only is read
/// as if the log had been replayed). Applied in order to every read of the file, so later writes win.
/// </summary>
public sealed class VhdxLogOverlay
{
    public static readonly VhdxLogOverlay Empty = new([], 0, 0);

    private readonly IReadOnlyList<(long Offset, long Length, byte[]? Data)> _writes;

    internal VhdxLogOverlay(IReadOnlyList<(long Offset, long Length, byte[]? Data)> writes, long minimumLength, ulong headSequence)
    {
        _writes = writes;
        MinimumLength = minimumLength;
        HeadSequence = headSequence;
    }

    /// <summary>Whether there is anything to apply.</summary>
    public bool IsEmpty => _writes.Count == 0 && MinimumLength == 0;

    /// <summary>How many sector writes and zeroed ranges the active sequence holds.</summary>
    public int Count => _writes.Count;

    /// <summary>The size the file has after the replay at least (the head entry's LastFileOffset).</summary>
    public long MinimumLength { get; }

    /// <summary>The sequence number of the replayed head entry (0: nothing replayed).</summary>
    public ulong HeadSequence { get; }

    /// <summary>Patches the bytes read at <paramref name="offset"/> with the replayed writes.</summary>
    public void Apply(long offset, Span<byte> data)
    {
        foreach (var (writeOffset, length, bytes) in _writes)
        {
            var start = Math.Max(offset, writeOffset);
            var end = Math.Min(offset + data.Length, writeOffset + length);
            if (start >= end)
            {
                continue;
            }

            var target = data.Slice((int)(start - offset), (int)(end - start));
            if (bytes is null)
            {
                target.Clear();
            }
            else
            {
                bytes.AsSpan((int)(start - writeOffset), (int)(end - start)).CopyTo(target);
            }
        }
    }
}

/// <summary>Finds the active log sequence of a VHDX file and turns it into a <see cref="VhdxLogOverlay"/> ([MS-VHDX] 2.3).</summary>
public static class VhdxLog
{
    /// <summary>The largest log this reader replays (Windows makes 1 MB logs).</summary>
    public const long MaxLogLength = 256 * VhdxFormat.Mb;

    private sealed record Entry(long Start, uint Length, uint Tail, ulong Sequence, long FlushedFileOffset, long LastFileOffset, byte[] Bytes, int DescriptorCount);

    public static async Task<VhdxLogOverlay> ReplayAsync(IVhdxSource file, VhdxHeader header, CancellationToken cancellationToken)
    {
        if (header.LogGuid == Guid.Empty)
        {
            return VhdxLogOverlay.Empty;
        }

        if (header.LogVersion != 0)
        {
            throw new VhdxFormatException($"{file.Name}: the log has version {header.LogVersion}, and it is not empty; only version 0 is known.");
        }

        if (header.LogLength == 0 || header.LogLength % VhdxFormat.Mb != 0 || header.LogLength > MaxLogLength || header.LogOffset < VhdxFormat.Mb || header.LogOffset % VhdxFormat.Mb != 0)
        {
            throw new VhdxFormatException($"{file.Name}: the log is at {header.LogOffset} with {header.LogLength} bytes, which is not a valid place.");
        }

        var log = new byte[header.LogLength];
        await file.ReadAsync(header.LogOffset, log, cancellationToken).ConfigureAwait(false);
        var active = FindActiveSequence(log, header.LogGuid);
        if (active.Count == 0)
        {
            throw new VhdxFormatException($"{file.Name}: the log is not empty (log GUID {header.LogGuid}) but holds no valid sequence of entries; the file is damaged.");
        }

        var head = active[^1];
        if (file.Length < head.FlushedFileOffset)
        {
            throw new VhdxFormatException($"{file.Name}: the file has {file.Length} bytes, but the log says it had at least {head.FlushedFileOffset}; it was cut off.");
        }

        var writes = new List<(long, long, byte[]?)>();
        foreach (var entry in active)
        {
            var dataSector = DescriptorSectors(entry.DescriptorCount);
            for (var i = 0; i < entry.DescriptorCount; i++)
            {
                var d = entry.Bytes.AsSpan(DescriptorOffset(i), 32);
                var offset = (long)BinaryPrimitives.ReadUInt64LittleEndian(d[16..]);
                if (BinaryPrimitives.ReadUInt32LittleEndian(d) == VhdxFormat.ZeroSignature)
                {
                    writes.Add((offset, (long)BinaryPrimitives.ReadUInt64LittleEndian(d[8..]), null));
                    continue;
                }

                var sector = new byte[VhdxFormat.LogSector];
                d.Slice(8, 8).CopyTo(sector);
                entry.Bytes.AsSpan(dataSector * VhdxFormat.LogSector + 8, 4084).CopyTo(sector.AsSpan(8));
                d.Slice(4, 4).CopyTo(sector.AsSpan(4092));
                writes.Add((offset, VhdxFormat.LogSector, sector));
                dataSector++;
            }
        }

        return new VhdxLogOverlay(writes, head.LastFileOffset, head.Sequence);
    }

    private static int DescriptorSectors(int count) => count <= 126 ? 1 : 1 + (count - 126 + 127) / 128;

    private static int DescriptorOffset(int index) =>
        index < 126 ? 64 + index * 32 : VhdxFormat.LogSector * (1 + (index - 126) / 128) + (index - 126) % 128 * 32;

    /// <summary>The newest valid and complete sequence, tail entry first ([MS-VHDX] 2.3.3); empty when there is none.</summary>
    private static List<Entry> FindActiveSequence(byte[] log, Guid logGuid)
    {
        var length = log.LongLength;
        var candidate = new List<Entry>();
        long currentTail = 0, oldTail = 0;
        for (var round = 0; round <= length / VhdxFormat.LogSector + 1; round++)
        {
            var sequence = new List<Entry>();
            var position = currentTail;
            long covered = 0;
            while (covered < length && TryParse(log, position, logGuid) is { } entry
                   && (sequence.Count == 0 || entry.Sequence == sequence[^1].Sequence + 1))
            {
                sequence.Add(entry);
                covered += entry.Length;
                position = (position + entry.Length) % length;
            }

            var valid = false;
            if (sequence.Count > 0)
            {
                var head = sequence[^1];
                var tailIndex = sequence.FindIndex(e => e.Start == head.Tail);
                if (tailIndex >= 0)
                {
                    valid = true;
                    if (candidate.Count == 0 || head.Sequence > candidate[^1].Sequence)
                    {
                        candidate = sequence.GetRange(tailIndex, sequence.Count - tailIndex);
                    }
                }
            }

            currentTail = valid ? position : (currentTail + VhdxFormat.LogSector) % length;
            if (currentTail < oldTail || (valid && currentTail == oldTail))
            {
                break;
            }

            oldTail = currentTail;
        }

        return candidate;
    }

    /// <summary>The entry starting at <paramref name="start"/> if every check of [MS-VHDX] 2.3.1 passes; null otherwise.</summary>
    private static Entry? TryParse(byte[] log, long start, Guid logGuid)
    {
        var length = log.LongLength;
        var first = Wrapped(log, start, VhdxFormat.LogSector);
        if (BinaryPrimitives.ReadUInt32LittleEndian(first) != VhdxFormat.LogEntrySignature)
        {
            return null;
        }

        var entryLength = BinaryPrimitives.ReadUInt32LittleEndian(first.AsSpan(8));
        var tail = BinaryPrimitives.ReadUInt32LittleEndian(first.AsSpan(12));
        var sequence = BinaryPrimitives.ReadUInt64LittleEndian(first.AsSpan(16));
        var count = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(first.AsSpan(24)), int.MaxValue);
        if (entryLength == 0 || entryLength % VhdxFormat.LogSector != 0 || entryLength > length || tail % VhdxFormat.LogSector != 0 || tail >= length
            || sequence == 0 || VhdxFormat.ReadGuid(first.AsSpan(32)) != logGuid)
        {
            return null;
        }

        var bytes = Wrapped(log, start, (int)entryLength);
        if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4)) != VhdxFormat.ChecksumWithFieldZeroed(bytes, 4))
        {
            return null;
        }

        var descriptorSectors = DescriptorSectors(count);
        var dataSectors = 0;
        for (var i = 0; i < count; i++)
        {
            var offset = DescriptorOffset(i);
            if (offset + 32 > bytes.Length)
            {
                return null;
            }

            var d = bytes.AsSpan(offset, 32);
            var signature = BinaryPrimitives.ReadUInt32LittleEndian(d);
            var fileOffset = BinaryPrimitives.ReadUInt64LittleEndian(d[16..]);
            if (BinaryPrimitives.ReadUInt64LittleEndian(d[24..]) != sequence || fileOffset % VhdxFormat.LogSector != 0)
            {
                return null;
            }

            if (signature == VhdxFormat.ZeroSignature)
            {
                if (BinaryPrimitives.ReadUInt64LittleEndian(d[8..]) % VhdxFormat.LogSector != 0)
                {
                    return null;
                }
            }
            else if (signature == VhdxFormat.DescriptorSignature)
            {
                var sector = (descriptorSectors + dataSectors) * (long)VhdxFormat.LogSector;
                if (sector + VhdxFormat.LogSector > bytes.Length)
                {
                    return null;
                }

                var s = bytes.AsSpan((int)sector, VhdxFormat.LogSector);
                if (BinaryPrimitives.ReadUInt32LittleEndian(s) != VhdxFormat.DataSignature
                    || BinaryPrimitives.ReadUInt32LittleEndian(s[4..]) != (uint)(sequence >> 32)
                    || BinaryPrimitives.ReadUInt32LittleEndian(s[4092..]) != (uint)sequence)
                {
                    return null;
                }

                dataSectors++;
            }
            else
            {
                return null;
            }
        }

        if ((descriptorSectors + dataSectors) * (long)VhdxFormat.LogSector > entryLength)
        {
            return null;
        }

        return new Entry(start, entryLength, tail, sequence,
            (long)BinaryPrimitives.ReadUInt64LittleEndian(first.AsSpan(48)), (long)BinaryPrimitives.ReadUInt64LittleEndian(first.AsSpan(56)), bytes, count);
    }

    /// <summary><paramref name="count"/> bytes of the circular log from <paramref name="start"/>, wrapping at its end.</summary>
    private static byte[] Wrapped(byte[] log, long start, int count)
    {
        var result = new byte[count];
        var first = (int)Math.Min(count, log.LongLength - start);
        Array.Copy(log, start, result, 0, first);
        if (first < count)
        {
            Array.Copy(log, 0, result, first, count - first);
        }

        return result;
    }
}
