using System.Security.Cryptography;
using Backdafuckup.Agent.Core.Machine;

namespace Backdafuckup.Agent.Tests;

/// <summary>
/// The stamp of a file on NTFS (spec 2026-12-04-1144-folder-change-detection), on records built here after the public
/// layout of the format: what must change it and what must not.
/// </summary>
public sealed class NtfsRecordStampTests
{
    private const int UsaOffset = 0x30;

    [Fact]
    public void A_record_in_its_on_disk_form_and_the_same_record_from_the_cache_have_the_same_stamp()
    {
        var cached = Build();
        var onDisk = Build(onDisk: true);

        Assert.NotEqual(cached, onDisk);
        Assert.Equal(Stamp(cached), Stamp(onDisk));
    }

    [Fact]
    public void Access_times_the_log_sequence_number_and_the_update_sequence_number_do_not_change_the_stamp()
    {
        var before = Stamp(Build());

        Assert.Equal(before, Stamp(Build(access: 999_999)));
        Assert.Equal(before, Stamp(Build(lsn: 0x7777_0000)));
        Assert.Equal(before, Stamp(Build(onDisk: true, updateNumber: 0x0042)));
    }

    [Fact]
    public void A_new_change_journal_number_new_content_or_a_new_sequence_changes_the_stamp()
    {
        var before = Stamp(Build());

        // A registry hive: times and size stay, the journal number in $STANDARD_INFORMATION moves.
        Assert.NotEqual(before, Stamp(Build(usn: 1001)));
        Assert.NotEqual(before, Stamp(Build(content: 0x5A)));
        Assert.NotEqual(before, Stamp(Build(sequence: 4)));
    }

    [Fact]
    public void A_record_is_only_the_files_when_it_is_a_file_record_in_use_of_its_sequence()
    {
        var record = Build(sequence: 3);
        const ulong record17 = 17;

        Assert.True(NtfsRecordStamp.IsRecordOf(record, record.Length, (3UL << 48) | record17));
        Assert.False(NtfsRecordStamp.IsRecordOf(record, record.Length, (4UL << 48) | record17));
        record[22] = 0;
        Assert.False(NtfsRecordStamp.IsRecordOf(record, record.Length, (3UL << 48) | record17));
        Assert.Equal(-1, NtfsRecordStamp.Canonicalize(new byte[1024], 1024));
    }

    [Fact]
    public void The_extension_records_of_a_resident_attribute_list_are_found_without_the_base_record()
    {
        const ulong baseRecord = 17, extension = (2UL << 48) | 90;
        var record = Build(attributeList: [(3UL << 48) | baseRecord, extension, extension]);

        Assert.Equal(new[] { extension }, NtfsRecordStamp.ExtensionRecords(record, record.Length, baseRecord));
        Assert.Empty(NtfsRecordStamp.ExtensionRecords(Build(), 1024, baseRecord));
    }

    private static byte[] Stamp(byte[] record)
    {
        var copy = (byte[])record.Clone();
        var used = NtfsRecordStamp.Canonicalize(copy, copy.Length);
        Assert.True(used > 0);
        using var sha = SHA256.Create();
        return NtfsRecordStamp.Digest(sha, [(copy, used)]);
    }

    /// <summary>
    /// A 1 KiB file record: header, $STANDARD_INFORMATION, $FILE_NAME, an optional $ATTRIBUTE_LIST and a resident $DATA long
    /// enough to cross the first sector's end; in its on-disk form each sector ends with the update sequence number.
    /// </summary>
    private static byte[] Build(
        ushort sequence = 3, long usn = 1000, long access = 111, ulong lsn = 0x1000, byte content = 0x11, bool onDisk = false, ushort updateNumber = 7,
        ulong[]? attributeList = null)
    {
        var r = new byte[1024];
        "FILE"u8.CopyTo(r);
        W16(r, 4, UsaOffset);
        W16(r, 6, 3);
        W64(r, 8, lsn);
        W16(r, 16, sequence);
        W16(r, 18, 1);
        W16(r, 20, 0x38);
        W16(r, 22, 1);
        W32(r, 28, 1024);
        W32(r, 44, 17);

        var standard = new byte[72];
        W64(standard, 0, 1_000);
        W64(standard, 8, 2_000);
        W64(standard, 16, 3_000);
        W64(standard, 24, (ulong)access);
        W64(standard, 64, (ulong)usn);
        var at = Resident(r, 0x38, 0x10, standard);

        var fileName = new byte[0x42 + 8];
        W64(fileName, 0, (5UL << 48) | 5);
        W64(fileName, 32, (ulong)access);
        fileName[0x40] = 4;
        "N\0T\0U\0S\0"u8.CopyTo(fileName.AsSpan(0x42));
        at = Resident(r, at, 0x30, fileName);

        if (attributeList is not null)
        {
            var list = new byte[32 * attributeList.Length];
            for (var i = 0; i < attributeList.Length; i++)
            {
                W32(list, i * 32, 0x80);
                W16(list, (i * 32) + 4, 32);
                W64(list, (i * 32) + 16, attributeList[i]);
            }

            at = Resident(r, at, 0x20, list);
        }

        at = Resident(r, at, 0x80, Enumerable.Range(0, 600).Select(i => (byte)(content + i)).ToArray());
        W32(r, at, 0xFFFFFFFF);
        W32(r, 24, (uint)(at + 8));
        Assert.True(at + 8 > 510);

        // The array: the update sequence number, then what belongs at each sector's end.
        W16(r, UsaOffset, updateNumber);
        for (var k = 1; k <= 2; k++)
        {
            var end = (k * 512) - 2;
            r[UsaOffset + (2 * k)] = r[end];
            r[UsaOffset + (2 * k) + 1] = r[end + 1];
            if (onDisk)
            {
                W16(r, end, updateNumber);
            }
        }

        return r;
    }

    private static int Resident(byte[] r, int at, uint type, byte[] value)
    {
        var length = (24 + value.Length + 7) & ~7;
        W32(r, at, type);
        W32(r, at + 4, (uint)length);
        W32(r, at + 16, (uint)value.Length);
        W16(r, at + 20, 24);
        value.CopyTo(r, at + 24);
        return at + length;
    }

    private static void W16(byte[] b, int at, ushort v) => BitConverter.GetBytes(v).CopyTo(b, at);

    private static void W32(byte[] b, int at, uint v) => BitConverter.GetBytes(v).CopyTo(b, at);

    private static void W64(byte[] b, int at, ulong v) => BitConverter.GetBytes(v).CopyTo(b, at);
}
