using System.Security.Cryptography;
using System.Text;
using Backdafuckup.Agent.Core.Machine;
using Backdafuckup.Core.DataMover;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Repository;
using Backdafuckup.Storage;
using ServerReason = Backdafuckup.Core.DataMover.TreeReadReason;

namespace Backdafuckup.DataMover.Tests;

/// <summary>
/// The agent's folder walk with stamps (spec 2026-12-04-1144-folder-change-detection) through the server's builder and back
/// as the previous tree: a file written with the same size and times is read again because its stamp changed.
/// </summary>
[Trait("Category", "Unit")]
public sealed class StampedFolderTreeTests : IDisposable
{
    private const int ChunkSize = 64 * 1024;
    private const long Time = 1_763_000_000_000_000_000;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bdfu-stamped-tree-tests", Guid.NewGuid().ToString("N"));
    private readonly Source _source = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task A_hive_written_without_new_times_is_read_again_and_everything_else_is_taken_over()
    {
        await using var repository = await LocalDirectoryRepository.CreateAsync(_root, Ct, ChunkSize);
        _source.Files["Users\\Alice\\NTUSER.DAT"] = ("hive, version 1"u8.ToArray(), 501, 0);
        _source.Files["Users\\Alice\\a.txt"] = ("a"u8.ToArray(), 502, 0);

        var (first, built) = await BackupAsync(repository, null);
        Assert.Equal(2, built.ReadReasons[ServerReason.New]);
        Assert.Equal(new ManifestChangeDetection(FolderStamps.NtfsRecord, "SERIAL/JOURNAL"), new ManifestChangeDetection(built.ChangeDetection!.Kind, built.ChangeDetection.Identity));

        var (second, unchanged) = await BackupAsync(repository, first);
        Assert.Equal(2, unchanged.Stats.UnchangedFiles);
        Assert.Empty(unchanged.ReadReasons);

        _source.Files["Users\\Alice\\NTUSER.DAT"] = ("hive, version 2"u8.ToArray(), 501, 1);
        var (third, changed) = await BackupAsync(repository, second);
        Assert.Equal(1, changed.Stats.UnchangedFiles);
        Assert.Equal(1, changed.ReadReasons[ServerReason.Record]);
        Assert.Equal(new[] { "Users/Alice/NTUSER.DAT" }, changed.RecordChanged);
        await using var reader = await repository.OpenRestorePointAsync(third.Id, Ct);
        var root = await reader.ReadFileTreeIndexAsync("C", Ct);
        var hive = FileTreeWalker.Enumerate(ChunkStreamRef.OfIds(root.DiskSize, root.Entries), reader.Chunks, ChunkSize).Single(e => e.Path.EndsWith("NTUSER.DAT", StringComparison.Ordinal));
        Assert.Equal("hive, version 2"u8.ToArray(), ChunkStreams.ReadAll(hive.Entry.Content!, reader.Chunks, ChunkSize));
        Assert.NotNull(hive.Entry.Stamp);
    }

    [Fact]
    public void A_file_only_online_is_neither_opened_nor_in_the_tree_but_counted_with_an_example()
    {
        _source.Files["Docs\\offer.docx"] = ("offer"u8.ToArray(), 701, 0);
        _source.Files["Docs\\film.mp4"] = (new byte[5000], 702, 0);
        _source.Files["Docs\\Old\\scan.pdf"] = (new byte[700], 703, 0);
        _source.OnlineOnly.Add("Docs\\film.mp4");
        _source.OnlineOnly.Add("Docs\\Old\\scan.pdf");

        using var stream = new MemoryStream();
        var counts = new FolderTreeWalker(_source, [string.Empty], [], null, new TreeStreamWriter(stream), null, _source, null).Walk(Ct);
        Assert.Equal(1, counts.Files);
        Assert.Equal(2, counts.OnlineOnlyFiles);
        Assert.Equal(5700, counts.OnlineOnlyBytes);
        Assert.Equal(["Docs\\film.mp4", "Docs\\Old\\scan.pdf"], counts.OnlineOnlyExamples.Order());
    }

    [Fact]
    public async Task Stamps_of_another_volume_or_none_make_the_walk_read_every_file_once_and_FAT_compares_times_with_a_warning()
    {
        await using var repository = await LocalDirectoryRepository.CreateAsync(_root, Ct, ChunkSize);
        _source.Files["a.txt"] = ("a"u8.ToArray(), 601, 0);
        _source.Files["b.txt"] = ("b"u8.ToArray(), 602, 0);
        var (first, _) = await BackupAsync(repository, null);

        _source.Identity = "OTHER/JOURNAL";
        var (second, other) = await BackupAsync(repository, first);
        Assert.Equal(2, other.ReadReasons[ServerReason.Uncompared]);
        Assert.Contains("another kind or volume", other.ChangeDetection!.Note, StringComparison.Ordinal);

        _source.Kind = string.Empty;
        var (_, fat) = await BackupAsync(repository, second);
        Assert.Equal(2, fat.Stats.UnchangedFiles);
        Assert.Contains("files are compared by size and times only", fat.ChangeDetection!.Warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Loaded_hives_with_their_files_and_masked_files_are_read_on_every_run_and_the_rest_is_taken_over()
    {
        await using var repository = await LocalDirectoryRepository.CreateAsync(_root, Ct, ChunkSize);
        _source.Files["Users\\Alice\\NTUSER.DAT"] = ("hive"u8.ToArray(), 701, 0);
        _source.Files["Users\\Alice\\ntuser.dat.LOG1"] = ("log"u8.ToArray(), 702, 0);
        _source.Files["Users\\Alice\\ntuser.ini"] = ("ini"u8.ToArray(), 703, 0);
        _source.Files["Users\\Alice\\Mail\\inbox.pst"] = ("mail"u8.ToArray(), 704, 0);
        _source.Files["Users\\Bob\\NTUSER.DAT"] = ("not loaded"u8.ToArray(), 705, 0);
        _source.Hives.Add("Users\\Alice\\NTUSER.DAT");
        string[] masks = ["*.pst"];

        var (first, _) = await BackupAsync(repository, null, masks);
        var (_, second) = await BackupAsync(repository, first, masks);

        // Nothing changed: the hive, its log and the mail store are read anyway; ntuser.ini and Bob's unloaded hive are not.
        Assert.Equal(3, second.ReadReasons[ServerReason.Always]);
        Assert.Equal(2, second.Stats.UnchangedFiles);
        Assert.Single(second.ReadReasons);

        // So also on a file system without stamps, which compares size and times only.
        _source.Kind = string.Empty;
        var (_, fat) = await BackupAsync(repository, first, masks);
        Assert.Equal(3, fat.ReadReasons[ServerReason.Always]);
        Assert.Equal(2, fat.Stats.UnchangedFiles);
    }

    [Fact]
    public async Task The_diff_of_two_trees_lists_exactly_the_files_whose_content_was_added_changed_or_removed()
    {
        await using var repository = await LocalDirectoryRepository.CreateAsync(_root, Ct, ChunkSize);
        _source.Files["a.txt"] = ("a"u8.ToArray(), 801, 0);
        _source.Files["b.txt"] = ("b"u8.ToArray(), 802, 0);
        _source.Files["sub\\c.txt"] = ("c"u8.ToArray(), 803, 0);
        _source.Files["sub\\deep\\d.txt"] = ("d"u8.ToArray(), 804, 0);
        _source.Files["hive.DAT"] = ("hive"u8.ToArray(), 805, 0);
        string[] masks = ["*.DAT"];
        var (first, _) = await BackupAsync(repository, null, masks);

        // a.txt written anew, b.txt gone, sub\e.txt new; the hive is read again with the same content (not a change).
        _source.Files["a.txt"] = ("A"u8.ToArray(), 801, 1);
        _source.Files.Remove("b.txt");
        _source.Files["sub\\e.txt"] = ("e"u8.ToArray(), 806, 0);
        var (second, built) = await BackupAsync(repository, first, masks);
        Assert.Equal(1, built.ReadReasons[ServerReason.Always]);

        await using var older = await repository.OpenRestorePointAsync(first.Id, Ct);
        await using var newer = await repository.OpenRestorePointAsync(second.Id, Ct);
        var before = await older.ReadFileTreeIndexAsync("C", Ct);
        var after = await newer.ReadFileTreeIndexAsync("C", Ct);
        var changes = FileTreeDiff.Compare(
            ChunkStreamRef.OfIds(before.DiskSize, before.Entries), older.Chunks, ChunkSize, ChunkStreamRef.OfIds(after.DiskSize, after.Entries), newer.Chunks, ChunkSize).ToList();

        Assert.Equal(new[] { ("a.txt", FileTreeChangeKind.Changed), ("b.txt", FileTreeChangeKind.Removed), ("sub/e.txt", FileTreeChangeKind.Added) }, changes.Select(c => (c.Path, c.Kind)));
        Assert.Empty(FileTreeDiff.Compare(ChunkStreamRef.OfIds(after.DiskSize, after.Entries), newer.Chunks, ChunkSize, ChunkStreamRef.OfIds(after.DiskSize, after.Entries), newer.Chunks, ChunkSize));
        Assert.Equal(5, FileTreeDiff.Compare(null, older.Chunks, ChunkSize, ChunkStreamRef.OfIds(after.DiskSize, after.Entries), newer.Chunks, ChunkSize).Count(c => c.Kind == FileTreeChangeKind.Added));
    }

    /// <summary>One run: the agent's walk (against the previous restore point's tree, served as BDFUPRV2) into a new restore point.</summary>
    private async Task<((Guid Id, ManifestChangeDetection? Detection) Point, FileTreeBuilder.Result Result)> BackupAsync(
        LocalDirectoryRepository repository, (Guid Id, ManifestChangeDetection? Detection)? before, IEnumerable<string>? alwaysRead = null)
    {
        FileTreeBase? previousTree = null;
        PreviousTree? previous = null;
        IRestorePointReader? baseReader = null;
        if (before is { } point)
        {
            baseReader = await repository.OpenRestorePointAsync(point.Id, Ct);
            var root = await baseReader.ReadFileTreeIndexAsync("C", Ct);
            previousTree = new FileTreeBase(ChunkStreamRef.OfIds(root.DiskSize, root.Entries), baseReader.Chunks, ChunkSize, point.Id, point.Detection);
            using var served = new MemoryStream();
            await previousTree.WriteStampedAsync(served, Ct);
            served.Position = 0;
            previous = PreviousTree.Read(served);
        }

        try
        {
            using var stream = new MemoryStream();
            new FolderTreeWalker(_source, [string.Empty], [], previous, new TreeStreamWriter(stream), null, _source, alwaysRead).Walk(Ct);
            stream.Position = 0;

            var id = Guid.CreateVersion7();
            await using var writer = repository.BeginWrite(id, "stamps-test", null);
            var result = await new FileTreeBuilder(writer, ChunkSize) { Previous = previousTree }.BuildAsync(stream, Ct);
            var index = await writer.WriteFileTreeIndexAsync("C", result.Root, Ct);
            var detection = result.ChangeDetection is { } d ? new ManifestChangeDetection(d.Kind, d.Identity) : null;
            await writer.CommitAsync(
                new RestorePointManifest
                {
                    RestorePointId = id, RepositoryId = repository.Info.RepositoryId, CreatedUtc = DateTimeOffset.UtcNow, Kind = RestorePointKind.Full,
                    Source = new ManifestSource(HypervisorKind.Kubernetes, "computer", "stamps-test", "stamps-test", null), Vm = new VmDescriptor { VmId = "stamps-test", Name = "stamps-test" },
                    Chunking = new ManifestChunking(ChunkSize, "sha256", "zstd"), Disks = [],
                    FileTrees = [new ManifestFileTree { Key = "C", Name = "C", Index = index, RootLength = result.Root.DiskSize, Root = result.RootMeta, Stats = result.Stats, ChangeDetection = detection }],
                },
                Ct);
            return ((id, detection), result);
        }
        finally
        {
            if (baseReader is not null)
            {
                await baseReader.DisposeAsync();
            }
        }
    }

    /// <summary>A volume in memory whose files' stamps follow their journal number, as a file record's digest does.</summary>
    private sealed class Source : IFolderSource, IFolderStamps, IFolderAlwaysRead
    {
        public HashSet<string> Hives { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Files whose content is only online: opening one fails the test, as it would download it.</summary>
        public HashSet<string> OnlineOnly { get; } = new(StringComparer.OrdinalIgnoreCase);

        public FolderAlwaysRead AlwaysRead => new() { Hives = Hives };

        public Dictionary<string, (byte[] Content, ulong Id, long Usn)> Files { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string Kind { get; set; } = FolderStamps.NtfsRecord;

        public string Identity { get; set; } = "SERIAL/JOURNAL";

        public FolderStampInfo Stamps => Kind.Length == 0
            ? new FolderStampInfo { Missing = "the file system of the volume is FAT32, which keeps no file records to compare" }
            : new FolderStampInfo { Kind = Kind, Identity = Identity };

        public byte[]? Stamp(string path, FolderEntry entry) => SHA256.HashData(Encoding.UTF8.GetBytes($"{path}|{Files[path].Usn}"))[..FolderStamps.Length];

        public FolderEntry Root() => new() { Name = string.Empty, Kind = FolderEntryKind.Directory, MtimeNs = Time };

        public IReadOnlyList<FolderEntry> List(string path)
        {
            var prefix = path.Length == 0 ? string.Empty : path + "\\";
            var entries = new Dictionary<string, FolderEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var (full, file) in Files.Where(f => f.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            {
                var rest = full[prefix.Length..];
                var slash = rest.IndexOf('\\', StringComparison.Ordinal);
                entries[slash >= 0 ? rest[..slash] : rest] = slash >= 0
                    ? new FolderEntry { Name = rest[..slash], Kind = FolderEntryKind.Directory, MtimeNs = Time }
                    : new FolderEntry { Name = rest, Kind = FolderEntryKind.File, Size = file.Content.Length, MtimeNs = Time, CtimeNs = Time, FileId = file.Id, OnlineOnly = OnlineOnly.Contains(full) };
            }

            return [.. entries.Values];
        }

        public Stream OpenRead(string path) => OnlineOnly.Contains(path)
            ? throw new InvalidOperationException($"{path} is only online; opening it would download it.")
            : new MemoryStream(Files[path].Content, writable: false);

        public void Dispose()
        {
        }
    }
}
