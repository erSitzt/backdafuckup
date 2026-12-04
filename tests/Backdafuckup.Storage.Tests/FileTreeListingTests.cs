using System.Text;
using Backdafuckup.Core.DataMover;
using Backdafuckup.Core.Repository;

namespace Backdafuckup.Storage.Tests;

/// <summary>Listings with and without stamps (spec 2026-12-04-1144-folder-change-detection).</summary>
public sealed class FileTreeListingTests
{
    private static FileTreeEntry File(string name, byte[]? stamp = null) => new()
    {
        Name = Encoding.UTF8.GetBytes(name), Type = FileTreeEntryType.File, Mode = 0644, MtimeNs = 1_700_000_000_000_000_000, CtimeNs = 1_700_000_000_500_000_000,
        Inode = 42, Size = 3, Content = ChunkStreamRef.OfInline("abc"u8.ToArray()), Stamp = stamp,
    };

    [Fact]
    public void A_listing_without_stamps_stays_version_1_byte_for_byte()
    {
        var bytes = FileTreeListing.Serialize([File("a.txt"), File("b.txt")]);

        // BDTL, version 1, two entries; the first entry's flags are 0 (no stamp follows its size).
        Assert.Equal("BDTL"u8.ToArray(), bytes[..4]);
        Assert.Equal(1, bytes[4]);
        Assert.Equal(2, bytes[5]);
        var read = FileTreeListing.Deserialize(bytes);
        Assert.All(read, e => Assert.Null(e.Stamp));
        Assert.Equal(bytes, FileTreeListing.Serialize(read));
    }

    [Fact]
    public void A_listing_with_a_stamp_is_version_2_and_keeps_each_files_stamp()
    {
        var stamp = Enumerable.Range(1, FileTreeEntry.StampLength).Select(i => (byte)i).ToArray();
        var bytes = FileTreeListing.Serialize([File("NTUSER.DAT", stamp), File("plain.txt")]);

        Assert.Equal(2, bytes[4]);
        var read = FileTreeListing.Deserialize(bytes);
        Assert.Equal(stamp, read.Single(e => e.DisplayName == "NTUSER.DAT").Stamp);
        Assert.Null(read.Single(e => e.DisplayName == "plain.txt").Stamp);
        Assert.All(read, e => Assert.False(e.Flags.HasFlag(FileTreeEntryFlags.Stamped)));
        Assert.Equal(bytes, FileTreeListing.Serialize(read));
    }

    [Fact]
    public void A_stamp_of_the_wrong_length_or_a_stamped_entry_in_version_1_is_refused()
    {
        var wrong = Assert.Throws<ArgumentException>(() => FileTreeListing.Serialize([File("a.txt", [1, 2, 3])]));
        Assert.Contains("a.txt", wrong.Message, StringComparison.Ordinal);

        var bytes = FileTreeListing.Serialize([File("a.txt", new byte[FileTreeEntry.StampLength])]);
        bytes[4] = 1;
        var damaged = Assert.Throws<InvalidDataException>(() => FileTreeListing.Deserialize(bytes));
        Assert.Contains("version 1", damaged.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_previous_tree_for_a_stamping_agent_carries_the_trees_kind_and_each_files_stamp()
    {
        var stamp = Enumerable.Repeat((byte)7, FileTreeEntry.StampLength).ToArray();
        using var buffer = new MemoryStream();
        var writer = new MoverPreviousWriter(buffer);
        writer.Header("ntfs-record-v1", "0123456789ABCDEF/00000000000000AA");
        writer.File("a.txt"u8, new PreviousFile(3, 1, 2, 42), stamp);
        writer.File("b.txt"u8, new PreviousFile(3, 1, 2, 43));
        writer.End();

        buffer.Position = 0;
        var reader = new MoverPreviousReader(buffer);
        reader.ReadHeader();
        Assert.Equal(("ntfs-record-v1", "0123456789ABCDEF/00000000000000AA"), reader.Stamps);
        Assert.Equal(stamp, reader.Read().Stamp);
        Assert.Null(reader.Read().Stamp);
        Assert.Equal(PreviousRecordKind.End, reader.Read().Kind);
    }
}
