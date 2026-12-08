using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Backdafuckup.Agent.Core.Machine;

public enum FolderEntryKind
{
    File,
    Directory,

    /// <summary>A symbolic link or junction: recorded with its target, never followed.</summary>
    Link,
}

/// <summary>An entry of a volume's shadow copy as the platform sees it.</summary>
public sealed class FolderEntry
{
    public string Name { get; set; } = string.Empty;

    public FolderEntryKind Kind { get; set; }

    public long Size { get; set; }

    /// <summary>Last write time, nanoseconds since 1970.</summary>
    public long MtimeNs { get; set; }

    /// <summary>Change time (metadata or content), nanoseconds since 1970.</summary>
    public long CtimeNs { get; set; }

    /// <summary>The file system's id of the file (NTFS file id).</summary>
    public ulong FileId { get; set; }

    public long Links { get; set; } = 1;

    public string? LinkTarget { get; set; }

    /// <summary>A file whose content is only online (a OneDrive placeholder): never opened, so nothing is downloaded.</summary>
    public bool OnlineOnly { get; set; }
}

/// <summary>A volume's shadow copy, read file by file. Paths are relative to the volume's root, with "\" between names ("" is the root).</summary>
public interface IFolderSource : IDisposable
{
    FolderEntry Root();

    IReadOnlyList<FolderEntry> List(string path);

    Stream OpenRead(string path);
}

/// <summary>What a walk did.</summary>
public sealed class FolderTreeCounts
{
    public long Entries { get; set; }

    public long Files { get; set; }

    public long UnchangedFiles { get; set; }

    public long ReadBytes { get; set; }

    public long Issues { get; set; }

    /// <summary>Files read, by <see cref="TreeReadReason"/> (stamping walks only).</summary>
    public long[] ReadReasons { get; } = new long[7];

    /// <summary>How files were compared: "stamps", "size and times", "every file read".</summary>
    public string Comparison { get; set; } = "size and times";

    /// <summary>Loaded registry hives on the volume (read on every run with their files).</summary>
    public int Hives { get; set; }

    /// <summary>Files left out because their content is only online (<see cref="FolderEntry.OnlineOnly"/>), and their size.</summary>
    public long OnlineOnlyFiles { get; set; }

    public long OnlineOnlyBytes { get; set; }

    /// <summary>Up to three of them, relative to the volume's root.</summary>
    public List<string> OnlineOnlyExamples { get; } = new List<string>();
}

/// <summary>
/// Walks the chosen folders of a volume's shadow copy and writes its tree stream: from the root, only the folders on the way
/// to a chosen one and everything in it, minus the excluded names and paths. Entries come in the stream's canonical order
/// (sorted by their UTF-8 name bytes). A file the previous run has with the same size, times and id is sent as unchanged;
/// links are recorded, not followed; what cannot be read becomes an issue in the stream (the walk goes on).
/// <para>With <see cref="IFolderStamps"/> (spec 2026-12-04-1144-folder-change-detection) a file is unchanged only if its stamp
/// is the previous run's too; every read file says why it is read. Without comparable stamps in the previous run (none,
/// another kind or volume) every file is read once; a file system without stamps compares size and times, with a warning.</para>
/// <para>Files on the always-read list (the loaded registry hives with their files, and the job's masks) are read on every run.</para>
/// </summary>
public sealed class FolderTreeWalker
{
    private enum Comparison
    {
        /// <summary>Size, times and id (no stamping, or a file system without stamps).</summary>
        Times,

        /// <summary>Size, times, id and stamp.</summary>
        Stamps,

        /// <summary>Every file is read.</summary>
        All,
    }

    private static readonly TimeSpan HeartbeatEvery = TimeSpan.FromSeconds(10);

    private readonly IFolderSource _source;
    private readonly List<string[]> _chosen;
    private readonly List<Regex> _excludes;
    private readonly PreviousTree? _previous;
    private readonly TreeStreamWriter _writer;
    private readonly ITreeContent _content;
    private readonly FolderTreeCounts _counts = new FolderTreeCounts();
    private readonly byte[] _buffer = new byte[TreeStreamWriter.MaxPiece];
    private readonly Stopwatch _sinceHeartbeat = Stopwatch.StartNew();
    private readonly HashSet<ulong> _linkedIds = new HashSet<ulong>();
    private readonly IFolderStamps? _stamps;
    private readonly List<Regex> _alwaysMasks;
    private readonly HashSet<string> _hives = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private Comparison _comparison = Comparison.Times;
    private TreeReadReason _allReason;

    /// <param name="folders">The chosen folders relative to the volume's root ("Users\Alice"; "" for all of it).</param>
    /// <param name="excludeMasks">Names (<c>*.tmp</c>) or paths from the root (<c>Users\*\AppData\Local\Temp</c>), wildcards * and ?, case-insensitive.</param>
    /// <param name="content">Where file content goes: null for pieces and holes in the stream; a <see cref="TreeChunker"/> cuts it into chunks.</param>
    /// <param name="stamps">The source's stamps, when the server takes them; null: compare size and times only, as older agents do.</param>
    /// <param name="alwaysReadMasks">Files read on every run (masks as <paramref name="excludeMasks"/>), besides the loaded registry hives the source names.</param>
    public FolderTreeWalker(
        IFolderSource source, IEnumerable<string> folders, IEnumerable<string> excludeMasks, PreviousTree? previous, TreeStreamWriter writer, ITreeContent? content = null,
        IFolderStamps? stamps = null, IEnumerable<string>? alwaysReadMasks = null)
    {
        _stamps = stamps;
        _alwaysMasks = (alwaysReadMasks ?? Array.Empty<string>()).Where(m => !string.IsNullOrWhiteSpace(m)).Select(Mask).ToList();
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _chosen = folders.Select(f => Split(f)).ToList();
        _excludes = excludeMasks.Where(m => !string.IsNullOrWhiteSpace(m)).Select(Mask).ToList();
        _previous = previous;
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _content = content ?? new PieceContent(writer);
    }

    public FolderTreeCounts Walk(CancellationToken cancellationToken)
    {
        _writer.Header(Stat(_source.Root()));
        string? hivesRemark = null;
        if (_source is IFolderAlwaysRead always)
        {
            var known = always.AlwaysRead;
            _hives.UnionWith(known.Hives);
            hivesRemark = known.Remark;
            _counts.Hives = _hives.Count;
        }

        if (_stamps is not null)
        {
            ChooseComparison(_stamps.Stamps, hivesRemark);
        }

        WalkFolder(new List<string>(), cancellationToken);
        _content.Finish();
        _writer.End(_counts.Entries, _counts.ReadBytes);
        return _counts;
    }

    /// <summary>How this run compares files with the previous one, told to the server (<c>N</c>) with what to log.</summary>
    private void ChooseComparison(FolderStampInfo info, string? hivesRemark)
    {
        string warning = string.Empty, note = info.Remark ?? string.Empty;
        if (!string.IsNullOrEmpty(hivesRemark))
        {
            note = Sentence(note, $"the loaded registry hives are not known ({hivesRemark}); they are compared like other files.");
        }

        if (info.Kind.Length == 0)
        {
            if (info.ReadAll)
            {
                _comparison = Comparison.All;
                _allReason = TreeReadReason.Unstamped;
                warning = $"the files' records cannot be read ({info.Missing ?? "no reason given"}); every file is read.";
            }
            else
            {
                _comparison = Comparison.Times;
                warning = $"{info.Missing ?? "the file system keeps no file records"}: files are compared by size and times only; " +
                          "content written without new times is found only when every file is read.";
            }
        }
        else if (_previous is not null && !(_previous.Stamped && _previous.StampKind == info.Kind && _previous.StampIdentity == info.Identity))
        {
            _comparison = Comparison.All;
            _allReason = TreeReadReason.Uncompared;
            note = Sentence(note, _previous.Stamped && _previous.StampKind.Length > 0
                ? $"the previous run's stamps are of another kind or volume ({_previous.StampKind} {_previous.StampIdentity}, now {info.Kind} {info.Identity}); every file is read once."
                : "the previous run kept no stamps of the files; every file is read once to take them.");
        }
        else
        {
            _comparison = Comparison.Stamps;
        }

        _counts.Comparison = _comparison switch
        {
            Comparison.Stamps => $"size, times and stamps ({info.Kind})",
            Comparison.All => "every file read",
            _ => "size and times",
        };
        _writer.ChangeDetection(info.Kind, info.Identity, warning, note);
    }

    private static string Sentence(string first, string second) => first.Length == 0 ? second : first.TrimEnd('.') + "; " + second;

    /// <summary>A path's names, without an empty one: "Users\Alice\" → [Users, Alice].</summary>
    public static string[] Split(string path) => (path ?? string.Empty).Replace('/', '\\').Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);

    private void WalkFolder(List<string> path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var relative = string.Join("\\", path);
        IReadOnlyList<FolderEntry> entries;
        try
        {
            entries = _source.List(relative);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            // The folder was entered already: its content stays empty, with the reason in the stream.
            Issue(path.Count == 0 ? string.Empty : path[path.Count - 1], $"cannot list the folder: {ex.Message}");
            return;
        }

        var all = Selected(path);
        foreach (var entry in entries.OrderBy(e => Encoding.UTF8.GetBytes(e.Name), ByteOrder.Instance))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var child = new List<string>(path) { entry.Name };
            var childPath = string.Join("\\", child);
            if (!all && !OnTheWay(child))
            {
                continue;
            }

            if (Excluded(childPath))
            {
                continue;
            }

            if (entry.Kind == FolderEntryKind.File && entry.OnlineOnly)
            {
                // Its content is in the cloud: reading it could download it, so it is left out and counted.
                _counts.OnlineOnlyFiles++;
                _counts.OnlineOnlyBytes += entry.Size;
                if (_counts.OnlineOnlyExamples.Count < 3)
                {
                    _counts.OnlineOnlyExamples.Add(childPath);
                }

                continue;
            }

            Heartbeat(childPath);
            var name = Encoding.UTF8.GetBytes(entry.Name);
            _counts.Entries++;
            switch (entry.Kind)
            {
                case FolderEntryKind.Directory:
                    _writer.Enter(name, Stat(entry));
                    WalkFolder(child, cancellationToken);
                    _writer.Leave();
                    break;
                case FolderEntryKind.Link:
                    _writer.Symlink(name, Stat(entry), Encoding.UTF8.GetBytes(entry.LinkTarget ?? string.Empty));
                    break;
                default:
                    WriteFile(child, childPath, entry, name, cancellationToken);
                    break;
            }
        }
    }

    private void WriteFile(List<string> path, string relative, FolderEntry entry, byte[] name, CancellationToken cancellationToken)
    {
        var stat = Stat(entry);
        _counts.Files++;
        if (entry.Links > 1 && entry.FileId != 0 && !_linkedIds.Add(entry.FileId))
        {
            _writer.HardLink(name, stat);
            return;
        }

        byte[]? stamp = null;
        var reason = TreeReadReason.None;
        var always = AlwaysRead(relative);
        if (_stamps is null)
        {
            if (!always && _previous is not null && _previous.TryGet(PreviousTree.Join(path.Take(path.Count - 1).ToList(), entry.Name), out var before) && before.Matches(stat))
            {
                _writer.Unchanged(name, stat);
                _counts.UnchangedFiles++;
                return;
            }
        }
        else
        {
            stamp = _comparison == Comparison.Times && _stamps.Stamps.Kind.Length == 0 ? null : _stamps.Stamp(relative, entry);
            var before = default(PreviousTreeFile);
            var known = _previous is not null && _previous.TryGet(PreviousTree.Join(path.Take(path.Count - 1).ToList(), entry.Name), out before);
            reason = !known ? TreeReadReason.New
                : _comparison == Comparison.All ? _allReason
                : !before.Matches(stat) ? TreeReadReason.Changed
                : _comparison == Comparison.Times ? (always ? TreeReadReason.Always : TreeReadReason.None)
                : stamp is null ? TreeReadReason.Unstamped
                : !before.SameStamp(stamp) ? TreeReadReason.Record
                : always ? TreeReadReason.Always
                : TreeReadReason.None;
            if (reason == TreeReadReason.None)
            {
                if (stamp is null)
                {
                    _writer.Unchanged(name, stat);
                }
                else
                {
                    _writer.Unchanged(name, stat, stamp);
                }

                _counts.UnchangedFiles++;
                return;
            }
        }

        Stream stream;
        try
        {
            stream = _source.OpenRead(relative);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Issue(entry.Name, $"cannot open the file: {ex.Message}");
            return;
        }

        using (stream)
        {
            if (_stamps is null)
            {
                _writer.FileStart(name, stat);
            }
            else
            {
                _writer.FileStart(name, stat, stamp, reason);
                _counts.ReadReasons[(int)reason]++;
            }

            _content.Start();
            long length = 0;
            var holes = false;
            try
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var read = Fill(stream);
                    if (read == 0)
                    {
                        break;
                    }

                    if (AllZero(read))
                    {
                        _content.Hole(read);
                        holes = true;
                    }
                    else
                    {
                        _content.Data(_buffer, read);
                    }

                    length += read;
                    _counts.ReadBytes += read;
                    Heartbeat(relative);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _content.Abort();
                _writer.FileAbort($"reading failed after {length} bytes: {ex.Message}");
                _counts.Issues++;
                return;
            }

            // A shadow copy does not change: what was read is the file, unless it is shorter than its size said.
            _content.End();
            _writer.FileEnd(length < entry.Size ? TreeFileEndKind.Short : TreeFileEndKind.Complete, length, holes, racy: false);
        }
    }

    private int Fill(Stream stream)
    {
        var total = 0;
        while (total < _buffer.Length)
        {
            var read = stream.Read(_buffer, total, _buffer.Length - total);
            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    private bool AllZero(int count)
    {
        for (var i = 0; i < count; i++)
        {
            if (_buffer[i] != 0)
            {
                return false;
            }
        }

        return true;
    }

    private void Issue(string name, string reason)
    {
        _writer.Issue(Encoding.UTF8.GetBytes(name), reason);
        _counts.Issues++;
    }

    private void Heartbeat(string path)
    {
        if (_sinceHeartbeat.Elapsed >= HeartbeatEvery)
        {
            _writer.Heartbeat(_counts.Entries, _counts.ReadBytes, path);
            _sinceHeartbeat.Restart();
        }
    }

    /// <summary>Whether everything below <paramref name="path"/> is chosen (it is a chosen folder or inside one).</summary>
    private bool Selected(List<string> path) => _chosen.Any(chosen => chosen.Length <= path.Count && StartsWith(path, chosen));

    /// <summary>Whether the entry is chosen, inside a chosen folder, or a folder on the way to one.</summary>
    private bool OnTheWay(List<string> path) => _chosen.Any(chosen => StartsWith(path, chosen) || (chosen.Length > path.Count && StartsWith(chosen, path)));

    private static bool StartsWith(IReadOnlyList<string> path, IReadOnlyList<string> prefix)
    {
        if (prefix.Count > path.Count)
        {
            return false;
        }

        for (var i = 0; i < prefix.Count; i++)
        {
            if (!string.Equals(path[i], prefix[i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private bool Excluded(string path) => _excludes.Any(mask => mask.IsMatch(path));

    /// <summary>A file read on every run: a loaded hive or a file of one, or one the job's always-read masks name.</summary>
    private bool AlwaysRead(string path) => RegistryHives.Covers(_hives, path) || _alwaysMasks.Any(mask => mask.IsMatch(path));

    /// <summary>
    /// A mask as a regex over the path from the root: it matches the path's end at a name boundary, so <c>*.tmp</c> leaves
    /// out every such file and <c>AppData\Local\Temp</c> that folder in every profile. * is any run of characters within a
    /// name, ? one character.
    /// </summary>
    private static Regex Mask(string mask)
    {
        var escaped = Regex.Escape(mask.Trim().Replace('/', '\\').Trim('\\')).Replace("\\*", "[^\\\\]*").Replace("\\?", "[^\\\\]");
        return new Regex("(?:^|\\\\)" + escaped + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static TreeEntryStat Stat(FolderEntry entry) => new TreeEntryStat
    {
        Mode = entry.Kind switch
        {
            FolderEntryKind.Directory => TreeEntryStat.DirectoryMode,
            FolderEntryKind.Link => TreeEntryStat.SymlinkMode,
            _ => TreeEntryStat.FileMode,
        },
        MtimeNs = entry.MtimeNs,
        CtimeNs = entry.CtimeNs,
        Inode = entry.FileId,
        Links = Math.Max(1, entry.Links),
        Size = entry.Kind == FolderEntryKind.File ? entry.Size : 0,
    };

    /// <summary>The stream's order of names: by their UTF-8 bytes.</summary>
    private sealed class ByteOrder : IComparer<byte[]>
    {
        public static ByteOrder Instance { get; } = new ByteOrder();

        public int Compare(byte[]? x, byte[]? y)
        {
            if (x is null || y is null)
            {
                return x is null ? (y is null ? 0 : -1) : 1;
            }

            var n = Math.Min(x.Length, y.Length);
            for (var i = 0; i < n; i++)
            {
                if (x[i] != y[i])
                {
                    return x[i].CompareTo(y[i]);
                }
            }

            return x.Length.CompareTo(y.Length);
        }
    }
}
