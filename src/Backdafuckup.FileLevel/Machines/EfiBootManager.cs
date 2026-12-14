using System.Buffers.Binary;
using DiscUtils.Fat;
using DiscUtils.Streams;

namespace Backdafuckup.FileLevel.Machines;

/// <summary>
/// The UEFI boot manager on a disk's EFI system partition (GPT type <see cref="EspType"/>, FAT): Windows Boot Manager first,
/// else the removable-media default the firmware falls back to. A restore reads its signer to decide whether the target's
/// default Secure Boot keys can start it (spec 2026-12-14-1553, E).
/// </summary>
public static class EfiBootManager
{
    /// <summary>The GPT partition type of an EFI system partition.</summary>
    public static readonly Guid EspType = new("C12A7328-F81F-11D2-BA4B-00A0C93EC93B");

    /// <summary>The files looked for, in this order.</summary>
    public static readonly IReadOnlyList<string> Paths = [@"\EFI\Microsoft\Boot\bootmgfw.efi", @"\EFI\Boot\bootx64.efi"];

    private const int MaxBytes = 64 << 20;
    private const int MaxEntries = 1024;

    /// <summary>
    /// The boot manager of the disk: its path on the EFI system partition and its content. Null when the disk has no GPT
    /// with an EFI system partition (a BIOS disk, a data disk) or the partition holds none of <see cref="Paths"/>.
    /// </summary>
    /// <exception cref="InvalidDataException">The partition table or the FAT file system is damaged.</exception>
    public static (string Path, byte[] Content)? Read(Stream disk)
    {
        ArgumentNullException.ThrowIfNull(disk);
        if (FindEsp(disk) is not { } esp)
        {
            return null;
        }

        using var volume = new SubStream(disk, esp.Offset, esp.Length);
        FatFileSystem fat;
        try
        {
            fat = new FatFileSystem(volume);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException)
        {
            throw new InvalidDataException($"The EFI system partition (at {esp.Offset:N0} bytes) has no readable FAT file system: {ex.Message}", ex);
        }

        using (fat)
        {
            foreach (var path in Paths)
            {
                if (!fat.FileExists(path))
                {
                    continue;
                }

                using var file = fat.OpenFile(path, FileMode.Open, FileAccess.Read);
                if (file.Length > MaxBytes)
                {
                    throw new InvalidDataException($"{path} on the EFI system partition has {file.Length:N0} bytes, more than a boot manager has.");
                }

                var content = new byte[file.Length];
                file.ReadExactly(content);
                return (path, content);
            }
        }

        return null;
    }

    /// <summary>Byte offset and length of the first EFI system partition in the disk's GPT (512- or 4096-byte sectors); null without one.</summary>
    public static (long Offset, long Length)? FindEsp(Stream disk)
    {
        ArgumentNullException.ThrowIfNull(disk);
        foreach (var sector in (int[])[512, 4096])
        {
            var header = ReadAt(disk, sector, 92);
            if (header is null || !header.AsSpan(0, 8).SequenceEqual("EFI PART"u8))
            {
                continue;
            }

            var entriesLba = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(72));
            var count = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(80));
            var size = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(84));
            if (size < 128 || size > 4096 || count == 0 || count > MaxEntries || entriesLba < 2)
            {
                throw new InvalidDataException($"The GPT header has {count} partition entries of {size} bytes at sector {entriesLba}, which no partition table has.");
            }

            var entries = ReadAt(disk, entriesLba * sector, checked((int)(count * size)))
                          ?? throw new InvalidDataException($"The GPT partition entries at sector {entriesLba} lie beyond the end of the disk.");
            for (var i = 0; i < count; i++)
            {
                var entry = entries.AsSpan(i * (int)size, (int)size);
                if (new Guid(entry[..16]) != EspType)
                {
                    continue;
                }

                var first = BinaryPrimitives.ReadInt64LittleEndian(entry[32..]);
                var last = BinaryPrimitives.ReadInt64LittleEndian(entry[40..]);
                if (first <= 0 || last < first || (last + 1) * sector > disk.Length)
                {
                    throw new InvalidDataException($"The EFI system partition in the GPT spans sectors {first} to {last}, outside the disk.");
                }

                return (first * sector, (last - first + 1) * sector);
            }

            return null;
        }

        return null;
    }

    private static byte[]? ReadAt(Stream disk, long offset, int length)
    {
        if (offset < 0 || offset + length > disk.Length)
        {
            return null;
        }

        var buffer = new byte[length];
        disk.Position = offset;
        disk.ReadExactly(buffer);
        return buffer;
    }
}
