using System.Buffers.Binary;
using System.Globalization;
using Backdafuckup.Core.Vhd;

namespace Backdafuckup.InstantRecovery;

/// <summary>
/// A disk shown as a dynamic VHD (what XCP-ng's file SRs hold; their scan reads the footer copy at the start, which a fixed
/// VHD has not): the footer copy, the dynamic header, a BAT with every block allocated, then per 2 MiB block a 64 KiB
/// stretch ending in the block's sector bitmap (all present) followed by the block's data, and the footer. The data comes
/// from the disk unchanged, so each block's data starts 64 KiB-aligned in the file and in the disk; what the hypervisor
/// writes goes into the overlay, where the bitmaps already say "present", so tapdisk writes in place.
/// </summary>
public sealed class VhdBaseImage : IBaseImage
{
    /// <summary>The stretch before each block's data; its last sector is the block's bitmap.</summary>
    public const int Lead = 64 * 1024;

    private const string KeyPrefix = "vhd:";
    private const int HeaderOffset = VhdFormat.Sector;
    private const int BatOffset = HeaderOffset + 1024;
    private const long Stride = Lead + VhdFormat.BlockSize;

    private readonly IBaseImage _disk;
    private readonly long _capacity;
    private readonly int _blocks;
    private readonly long _dataStart;
    private readonly byte[] _footer;
    private readonly byte[] _header;
    private readonly byte[] _fullBitmap;
    private readonly byte[] _lastBitmap;

    public VhdBaseImage(IBaseImage disk, long capacity, Guid uniqueId)
    {
        ArgumentNullException.ThrowIfNull(disk);
        if (capacity <= 0 || capacity % VhdFormat.Sector != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), $"A VHD holds a multiple of {VhdFormat.Sector} bytes, not {capacity}.");
        }

        _disk = disk;
        _capacity = capacity;
        _blocks = Blocks(capacity);
        _dataStart = DataStart(_blocks);
        // A fixed time stamp: the same bytes on every resume of the instant recovery.
        _footer = VhdFormat.Footer(capacity, 0, uniqueId, HeaderOffset, VhdFormat.DynamicDisk);
        _header = VhdFormat.DynamicHeader(_blocks, BatOffset);
        _fullBitmap = Bitmap(VhdFormat.BlockSize / VhdFormat.Sector);
        _lastBitmap = Bitmap((int)((capacity - ((long)(_blocks - 1) * VhdFormat.BlockSize)) / VhdFormat.Sector));
    }

    public long Size => FileSize(_capacity);

    public long AllocatedBytes => _disk.AllocatedBytes + _dataStart + ((long)_blocks * VhdFormat.Sector) + VhdFormat.Sector;

    /// <summary>The length of the VHD file of a disk of <paramref name="capacity"/> bytes.</summary>
    public static long FileSize(long capacity)
    {
        var blocks = Blocks(capacity);
        return DataStart(blocks) + (blocks * Stride) + VhdFormat.Sector;
    }

    /// <summary>Where the disk's bytes <paramref name="offset"/>…+<paramref name="length"/> are in the VHD file, block by block.</summary>
    public static IEnumerable<(long FileOffset, long DiskOffset, int Length)> FileRanges(long capacity, long offset, int length)
    {
        var dataStart = DataStart(Blocks(capacity));
        var done = 0;
        while (done < length)
        {
            var at = offset + done;
            var block = at / VhdFormat.BlockSize;
            var inBlock = at % VhdFormat.BlockSize;
            var take = (int)Math.Min(length - done, VhdFormat.BlockSize - inBlock);
            yield return (dataStart + (block * Stride) + Lead + inBlock, at, take);
            done += take;
        }
    }

    /// <summary>The base key of a disk shown as a VHD with <paramref name="uniqueId"/>, over the base <paramref name="inner"/>.</summary>
    public static string Key(Guid uniqueId, string inner) => $"{KeyPrefix}{uniqueId:N}:{inner}";

    /// <summary>A key made by <see cref="Key"/>: the VHD's unique id and the disk's own base key.</summary>
    public static bool TryParseKey(string key, out Guid uniqueId, out string inner)
    {
        uniqueId = Guid.Empty;
        inner = string.Empty;
        if (key is null || !key.StartsWith(KeyPrefix, StringComparison.Ordinal) || key.Length < KeyPrefix.Length + 33 || key[KeyPrefix.Length + 32] != ':')
        {
            return false;
        }

        if (!Guid.TryParseExact(key.AsSpan(KeyPrefix.Length, 32), "N", out uniqueId))
        {
            return false;
        }

        inner = key[(KeyPrefix.Length + 33)..];
        return true;
    }

    public async ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
    {
        if (offset < 0 || offset + destination.Length > Size)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), $"A read of {destination.Length} bytes at {offset} is outside the VHD of {Size} bytes.");
        }

        var done = 0;
        while (done < destination.Length)
        {
            var at = offset + done;
            var target = destination[done..];
            int take;
            if (at < _dataStart)
            {
                take = (int)Math.Min(target.Length, _dataStart - at);
                Metadata(at, target.Span[..take]);
            }
            else if (at >= Size - VhdFormat.Sector)
            {
                take = target.Length;
                _footer.AsSpan((int)(at - (Size - VhdFormat.Sector)), take).CopyTo(target.Span);
            }
            else
            {
                var block = (at - _dataStart) / Stride;
                var inStride = (at - _dataStart) % Stride;
                if (inStride < Lead)
                {
                    // Zeros, then the bitmap in the last sector before the data.
                    take = (int)Math.Min(target.Length, Lead - inStride);
                    var span = target.Span[..take];
                    span.Clear();
                    var bitmapStart = Lead - VhdFormat.Sector;
                    if (inStride + take > bitmapStart)
                    {
                        var from = (int)Math.Max(0, bitmapStart - inStride);
                        var bitmap = block == _blocks - 1 ? _lastBitmap : _fullBitmap;
                        var bitmapOffset = (int)Math.Max(0, inStride - bitmapStart);
                        bitmap.AsSpan(bitmapOffset, take - from).CopyTo(span[from..]);
                    }
                }
                else
                {
                    var inBlock = inStride - Lead;
                    take = (int)Math.Min(target.Length, VhdFormat.BlockSize - inBlock);
                    var diskOffset = (block * VhdFormat.BlockSize) + inBlock;
                    var fromDisk = (int)Math.Clamp(Math.Min(_capacity, _disk.Size) - diskOffset, 0, take);
                    if (fromDisk > 0)
                    {
                        await _disk.ReadAsync(diskOffset, target[..fromDisk], cancellationToken).ConfigureAwait(false);
                    }

                    target.Span[fromDisk..take].Clear();
                }
            }

            done += take;
        }
    }

    /// <summary>The footer copy, the header, the BAT and the zeros up to the first block.</summary>
    private void Metadata(long at, Span<byte> target)
    {
        target.Clear();
        Copy(_footer, 0, at, target);
        Copy(_header, HeaderOffset, at, target);
        var batEnd = BatOffset + ((long)_blocks * 4);
        if (at < batEnd && at + target.Length > BatOffset)
        {
            Span<byte> entry = stackalloc byte[4];
            var first = (int)(Math.Max(at, BatOffset) - BatOffset) / 4;
            var last = (int)((Math.Min(at + target.Length, batEnd) - BatOffset - 1) / 4);
            for (var i = first; i <= last; i++)
            {
                // The block's bitmap sector: the last sector of its lead.
                BinaryPrimitives.WriteUInt32BigEndian(entry, checked((uint)((_dataStart + (i * Stride) + Lead - VhdFormat.Sector) / VhdFormat.Sector)));
                var entryStart = BatOffset + (i * 4L);
                for (var b = 0; b < 4; b++)
                {
                    var pos = entryStart + b - at;
                    if (pos >= 0 && pos < target.Length)
                    {
                        target[(int)pos] = entry[b];
                    }
                }
            }
        }

        static void Copy(byte[] structure, long structureOffset, long at, Span<byte> target)
        {
            var from = Math.Max(at, structureOffset);
            var to = Math.Min(at + target.Length, structureOffset + structure.Length);
            if (from < to)
            {
                structure.AsSpan((int)(from - structureOffset), (int)(to - from)).CopyTo(target[(int)(from - at)..]);
            }
        }
    }

    private static int Blocks(long capacity) => checked((int)((capacity + VhdFormat.BlockSize - 1) / VhdFormat.BlockSize));

    /// <summary>The first block's lead: after the BAT, 64 KiB-aligned.</summary>
    private static long DataStart(int blocks) => (BatOffset + ((long)blocks * 4) + Lead - 1) / Lead * Lead;

    /// <summary>The first <paramref name="sectors"/> sectors present, most significant bit first (VHD spec).</summary>
    private static byte[] Bitmap(int sectors)
    {
        var bitmap = new byte[VhdFormat.Sector];
        bitmap.AsSpan(0, sectors / 8).Fill(0xFF);
        if (sectors % 8 != 0)
        {
            bitmap[sectors / 8] = (byte)(0xFF << (8 - (sectors % 8)));
        }

        return bitmap;
    }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"VHD of {_capacity} bytes in {_blocks} blocks");
}
