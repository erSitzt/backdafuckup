using Backdafuckup.Core.DataMover;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Repository;
using Backdafuckup.Storage;

namespace Backdafuckup.DataMover.Tests;

/// <summary>
/// A mover that cuts, hashes and stores file content itself (a computer's agent, spec 2026-12-03-1937): the tree it names
/// by chunks is the tree the builder cuts from pieces, and it is only finished when every named chunk is in the repository.
/// </summary>
[Trait("Category", "Unit")]
public sealed class FileTreeChunkRefTests : IDisposable
{
    private const int ChunkSize = 64 * 1024;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bdfu-tree-chunkref-tests", Guid.NewGuid().ToString("N"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    /// <summary>A file as the walker reads it: data runs and holes (runs of zeros read as such).</summary>
    private sealed record Part(byte[]? Data, long Hole = 0);

    private static readonly (string Name, Part[] Parts)[] Files =
    [
        ("a-long.bin", [new(Random(3 * ChunkSize + 100, 1))]),
        ("b-small.txt", [new(Random(200, 2))]),
        ("c-exact.bin", [new(Random(2 * ChunkSize, 3))]),
        ("d-sparse.bin", [new(null, ChunkSize), new(Random(ChunkSize / 2, 4)), new(null, ChunkSize), new(new byte[10])]),
        ("e-empty", []),
        ("f-zeros.bin", [new(new byte[ChunkSize + (ChunkSize / 2)])]),
        ("g-same-as-a.bin", [new(Random(3 * ChunkSize + 100, 1))]),
    ];

    private static byte[] Random(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static TreeStat Stat(long size) => new(0x81A4, 0, 0, 1_000, 1_000, 7, 1, size);

    [Fact]
    public async Task Named_chunks_give_the_tree_the_builder_cuts_from_pieces_and_count_what_was_new()
    {
        await using var repository = await LocalDirectoryRepository.CreateAsync(_root, Ct, ChunkSize);
        var (fromPieces, _) = await BackupAsync(repository, chunks: null, Pieces);
        var (fromChunks, result) = await BackupAsync(repository, chunks: true, null);

        await using var a = await repository.OpenRestorePointAsync(fromPieces, Ct);
        await using var b = await repository.OpenRestorePointAsync(fromChunks, Ct);
        var expected = await EntriesAsync(a);
        var actual = await EntriesAsync(b);
        Assert.Equal(expected.Keys.Order(), actual.Keys.Order());
        foreach (var (path, entry) in expected)
        {
            // The same entry as the listing stores it: name, stat, flags, size and content (inline bytes or chunk ids).
            Assert.Equal(FileTreeListing.Serialize([entry]), FileTreeListing.Serialize([actual[path]]));
        }

        // The second run found all content in the repository (the first stored it): nothing new, the files' data deduplicated.
        Assert.Equal(0, result.NewBytes);
        Assert.True(result.DedupedBytes > 3 * ChunkSize, $"{result.DedupedBytes}");
        Assert.True(await RestoreEqualsAsync(b, "d-sparse.bin", Content(Files[3].Parts)));
    }

    [Fact]
    public async Task A_chunk_named_but_never_stored_or_named_wrongly_fails_the_tree()
    {
        await using var repository = await LocalDirectoryRepository.CreateAsync(_root, Ct, ChunkSize);

        // Named, offered, requested, never sent.
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => BackupAsync(repository, chunks: false, null));
        Assert.Contains("did not get", error.Message, StringComparison.Ordinal);
        Assert.Contains("a-long.bin", error.Message, StringComparison.Ordinal);

        // A chunk not at a boundary of the chunk size.
        var stream = new MemoryStream();
        var w = new MoverTreeWriter(stream);
        w.Header(new TreeStat(0x41ED, 0, 0, 1, 1, 1, 1, 0));
        w.FileStart("x"u8, Stat(ChunkSize + 1));
        w.Piece(new byte[] { 1 });
        w.ChunkRef(0, ChunkId.Compute(new byte[ChunkSize]), ChunkSize);
        stream.Position = 0;
        await using (var writer = repository.BeginWrite(Guid.CreateVersion7(), "tree-test", null))
        {
            error = await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await new FileTreeBuilder(writer, ChunkSize) { Chunks = new TreeChunkLedger(writer, ChunkSize) }.BuildAsync(stream, Ct));
            Assert.Contains("no boundary", error.Message, StringComparison.Ordinal);
        }

        // A tree whose builder takes no chunks.
        stream.Position = 0;
        await using (var writer = repository.BeginWrite(Guid.CreateVersion7(), "tree-test", null))
        {
            error = await Assert.ThrowsAsync<InvalidDataException>(async () => await new FileTreeBuilder(writer, ChunkSize).BuildAsync(stream, Ct));
            Assert.Contains("only as pieces", error.Message, StringComparison.Ordinal);
        }

        // Offered as one chunk, named as another.
        await using (var writer = repository.BeginWrite(Guid.CreateVersion7(), "tree-test", null))
        {
            var ledger = new TreeChunkLedger(writer, ChunkSize);
            await ledger.OfferAsync([new ChunkOffer(5, ChunkId.Compute([1, 2, 3]), 1, 3)], Ct);
            error = Assert.Throws<InvalidDataException>(() => ledger.Reference(5, ChunkId.Compute([4, 5, 6]), 3, "y"));
            Assert.Contains("offered it as", error.Message, StringComparison.Ordinal);
        }
    }

    /// <summary>The walker's stream as today: pieces and holes.</summary>
    private static void Pieces(MoverTreeWriter w)
    {
        w.Header(new TreeStat(0x41ED, 0, 0, 1, 1, 1, 1, 0));
        foreach (var (name, parts) in Files)
        {
            var length = parts.Sum(p => p.Data?.Length ?? p.Hole);
            w.FileStart(System.Text.Encoding.UTF8.GetBytes(name), Stat(length));
            foreach (var part in parts)
            {
                if (part.Data is { } data)
                {
                    w.Piece(data);
                }
                else
                {
                    w.Hole(part.Hole);
                }
            }

            w.FileEnd(TreeFileEnd.Complete, length, parts.Any(p => p.Data is null), racy: false);
        }

        w.End(Files.Length, 0);
    }

    private static byte[] Content(Part[] parts) => [.. parts.SelectMany(p => p.Data ?? new byte[p.Hole])];

    /// <summary>
    /// Builds a tree into a new restore point: from pieces (<paramref name="chunks"/> null), or named by chunks the way an agent
    /// cuts them, offering each and sending what the repository asks for (<paramref name="chunks"/> false: never sending it).
    /// </summary>
    private static async Task<(Guid Id, FileTreeBuilder.Result Result)> BackupAsync(LocalDirectoryRepository repository, bool? chunks, Action<MoverTreeWriter>? send)
    {
        var id = Guid.CreateVersion7();
        await using var writer = repository.BeginWrite(id, "tree-test", null);
        var ledger = chunks is null ? null : new TreeChunkLedger(writer, ChunkSize);
        var stream = new MemoryStream();
        var w = new MoverTreeWriter(stream);
        if (send is not null)
        {
            send(w);
        }
        else
        {
            await NamedAsync(w, ledger!, chunks == true);
        }

        stream.Position = 0;
        var result = await new FileTreeBuilder(writer, ChunkSize) { Previous = null, Chunks = ledger }.BuildAsync(stream, Ct);
        var index = await writer.WriteFileTreeIndexAsync("data", result.Root, Ct);
        await writer.CommitAsync(
            new RestorePointManifest
            {
                RestorePointId = id, RepositoryId = repository.Info.RepositoryId, CreatedUtc = DateTimeOffset.UtcNow, Kind = RestorePointKind.Full,
                Source = new ManifestSource(HypervisorKind.Kubernetes, "cluster", "tree-test", "tree-test", null), Vm = new VmDescriptor { VmId = "tree-test", Name = "tree-test" },
                Chunking = new ManifestChunking(ChunkSize, "sha256", "zstd"), Disks = [],
                FileTrees = [new ManifestFileTree { Key = "data", Name = "data", Index = index, RootLength = result.Root.DiskSize, Root = result.RootMeta, Stats = result.Stats }],
            },
            Ct);
        return (id, result);
    }

    /// <summary>The stream an agent sends: each file cut at the chunk size from its start, zeros as the zero id, small files inline.</summary>
    private static async Task NamedAsync(MoverTreeWriter w, TreeChunkLedger ledger, bool send)
    {
        long next = 0;
        w.Header(new TreeStat(0x41ED, 0, 0, 1, 1, 1, 1, 0));
        foreach (var (name, parts) in Files)
        {
            var content = Content(parts);
            w.FileStart(System.Text.Encoding.UTF8.GetBytes(name), Stat(content.Length));
            if (content.Length <= ChunkStreams.InlineLimit)
            {
                if (content.Length > 0)
                {
                    w.Piece(content);
                }
            }
            else
            {
                for (var offset = 0; offset < content.Length; offset += ChunkSize)
                {
                    var piece = content.AsMemory(offset, Math.Min(ChunkSize, content.Length - offset));
                    if (!piece.Span.ContainsAnyExcept((byte)0))
                    {
                        w.ChunkRef(0, ChunkId.Zero, piece.Length);
                        continue;
                    }

                    var chunk = next++;
                    var id = ChunkId.Compute(piece.Span);
                    w.ChunkRef(chunk, id, piece.Length);
                    foreach (var request in await ledger.OfferAsync([new ChunkOffer(chunk, id, 1, piece.Length)], Ct))
                    {
                        if (send)
                        {
                            var (buffer, length) = ChunkCodec.Encode(piece.Span, 3);
                            await ledger.ReceiveAsync(request.Chunk, id, buffer.AsMemory(0, length), Ct);
                        }
                    }
                }
            }

            w.FileEnd(TreeFileEnd.Complete, content.Length, parts.Any(p => p.Data is null), racy: false);
        }

        w.End(Files.Length, 0);
    }

    private static async Task<Dictionary<string, FileTreeEntry>> EntriesAsync(IRestorePointReader reader)
    {
        var root = await reader.ReadFileTreeIndexAsync("data", Ct);
        return FileTreeWalker.Enumerate(ChunkStreamRef.OfIds(root.DiskSize, root.Entries), reader.Chunks, ChunkSize).ToDictionary(e => e.Path, e => e.Entry);
    }

    private static async Task<bool> RestoreEqualsAsync(IRestorePointReader reader, string path, byte[] expected)
    {
        var entries = await EntriesAsync(reader);
        var entry = entries[path];
        return ChunkStreams.ReadAll(entry.Content!, reader.Chunks, ChunkSize).AsSpan().SequenceEqual(expected);
    }
}
