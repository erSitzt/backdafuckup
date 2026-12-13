using System.Collections.Concurrent;
using Backdafuckup.Core.DataMover;
using Backdafuckup.Core.Extents;

namespace Backdafuckup.Vhdx;

/// <summary>
/// Random reads of a virtual disk through its chain of VHDX files: the leaf first, then its parents down to a file without
/// parent ([MS-VHDX] 2.5). A sector comes from the first member, from the leaf towards the base, that holds it: a fully
/// present block, or a partly present block whose sector bitmap marks the sector. A block that is not present in a
/// differencing member falls through to the parent; in the base it reads as zeros, as do zero, unmapped and undefined
/// blocks. Owns the files and disposes them. Thread-safe.
/// </summary>
public sealed class VhdxChain : IDiskReader
{
    private readonly VhdxFile[] _members;
    private readonly ConcurrentDictionary<(int Member, long Block), byte[]> _bitmaps = new();

    private VhdxChain(VhdxFile[] members, IReadOnlyList<DiskExtent> allocated)
    {
        _members = members;
        AllocatedExtents = allocated;
    }

    public long Capacity => _members[0].VirtualSize;

    public string TransportName => "vhdx";

    public int MaxRequestBytes => 4 * 1024 * 1024;

    public int MaxConcurrentRequests => 8;

    public IReadOnlyList<VhdxFile> Members => _members;

    /// <summary>The leaf's virtual disk id, which stays the same over checkpoints of the disk.</summary>
    public Guid VirtualDiskId => _members[0].VirtualDiskId;

    public int LogicalSectorSize => _members[0].LogicalSectorSize;

    public int PhysicalSectorSize => _members[0].PhysicalSectorSize;

    /// <summary>The blocks present in any member, merged: what a full backup that skips empty space reads.</summary>
    public IReadOnlyList<DiskExtent> AllocatedExtents { get; }

    /// <summary>
    /// Opens the chain from the given files, leaf first, and checks it: each member but the last has a parent, whose
    /// DataWriteGuid is the child's parent_linkage (or parent_linkage2); the last has none; all share the logical sector
    /// size. On failure the files are disposed.
    /// </summary>
    public static async Task<VhdxChain> OpenAsync(IReadOnlyList<IVhdxSource> chain, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(chain);
        if (chain.Count == 0)
        {
            throw new ArgumentException("A VHDX chain needs at least one file.", nameof(chain));
        }

        var members = new List<VhdxFile>();
        try
        {
            foreach (var source in chain)
            {
                members.Add(await VhdxFile.OpenAsync(source, cancellationToken).ConfigureAwait(false));
            }

            for (var i = 0; i < members.Count; i++)
            {
                var member = members[i];
                var last = i == members.Count - 1;
                if (last && member.HasParent)
                {
                    throw new VhdxFormatException($"{member.Name} is a differencing file, but its parent ({ParentHint(member)}) is not in the chain.");
                }

                if (!last && !member.HasParent)
                {
                    throw new VhdxFormatException($"{member.Name} has no parent, but {members[i + 1].Name} follows it in the chain.");
                }

                if (member.LogicalSectorSize != members[0].LogicalSectorSize)
                {
                    throw new VhdxFormatException($"{member.Name} has {member.LogicalSectorSize}-byte sectors, the leaf {members[0].Name} {members[0].LogicalSectorSize}-byte ones.");
                }

                if (!last && !LinksTo(member, members[i + 1]))
                {
                    throw new VhdxFormatException(
                        $"{members[i + 1].Name} is not the parent {member.Name} was made from: its DataWriteGuid {members[i + 1].Header.DataWriteGuid} is not the child's parent_linkage {member.ParentLocator["parent_linkage"]}.");
                }
            }

            var allocated = new List<DiskExtent>();
            var capacity = members[0].VirtualSize;
            foreach (var member in members)
            {
                foreach (var block in member.PresentBlocks())
                {
                    var offset = block * member.BlockSize;
                    if (offset < capacity)
                    {
                        allocated.Add(new DiskExtent(offset, Math.Min(member.BlockSize, capacity - offset)));
                    }
                }
            }

            return new VhdxChain([.. members], Merge(allocated));
        }
        catch
        {
            foreach (var member in members)
            {
                await member.DisposeAsync().ConfigureAwait(false);
            }

            foreach (var source in chain.Skip(members.Count))
            {
                await source.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
    }

    /// <summary>
    /// Opens the file at <paramref name="leafPath"/> and its differencing parents, found through each parent locator
    /// (<see cref="ParentCandidates"/>, the first that exists), read-only and shared with a VM that has them open.
    /// </summary>
    /// <param name="exists">Whether a file exists (tests); null: the file system.</param>
    public static async Task<VhdxChain> OpenFilesAsync(string leafPath, CancellationToken cancellationToken, Func<string, bool>? exists = null)
    {
        exists ??= File.Exists;
        var paths = new List<string>();
        var path = leafPath;
        while (true)
        {
            if (paths.Count >= MaxChain)
            {
                throw new VhdxFormatException($"{leafPath} has more than {MaxChain} files in its chain.");
            }

            paths.Add(path);
            IReadOnlyDictionary<string, string> locator;
            await using (var file = await VhdxFile.OpenAsync(FileVhdxSource.Open(path), cancellationToken).ConfigureAwait(false))
            {
                if (!file.HasParent)
                {
                    break;
                }

                locator = file.ParentLocator;
            }

            // The locator holds Windows paths; elsewhere (tests) the relative one is taken with the local separator.
            var candidates = ParentCandidates(path, locator).Select(c => Path.DirectorySeparatorChar == '\\' ? c : c.Replace('\\', Path.DirectorySeparatorChar)).ToList();
            path = candidates.FirstOrDefault(exists)
                ?? throw new VhdxFormatException($"The parent of {path} is not there (looked at {string.Join(", ", candidates)}).");
        }

        var sources = new List<IVhdxSource>();
        try
        {
            foreach (var p in paths)
            {
                sources.Add(FileVhdxSource.Open(p));
            }
        }
        catch
        {
            foreach (var source in sources)
            {
                await source.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }

        return await OpenAsync(sources, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The longest chain <see cref="OpenFilesAsync"/> follows (Hyper-V allows far fewer checkpoints).</summary>
    public const int MaxChain = 128;

    /// <summary>Whether <paramref name="parent"/> is the file <paramref name="child"/> was forked from.</summary>
    public static bool LinksTo(VhdxFile child, VhdxFile parent)
    {
        var expected = parent.Header.DataWriteGuid.ToString("B");
        return child.ParentLocator.TryGetValue("parent_linkage", out var a) && string.Equals(a, expected, StringComparison.OrdinalIgnoreCase)
               || child.ParentLocator.TryGetValue("parent_linkage2", out var b) && string.Equals(b, expected, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Where the parent of a file at <paramref name="childPath"/> may be, in the order [MS-VHDX] 2.6.2.6.3 asks for:
    /// relative_path (against the child's folder), volume_path, absolute_win32_path. Windows paths.
    /// </summary>
    public static IReadOnlyList<string> ParentCandidates(string childPath, IReadOnlyDictionary<string, string> locator)
    {
        var candidates = new List<string>();
        if (locator.TryGetValue("relative_path", out var relative) && relative.Length > 0)
        {
            var cut = childPath.LastIndexOfAny(['\\', '/']);
            var parts = new List<string>((cut < 0 ? string.Empty : childPath[..cut]).Split('\\', '/'));
            foreach (var part in relative.Split('\\'))
            {
                if (part == "..")
                {
                    if (parts.Count > 1)
                    {
                        parts.RemoveAt(parts.Count - 1);
                    }
                }
                else if (part is not ("." or ""))
                {
                    parts.Add(part);
                }
            }

            candidates.Add(string.Join('\\', parts));
        }

        if (locator.TryGetValue("volume_path", out var volume) && volume.Length > 0)
        {
            candidates.Add(volume);
        }

        if (locator.TryGetValue("absolute_win32_path", out var absolute) && absolute.Length > 0)
        {
            candidates.Add(absolute.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + absolute[8..]
                : absolute.StartsWith(@"\\?\", StringComparison.Ordinal) && absolute.Length > 6 && absolute[5] == ':' ? absolute[4..]
                : absolute);
        }

        return candidates;
    }

    public async ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
    {
        if (offset < 0 || offset + destination.Length > Capacity)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), $"Read of {destination.Length} bytes at {offset} is outside the disk ({Capacity} bytes).");
        }

        await ReadMemberAsync(0, offset, destination, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask ReadMemberAsync(int index, long offset, Memory<byte> destination, CancellationToken cancellationToken)
    {
        var member = _members[index];
        var hasParent = index + 1 < _members.Length;
        var done = 0;
        while (done < destination.Length)
        {
            var position = offset + done;
            var block = position / member.BlockSize;
            var inBlock = position % member.BlockSize;
            var length = (int)Math.Min(destination.Length - done, member.BlockSize - inBlock);
            var piece = destination.Slice(done, length);
            var entry = block < member.PayloadBlocks ? member.PayloadEntry(block) : 0;
            switch (VhdxFormat.State(entry))
            {
                case VhdxFormat.PayloadFullyPresent:
                    await member.ReadFileAsync(VhdxFormat.FileOffset(entry) + inBlock, piece, cancellationToken).ConfigureAwait(false);
                    break;
                case VhdxFormat.PayloadPartiallyPresent:
                    await ReadPartialAsync(index, block, entry, inBlock, piece, cancellationToken).ConfigureAwait(false);
                    break;
                case VhdxFormat.PayloadNotPresent when hasParent:
                    await ReadMemberAsync(index + 1, position, piece, cancellationToken).ConfigureAwait(false);
                    break;
                default:
                    piece.Span.Clear();
                    break;
            }

            done += length;
        }
    }

    /// <summary>A partly present block: runs of sectors marked in the bitmap from this file, the others from the parent.</summary>
    private async ValueTask ReadPartialAsync(int index, long block, ulong entry, long inBlock, Memory<byte> destination, CancellationToken cancellationToken)
    {
        var member = _members[index];
        var bits = _bitmaps.TryGetValue((index, block), out var cached) ? cached : null;
        if (bits is null)
        {
            bits = await member.ReadSectorBitmapAsync(block, cancellationToken).ConfigureAwait(false);
            _bitmaps.TryAdd((index, block), bits);
        }

        var sector = member.LogicalSectorSize;
        var blockStart = block * member.BlockSize;
        var done = 0;
        while (done < destination.Length)
        {
            var at = inBlock + done;
            var first = at / sector;
            var present = (bits[first / 8] & (1 << (int)(first % 8))) != 0;
            var end = first + 1;
            var lastSector = (inBlock + destination.Length - 1) / sector;
            while (end <= lastSector && ((bits[end / 8] & (1 << (int)(end % 8))) != 0) == present)
            {
                end++;
            }

            var length = (int)Math.Min(destination.Length - done, end * sector - at);
            var piece = destination.Slice(done, length);
            if (present)
            {
                await member.ReadFileAsync(VhdxFormat.FileOffset(entry) + at, piece, cancellationToken).ConfigureAwait(false);
            }
            else if (index + 1 < _members.Length)
            {
                await ReadMemberAsync(index + 1, blockStart + at, piece, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                piece.Span.Clear();
            }

            done += length;
        }
    }

    private static string ParentHint(VhdxFile file) =>
        file.ParentLocator.TryGetValue("relative_path", out var relative) ? relative
        : file.ParentLocator.TryGetValue("absolute_win32_path", out var absolute) ? absolute
        : "no path given";

    private static List<DiskExtent> Merge(List<DiskExtent> extents)
    {
        extents.Sort((a, b) => a.Offset.CompareTo(b.Offset));
        var merged = new List<DiskExtent>();
        foreach (var extent in extents)
        {
            if (merged.Count > 0 && merged[^1].Offset + merged[^1].Length >= extent.Offset)
            {
                var last = merged[^1];
                merged[^1] = new DiskExtent(last.Offset, Math.Max(last.Offset + last.Length, extent.Offset + extent.Length) - last.Offset);
            }
            else
            {
                merged.Add(extent);
            }
        }

        return merged;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var member in _members)
        {
            await member.DisposeAsync().ConfigureAwait(false);
        }
    }
}
