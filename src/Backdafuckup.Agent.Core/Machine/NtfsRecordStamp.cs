using System;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace Backdafuckup.Agent.Core.Machine;

/// <summary>
/// The stamp of a file on NTFS (<see cref="FolderStamps.NtfsRecord"/>, spec 2026-12-04-1144-folder-change-detection): a
/// SHA-256 digest (its first 16 bytes) of the file's record in the master file table, with its extension records. The record
/// holds the file's change journal number, all its times, sizes and data runs, and a small file's content, so it changes
/// with every write the file system records, also when the writer keeps the times as they were. Fields that change without
/// the file changing are set to zero first: the log sequence number in the header, the update sequence array, and the last
/// access time in <c>$STANDARD_INFORMATION</c> and in each <c>$FILE_NAME</c>.
/// <para>Layout from the public documentation of the NTFS on-disk format: the record header (magic <c>FILE</c>, update
/// sequence offset and count at 4 and 6, log sequence number at 8, sequence number at 16, first attribute at 20, flags at
/// 22, bytes in use at 24, base record at 32) and the attribute header (type, length, resident flag at 8; a resident
/// value's length and offset at 16 and 20).</para>
/// </summary>
public static class NtfsRecordStamp
{
    private const uint StandardInformation = 0x10;
    private const uint AttributeList = 0x20;
    private const uint FileName = 0x30;
    private const uint EndMarker = 0xFFFFFFFF;
    private const int SectorSize = 512;
    private const ulong RecordNumberMask = 0x0000FFFFFFFFFFFF;

    /// <summary>
    /// Whether <paramref name="record"/> is the record of the file <paramref name="fileReference"/> (record number and
    /// sequence number, as directory listings give it): a file record, in use, of that sequence. The record number is checked
    /// by the caller (the file system answers with the nearest record in use at or below the one asked for).
    /// </summary>
    public static bool IsRecordOf(byte[] record, int length, ulong fileReference)
    {
        if (record is null || length < 48 || length > record.Length || record[0] != (byte)'F' || record[1] != (byte)'I' || record[2] != (byte)'L' || record[3] != (byte)'E')
        {
            return false;
        }

        var inUse = (BitConverter.ToUInt16(record, 22) & 1) != 0;
        var sequence = (ushort)(fileReference >> 48);
        return inUse && (sequence == 0 || BitConverter.ToUInt16(record, 16) == sequence);
    }

    /// <summary>The record number of the base record an extension record belongs to (0 for a base record).</summary>
    public static ulong BaseRecord(byte[] record) => BitConverter.ToUInt64(record, 32) & RecordNumberMask;

    /// <summary>
    /// Masks the fields of a record that change without its file changing, in place, and returns how many bytes of it to
    /// digest (its bytes in use); -1 if it is no file record.
    /// </summary>
    public static int Canonicalize(byte[] record, int length)
    {
        if (record is null || length < 48 || length > record.Length || record[0] != (byte)'F' || record[1] != (byte)'I' || record[2] != (byte)'L' || record[3] != (byte)'E')
        {
            return -1;
        }

        var used = (int)Math.Min(BitConverter.ToUInt32(record, 24), (uint)length);

        // The update sequence array: on disk the last two bytes of each sector hold the update sequence number and the array
        // keeps what belongs there. A record read through the file system's cache usually has them in place already; one in
        // its on-disk form (every sector ends with the number) is put back first. Then the array is set to zero.
        int usaOffset = BitConverter.ToUInt16(record, 4), usaCount = BitConverter.ToUInt16(record, 6);
        if (usaCount >= 1 && usaOffset >= 8 && usaOffset + (2 * usaCount) <= length)
        {
            var number = BitConverter.ToUInt16(record, usaOffset);
            var onDisk = usaCount >= 2;
            for (var k = 1; k < usaCount && onDisk; k++)
            {
                var end = (k * SectorSize) - 2;
                onDisk = end + 2 <= length && BitConverter.ToUInt16(record, end) == number;
            }

            if (onDisk)
            {
                for (var k = 1; k < usaCount; k++)
                {
                    var end = (k * SectorSize) - 2;
                    record[end] = record[usaOffset + (2 * k)];
                    record[end + 1] = record[usaOffset + (2 * k) + 1];
                }
            }

            Array.Clear(record, usaOffset, 2 * usaCount);
        }

        // The log sequence number of the last change written to the volume's log.
        Array.Clear(record, 8, 8);

        foreach (var (type, start, attributeLength) in Attributes(record, used))
        {
            if (record[start + 8] != 0)
            {
                continue;
            }

            var valueLength = BitConverter.ToUInt32(record, start + 16);
            var value = start + BitConverter.ToUInt16(record, start + 20);
            var valueEnd = (long)value + valueLength;
            if (valueEnd > start + attributeLength)
            {
                continue;
            }

            // The last access time: $STANDARD_INFORMATION at 24, $FILE_NAME at 32.
            var access = type == StandardInformation ? 24 : type == FileName ? 32 : -1;
            if (access >= 0 && access + 8 <= valueLength)
            {
                Array.Clear(record, value + access, 8);
            }
        }

        return used;
    }

    /// <summary>
    /// The extension records a resident attribute list names (their file references, without the base record and without
    /// repeats). A non-resident attribute list (a file in very many pieces) is not followed: its runs are in the base record.
    /// </summary>
    public static List<ulong> ExtensionRecords(byte[] record, int length, ulong baseRecord)
    {
        var found = new List<ulong>();
        if (Canonical(record, length) is not { } used)
        {
            return found;
        }

        foreach (var (type, start, attributeLength) in Attributes(record, used))
        {
            if (type != AttributeList || record[start + 8] != 0)
            {
                continue;
            }

            var valueLength = (int)BitConverter.ToUInt32(record, start + 16);
            var value = start + BitConverter.ToUInt16(record, start + 20);
            var end = Math.Min(value + valueLength, start + attributeLength);
            for (var entry = value; entry + 26 <= end;)
            {
                var entryLength = BitConverter.ToUInt16(record, entry + 4);
                if (entryLength < 26)
                {
                    break;
                }

                var reference = BitConverter.ToUInt64(record, entry + 16);
                if ((reference & RecordNumberMask) != (baseRecord & RecordNumberMask) && !found.Contains(reference))
                {
                    found.Add(reference);
                }

                entry += entryLength;
            }
        }

        return found;
    }

    /// <summary>The stamp: the digest of the canonical base record and then each canonical extension record, first 16 bytes.</summary>
    public static byte[] Digest(HashAlgorithm sha, IEnumerable<(byte[] Record, int Used)> records)
    {
        if (sha is null)
        {
            throw new ArgumentNullException(nameof(sha));
        }

        sha.Initialize();
        foreach (var (record, used) in records)
        {
            sha.TransformBlock(record, 0, used, null, 0);
        }

        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        var stamp = new byte[FolderStamps.Length];
        Array.Copy(sha.Hash!, stamp, stamp.Length);
        return stamp;
    }

    private static int? Canonical(byte[] record, int length) =>
        record is null || length < 48 || length > record.Length ? null : (int)Math.Min(BitConverter.ToUInt32(record, 24), (uint)length);

    /// <summary>The attributes of a record within its bytes in use: type, start and length; stops at the end marker or a damaged header.</summary>
    private static IEnumerable<(uint Type, int Start, int Length)> Attributes(byte[] record, int used)
    {
        int start = BitConverter.ToUInt16(record, 20);
        while (start >= 0 && start + 24 <= used)
        {
            var type = BitConverter.ToUInt32(record, start);
            if (type == EndMarker)
            {
                yield break;
            }

            var length = (int)BitConverter.ToUInt32(record, start + 4);
            if (length < 24 || start + length > used)
            {
                yield break;
            }

            yield return (type, start, length);
            start += length;
        }
    }
}
