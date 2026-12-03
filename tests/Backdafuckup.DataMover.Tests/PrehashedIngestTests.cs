using System.Buffers;
using System.Security.Cryptography;
using Backdafuckup.Core.DataMover;
using Backdafuckup.Core.Extents;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Repository;
using Backdafuckup.Storage;

namespace Backdafuckup.DataMover.Tests;

/// <summary>
/// "Hash first" (computers): the source offers chunks by their hash and sends only what is asked for; the ingest keeps
/// unchanged and known chunks without a transfer, checks what arrives, and refuses an incomplete or lying source.
/// </summary>
[Trait("Category", "Unit")]
public sealed class PrehashedIngestTests : IDisposable
{
    private const int ChunkSize = 1024 * 1024;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bdfu-prehashed-tests", Guid.NewGuid().ToString("N"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task A_full_then_an_incremental_send_only_new_chunks_and_restore_bit_identical()
    {
        await using var repo = await LocalDirectoryRepository.CreateAsync(_root, Ct, ChunkSize);
        var content = Content(40, zeroChunks: [3, 4, 5, 20]);
        content[^1] = 1; // the short last chunk holds data

        var full = await BackupAsync(repo, new FakeSource(content), null);
        Assert.Equal(DiskBackupMode.Full, full.Result.Stats.Mode);
        Assert.Equal(36, full.Source.Uploaded);
        Assert.Equal(4, full.Result.Counters.ZeroChunks);
        Assert.Equal(Sha(content), Sha(await RestoreAsync(repo, full.RestorePointId)));

        // Two chunks change, one becomes zero; the rest is offered again with the same ids.
        RandomNumberGenerator.Fill(content.AsSpan(7 * ChunkSize, 100));
        RandomNumberGenerator.Fill(content.AsSpan(30 * ChunkSize + 5000, 100));
        content.AsSpan(12 * ChunkSize, ChunkSize).Clear();
        var incremental = await BackupAsync(repo, new FakeSource(content), full);
        Assert.Equal(DiskBackupMode.HashCompare, incremental.Result.Stats.Mode);
        Assert.Equal(2, incremental.Source.Uploaded - incremental.Source.Audited);
        Assert.Equal(2, incremental.Result.Counters.NewChunks);
        Assert.Equal(33, incremental.Result.Stats.UnchangedChunks);
        Assert.Equal(5, incremental.Result.Counters.ZeroChunks);
        Assert.Equal(content.LongLength - (7L * ChunkSize), incremental.Result.Counters.UnchangedBytes);
        Assert.InRange(incremental.Source.Audited, 1, DiskBackupPipeline.AuditChunks);
        Assert.Equal(Sha(content), Sha(await RestoreAsync(repo, incremental.RestorePointId)));
    }

    [Fact]
    public async Task Chunks_the_repository_holds_are_not_sent_and_survive_a_garbage_collection_before_the_commit()
    {
        await using var repo = await LocalDirectoryRepository.CreateAsync(_root, Ct, ChunkSize);
        var content = Content(12, zeroChunks: []);
        var other = await BackupAsync(repo, new FakeSource(content), null);

        // The first restore point goes away; its chunks stay until a GC. A second computer with the same data offers them now.
        await repo.DeleteRestorePointAsync(other.RestorePointId, Ct);
        var id = Guid.CreateVersion7();
        await using (var writer = repo.BeginWrite(id, "computer-b", null))
        {
            var source = new FakeSource(content);
            var result = await RunAsync(writer, source, null);
            Assert.Equal(source.Audited, source.Uploaded);
            Assert.Equal(12, result.Counters.DedupedChunks);

            // GC between the offers and the commit: the offered chunks are protected for this writer.
            await repo.CollectGarbageAsync(null, Ct);
            await CommitAsync(repo, writer, id, result, null);
        }

        Assert.Equal(Sha(content), Sha(await RestoreAsync(repo, id)));
    }

    [Fact]
    public async Task A_source_that_names_a_changed_chunk_by_its_old_hash_is_caught_by_the_audit()
    {
        await using var repo = await LocalDirectoryRepository.CreateAsync(_root, Ct, ChunkSize);
        var content = Content(8, zeroChunks: []);
        var full = await BackupAsync(repo, new FakeSource(content), null);

        // Chunk 3 changes, but the source still names it by the old hash (a bug hashing the wrong buffer). With 8 chunks every
        // matching chunk is audited, so its content arrives and does not match the name.
        var oldId = ChunkId.Compute(content.AsSpan(3 * ChunkSize, ChunkSize));
        RandomNumberGenerator.Fill(content.AsSpan(3 * ChunkSize, ChunkSize));
        var liar = new FakeSource(content) { Lie = (chunk, id) => chunk == 3 ? oldId : id };
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => BackupAsync(repo, liar, full));
        Assert.Contains("hashes wrongly", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_new_chunk_whose_content_does_not_match_its_name_is_refused()
    {
        await using var repo = await LocalDirectoryRepository.CreateAsync(_root, Ct, ChunkSize);
        var content = Content(4, zeroChunks: []);
        var liar = new FakeSource(content) { Lie = (chunk, id) => chunk == 2 ? ChunkId.Compute([1, 2, 3]) : id };
        await Assert.ThrowsAsync<ChunkCorruptException>(() => BackupAsync(repo, liar, null));
    }

    [Theory]
    [InlineData("skip-offer", "never offered")]
    [InlineData("skip-upload", "never sent")]
    public async Task An_incomplete_disk_fails(string fault, string message)
    {
        await using var repo = await LocalDirectoryRepository.CreateAsync(_root, Ct, ChunkSize);
        var source = new FakeSource(Content(6, zeroChunks: [])) { SkipOffer = fault == "skip-offer" ? 4 : -1, SkipUpload = fault == "skip-upload" ? 1 : -1 };
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => BackupAsync(repo, source, null));
        Assert.Contains(message, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Offering_a_chunk_again_is_harmless_but_with_other_content_it_fails()
    {
        await using var repo = await LocalDirectoryRepository.CreateAsync(_root, Ct, ChunkSize);
        var content = Content(4, zeroChunks: [1]);
        var twice = await BackupAsync(repo, new FakeSource(content) { OfferTwice = true }, null);
        Assert.Equal(Sha(content), Sha(await RestoreAsync(repo, twice.RestorePointId)));

        await using var writer = repo.BeginWrite(Guid.CreateVersion7(), "vm", null);
        var sink = await Assert.ThrowsAsync<InvalidDataException>(() => RunAsync(writer, new FakeSource(content) { Conflict = true }, null));
        Assert.Contains("offered twice with different content", sink.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Chunks_the_source_stored_itself_count_once_the_repository_holds_them_and_the_others_are_sent_again()
    {
        // A computer's agent that sends its chunks to the repository's proxy (spec 2026-12-03-1937) reports what was stored;
        // one the repository does not hold (here: "stored" without reaching it) is asked for again.
        await using var repo = await LocalDirectoryRepository.CreateAsync(_root, Ct, ChunkSize);
        var content = Content(10, zeroChunks: [2]);
        var source = new FakeSource(content) { StoresItself = true, LoseStored = 6 };
        var full = await BackupAsync(repo, source, null);
        Assert.Equal([6L], source.Missing);
        Assert.Equal(9, full.Result.Counters.NewChunks);
        Assert.True(full.Result.Counters.StoredBytes > 0);
        Assert.Equal(Sha(content), Sha(await RestoreAsync(repo, full.RestorePointId)));

        // The incremental: chunks the repository held already count as deduplicated, not as new.
        RandomNumberGenerator.Fill(content.AsSpan(4 * ChunkSize, 100));
        var incremental = await BackupAsync(repo, new FakeSource(content) { StoresItself = true }, full);
        Assert.Equal(1, incremental.Result.Counters.NewChunks);
        Assert.Equal(Sha(content), Sha(await RestoreAsync(repo, incremental.RestorePointId)));

        // A chunk reported that was not asked for is refused.
        await using var writer = repo.BeginWrite(Guid.CreateVersion7(), "vm", null);
        var refused = await Assert.ThrowsAsync<InvalidDataException>(() => RunAsync(writer, new FakeSource(content) { StoresItself = true, ReportUnrequested = true }, null));
        Assert.Contains("was reported as stored, but was not requested", refused.Message, StringComparison.Ordinal);
    }

    private static byte[] Content(int chunks, int[] zeroChunks)
    {
        var content = new byte[(chunks * (long)ChunkSize) - 12345];
        RandomNumberGenerator.Fill(content);
        foreach (var chunk in zeroChunks)
        {
            content.AsSpan(chunk * ChunkSize, ChunkSize).Clear();
        }

        return content;
    }

    private sealed record Backup(Guid RestorePointId, DiskBackupResult Result, FakeSource Source);

    private static async Task<Backup> BackupAsync(LocalDirectoryRepository repo, FakeSource source, Backup? baseline)
    {
        var id = Guid.CreateVersion7();
        using var pin = baseline is null ? null : repo.Pin(baseline.RestorePointId);
        await using var writer = repo.BeginWrite(id, "vm", pin);
        var result = await RunAsync(writer, source, baseline?.Result.Index);
        await CommitAsync(repo, writer, id, result, baseline);
        return new Backup(id, result, source);
    }

    private static Task<DiskBackupResult> RunAsync(IRepositoryWriter writer, FakeSource source, ChunkIndex? baseIndex) =>
        DiskBackupPipeline.RunAsync(
            new DiskBackupJob
            {
                Reader = source,
                Writer = writer,
                ChunkSize = ChunkSize,
                Changes = ChangedExtents.Full("hash compare", FullReadReasons.HashCompare),
                BaseIndex = baseIndex,
            },
            Ct);

    private static async Task CommitAsync(LocalDirectoryRepository repo, IRepositoryWriter writer, Guid id, DiskBackupResult result, Backup? baseline)
    {
        var indexRef = await writer.WriteDiskIndexAsync("0", result.Index, Ct);
        await writer.CommitAsync(
            new RestorePointManifest
            {
                RestorePointId = id,
                RepositoryId = repo.Info.RepositoryId,
                CreatedUtc = DateTimeOffset.UtcNow,
                Kind = baseline is null ? RestorePointKind.Full : RestorePointKind.Incremental,
                BaseRestorePointId = baseline?.RestorePointId,
                Source = new ManifestSource(HypervisorKind.XenServer, "pool", "vm", "vm", null),
                Vm = new VmDescriptor { VmId = "vm", Name = "vm" },
                Chunking = new ManifestChunking(ChunkSize, "sha256", "zstd"),
                Disks = [new ManifestDisk { Key = "0", SourceDiskId = "d", Name = "d", CapacityBytes = result.Index.DiskSize, Index = indexRef, Stats = result.Stats }],
            },
            Ct);
    }

    private static async Task<byte[]> RestoreAsync(LocalDirectoryRepository repo, Guid id)
    {
        await using var reader = await repo.OpenRestorePointAsync(id, Ct);
        var image = await RestorePointDiskImage.OpenAsync(reader, "0", Ct);
        await using var stream = image.OpenSequential(prefetchChunks: 8, workers: 4);
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, 300_000, Ct);
        return memory.ToArray();
    }

    private static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    /// <summary>An agent in memory: offers in batches of 5 (zero runs merged), uploads what is asked for as zstd records.</summary>
    private sealed class FakeSource(byte[] content) : IPrehashedDiskSource
    {
        public Func<long, ChunkId, ChunkId>? Lie { get; init; }

        public long SkipOffer { get; init; } = -1;

        public long SkipUpload { get; init; } = -1;

        public bool OfferTwice { get; init; }

        public bool Conflict { get; init; }

        /// <summary>Stores requested chunks into the writer itself and reports them (as an agent sending to the proxy).</summary>
        public bool StoresItself { get; init; }

        /// <summary>With <see cref="StoresItself"/>: this chunk is reported as stored, but never reaches the repository.</summary>
        public long LoseStored { get; init; } = -1;

        /// <summary>With <see cref="StoresItself"/>: also reports a chunk that was not requested.</summary>
        public bool ReportUnrequested { get; init; }

        /// <summary>Chunks the sink asked for again after they were reported as stored.</summary>
        public List<long> Missing { get; } = [];

        public int Uploaded { get; private set; }

        public int Audited { get; private set; }

        public long Capacity => content.LongLength;

        public string TransportName => "agent-vss";

        public async Task RunAsync(IPrehashedDiskSink sink, CancellationToken cancellationToken)
        {
            var count = ExtentMath.ChunkCount(content.LongLength, sink.ChunkSize);
            var batch = new List<ChunkOffer>();
            var ids = new Dictionary<long, ChunkId>();
            for (long chunk = 0; chunk < count; chunk++)
            {
                var data = content.AsSpan((int)(chunk * sink.ChunkSize), ExtentMath.ChunkLength(chunk, content.LongLength, sink.ChunkSize));
                var id = data.ContainsAnyExcept((byte)0) ? ChunkId.Compute(data) : ChunkId.Zero;
                id = id.IsZero ? id : Lie?.Invoke(chunk, id) ?? id;
                ids[chunk] = id;
                if (chunk == SkipOffer)
                {
                    continue;
                }

                if (id.IsZero && batch.Count > 0 && batch[^1].Id.IsZero && batch[^1].Chunk + batch[^1].Count == chunk)
                {
                    batch[^1] = batch[^1] with { Count = batch[^1].Count + 1, ReadBytes = batch[^1].ReadBytes + data.Length };
                }
                else
                {
                    batch.Add(new ChunkOffer(chunk, id, 1, data.Length));
                }

                if (batch.Count >= 5)
                {
                    await FlushAsync(sink, batch, ids, cancellationToken);
                }
            }

            await FlushAsync(sink, batch, ids, cancellationToken);
            if (Conflict)
            {
                await sink.OfferAsync([new ChunkOffer(0, ChunkId.Compute([9]))], cancellationToken);
            }

            sink.ReportSource(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
        }

        private async Task FlushAsync(IPrehashedDiskSink sink, List<ChunkOffer> batch, Dictionary<long, ChunkId> ids, CancellationToken cancellationToken)
        {
            if (batch.Count == 0)
            {
                return;
            }

            var requests = await sink.OfferAsync(batch, cancellationToken);
            if (OfferTwice)
            {
                requests = await sink.OfferAsync(batch, cancellationToken);
            }

            batch.Clear();
            if (StoresItself)
            {
                await StoreItselfAsync(sink, requests, ids, cancellationToken);
                return;
            }

            foreach (var request in requests)
            {
                if (request.Chunk == SkipUpload)
                {
                    continue;
                }

                var data = content.AsSpan((int)(request.Chunk * sink.ChunkSize), ExtentMath.ChunkLength(request.Chunk, content.LongLength, sink.ChunkSize));
                var (buffer, length) = ChunkCodec.Encode(data, 3);
                try
                {
                    await sink.ReceiveAsync(request.Chunk, ids[request.Chunk], buffer.AsMemory(0, length), cancellationToken);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                Uploaded++;
                Audited += request.Audit ? 1 : 0;
            }
        }

        private async Task StoreItselfAsync(IPrehashedDiskSink sink, IReadOnlyList<ChunkRequest> requests, Dictionary<long, ChunkId> ids, CancellationToken cancellationToken)
        {
            var stored = new List<SourceStoredChunk>();
            foreach (var request in requests)
            {
                var data = content.AsSpan((int)(request.Chunk * sink.ChunkSize), ExtentMath.ChunkLength(request.Chunk, content.LongLength, sink.ChunkSize));
                var (buffer, length) = ChunkCodec.Encode(data, 3);
                try
                {
                    var put = request.Chunk == LoseStored
                        ? new ChunkPutResult(ChunkPutOutcome.Stored, length)
                        : await sink.Writer.PutEncodedChunkAsync(ids[request.Chunk], buffer.AsMemory(0, length), cancellationToken);
                    stored.Add(new SourceStoredChunk(request.Chunk, ids[request.Chunk], put.Outcome == ChunkPutOutcome.Stored, put.StoredBytes));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                Uploaded++;
                Audited += request.Audit ? 1 : 0;
            }

            if (ReportUnrequested && ids.Keys.FirstOrDefault(c => !ids[c].IsZero && stored.All(s => s.Chunk != c)) is var other && !stored.Any(s => s.Chunk == other))
            {
                stored.Add(new SourceStoredChunk(other, ids[other], true, 1));
            }

            var missing = await sink.ConfirmStoredAsync(stored, TimeSpan.FromMilliseconds(500), cancellationToken);
            Missing.AddRange(missing);
            foreach (var chunk in missing)
            {
                var data = content.AsSpan((int)(chunk * sink.ChunkSize), ExtentMath.ChunkLength(chunk, content.LongLength, sink.ChunkSize));
                var (buffer, length) = ChunkCodec.Encode(data, 3);
                try
                {
                    await sink.ReceiveAsync(chunk, ids[chunk], buffer.AsMemory(0, length), cancellationToken);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
