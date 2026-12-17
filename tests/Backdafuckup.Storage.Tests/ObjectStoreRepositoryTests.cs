using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Repository;
using Backdafuckup.Storage.Remote;
using Backdafuckup.Testing.ObjectStores;
using Microsoft.Extensions.Time.Testing;

namespace Backdafuckup.Storage.Tests;

/// <summary>
/// A repository on object storage (spec 2026-11-27-0924): what is committed is in the object store and found again by
/// an empty cache; reuse checks cost no request; a commit without its manifest leaves nothing; the lease keeps a second
/// installation out; garbage collection deletes empty packs at once and repacks only old ones.
/// </summary>
public sealed class ObjectStoreRepositoryTests : IAsyncDisposable
{
    private const int ChunkSize = 64 * 1024;
    private const long PackSize = 4 * (ChunkSize + 1024);
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow.AddHours(1));
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bdfu-object-store-tests", Guid.NewGuid().ToString("N"));
    private readonly List<LocalDirectoryRepository> _open = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Committed_backups_are_in_the_store_and_an_empty_cache_finds_them_again()
    {
        var store = new FakeObjectStore(_time);
        var repo = await CreateAsync(store, "cache-a");
        var first = RandomNumberGenerator.GetBytes(ChunkSize * 6);
        var second = (byte[])first.Clone();
        RandomNumberGenerator.Fill(second.AsSpan(ChunkSize, ChunkSize));
        var a = await BackupAsync(repo, "vm-1", first);
        var b = await BackupAsync(repo, "vm-1", second);

        Assert.Contains("repo.json", store.Keys);
        Assert.Contains("owner.json", store.Keys);
        Assert.Contains(store.Keys, k => k.StartsWith("packs/", StringComparison.Ordinal) && k.EndsWith(".pack", StringComparison.Ordinal));
        Assert.Contains(store.Keys, k => k.StartsWith("index/", StringComparison.Ordinal));
        Assert.Equal(2, store.Keys.Count(k => k.StartsWith("restore-points/vm-1/", StringComparison.Ordinal) && k.EndsWith("/manifest.json", StringComparison.Ordinal)));

        // The same disk again: every chunk is reused, answered from the local index without a single read there.
        var reads = Reads(store);
        await BackupAsync(repo, "vm-1", second);
        Assert.Equal(reads, Reads(store));

        // Another cache (a new server, a lost data directory) finds everything in the store.
        await CloseAsync(repo);
        var again = await OpenAsync(store.Reopen(), "cache-b");
        Assert.Equal(3, await again.ListRestorePointsAsync(Ct).CountAsync(Ct));
        Assert.Equal(first, await ReadDiskAsync(again, a));
        Assert.Equal(second, await ReadDiskAsync(again, b));
        Assert.True((await again.VerifyAsync(a, VerifyDepth.Quick, null, Ct)).Ok);
        Assert.True((await again.VerifyAsync(b, VerifyDepth.Full, null, Ct)).Ok);
        Assert.Equal(2, again.FormatVersion);
    }

    [Fact]
    public async Task A_quick_verify_asks_once_per_pack_and_finds_a_pack_that_is_gone()
    {
        var store = new FakeObjectStore(_time);
        var repo = await CreateAsync(store, "cache");
        var id = await BackupAsync(repo, "vm-1", RandomNumberGenerator.GetBytes(ChunkSize * 8));
        var packs = store.Keys.Where(k => k.StartsWith("packs/", StringComparison.Ordinal)).ToList();

        var heads = store.Requests.GetValueOrDefault("head");
        Assert.True((await repo.VerifyAsync(id, VerifyDepth.Quick, null, Ct)).Ok);
        Assert.Equal(packs.Count, store.Requests.GetValueOrDefault("head") - heads);

        store.Remove(packs[0]);
        var verify = await repo.VerifyAsync(id, VerifyDepth.Quick, null, Ct);
        Assert.False(verify.Ok);
        Assert.Contains(verify.Problems, p => p.Contains("is gone", StringComparison.Ordinal) && p.Contains(packs[0], StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_full_verify_reads_runs_of_packs_and_names_a_damaged_chunk()
    {
        var store = new FakeObjectStore(_time);
        var repo = await CreateAsync(store, "cache");
        var id = await BackupAsync(repo, "vm-1", RandomNumberGenerator.GetBytes(ChunkSize * 12));
        var packs = store.Keys.Where(k => k.StartsWith("packs/", StringComparison.Ordinal)).ToList();

        var ranges = store.Requests.GetValueOrDefault("range");
        var verify = await repo.VerifyAsync(id, VerifyDepth.Full, null, Ct);
        Assert.True(verify.Ok, string.Join("; ", verify.Problems));
        Assert.Equal(12, verify.CheckedChunks);
        Assert.Equal(packs.Count, store.Requests.GetValueOrDefault("range") - ranges); // a run per pack, not a request per chunk

        // One byte of a chunk's payload changed in the store: that chunk is named, the others verify.
        var damaged = store.Get(packs[0]).ToArray();
        damaged[PackFormat.HeaderSize + PackFormat.RecordIdSize + ChunkCodec.HeaderSize + 10] ^= 0xFF;
        await store.PutAsync(packs[0], damaged, ifAbsent: false, Ct);
        verify = await repo.VerifyAsync(id, VerifyDepth.Full, null, Ct);
        Assert.False(verify.Ok);
        Assert.Single(verify.Problems);
        Assert.Equal(12, verify.CheckedChunks);
    }

    [Fact]
    public async Task A_commit_whose_manifest_does_not_arrive_leaves_nothing_and_its_leftovers_go()
    {
        var store = new FakeObjectStore(_time);
        var repo = await CreateAsync(store, "cache");
        store.Fault = (operation, key) => operation == "put" && key.EndsWith("/manifest.json", StringComparison.Ordinal) ? new IOException("The connection was reset.") : null;
        var id = Guid.CreateVersion7();
        await Assert.ThrowsAsync<IOException>(() => BackupAsync(repo, "vm-1", RandomNumberGenerator.GetBytes(ChunkSize * 4), id));
        store.Fault = null;

        Assert.False(repo.ContainsRestorePoint(id));
        Assert.Contains(store.Keys, k => k.StartsWith("restore-points/", StringComparison.Ordinal)); // its index arrived
        Assert.DoesNotContain(store.Keys, k => k.EndsWith("/manifest.json", StringComparison.Ordinal));

        // Past the safety window, garbage collection removes the leftover and the packs nothing refers to.
        _time.Advance(TimeSpan.FromMinutes(11));
        await repo.CollectGarbageAsync(null, Ct);
        Assert.DoesNotContain(store.Keys, k => k.StartsWith("restore-points/", StringComparison.Ordinal));
        Assert.DoesNotContain(store.Keys, k => k.StartsWith("packs/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Garbage_collection_finishes_when_the_service_does_not_let_it_look_at_unfinished_uploads()
    {
        var store = new FakeObjectStore(_time);
        var repo = await CreateAsync(store, "cache");
        var gone = await BackupAsync(repo, "vm-1", RandomNumberGenerator.GetBytes(ChunkSize * 4));
        await repo.DeleteRestorePointAsync(gone, Ct);
        _time.Advance(TimeSpan.FromMinutes(11));

        // A key that may write but not list uploads (403): a note for the session log (not progress, which the next
        // progress message replaces), no warning, and the packs are gone all the same.
        store.Fault = (operation, _) => operation == "uploads" ? new UnauthorizedAccessException("s3://bucket: list uploads of '' failed: 403 AccessDenied: ") : null;
        var progress = new ListProgress();
        var refused = await repo.CollectGarbageAsync(progress, Ct);
        Assert.Null(refused.Warnings);
        Assert.Empty(PackKeys(store));
        Assert.DoesNotContain(progress.Messages, m => m.StartsWith("Unfinished", StringComparison.Ordinal));
        Assert.Contains(refused.Notes!, m => m.StartsWith("Unfinished multipart uploads are not looked at: s3://bucket: list uploads of '' failed: 403 AccessDenied. Uploads cut off", StringComparison.Ordinal)
                                             && m.Contains("lifecycle rule", StringComparison.Ordinal));

        // A proxy holding the repository sends the result to the server: the note comes along.
        var sent = JsonSerializer.Deserialize<GcResult>(JsonSerializer.Serialize(refused, RemoteJson.Options), RemoteJson.Options)!;
        Assert.Equal(refused.Notes, sent.Notes);

        // Any other failure there is a warning; the garbage collection is still done.
        store.Fault = (operation, _) => operation == "uploads" ? new IOException("The connection was reset.") : null;
        var failed = await repo.CollectGarbageAsync(null, Ct);
        var warning = Assert.Single(failed.Warnings!);
        Assert.Equal("Unfinished multipart uploads older than a day were not removed: The connection was reset. The next garbage collection tries again.", warning);
    }

    [Fact]
    public async Task A_pack_that_could_not_be_uploaded_fails_the_commit_and_is_uploaded_at_the_next_open()
    {
        var store = new FakeObjectStore(_time);
        var repo = await CreateAsync(store, "cache");
        store.Fault = (operation, key) => operation == "put" && key.StartsWith("packs/", StringComparison.Ordinal) ? new IOException("Service unavailable.") : null;
        var error = await Assert.ThrowsAsync<IOException>(() => BackupAsync(repo, "vm-1", RandomNumberGenerator.GetBytes(ChunkSize * 2)));
        Assert.Contains("Service unavailable", error.Message, StringComparison.Ordinal);
        store.Fault = null;
        Assert.DoesNotContain(store.Keys, k => k.StartsWith("packs/", StringComparison.Ordinal));

        await CloseAsync(repo);
        var again = await OpenAsync(store.Reopen(), "cache");
        Assert.Contains(again.OpenReport, l => l.Contains("unsealed pack", StringComparison.Ordinal));
        Assert.Contains(store.Keys, k => k.StartsWith("packs/", StringComparison.Ordinal));
        Assert.Empty(await again.ListRestorePointsAsync(Ct).ToListAsync(Ct));
    }

    [Fact]
    public async Task Another_installation_is_kept_out_while_the_lease_is_fresh()
    {
        var store = new FakeObjectStore(_time);
        await CreateAsync(store, "cache-a", "backup server one");

        var refused = await Assert.ThrowsAsync<RepositoryInUseException>(() => OpenAsync(store.Reopen(), "cache-b", "backup server two"));
        Assert.Contains("backup server one", refused.Message, StringComparison.Ordinal);

        // Heartbeats keep it fresh; taking over is possible on purpose.
        _time.Advance(TimeSpan.FromMinutes(30));
        await Assert.ThrowsAsync<RepositoryInUseException>(() => OpenAsync(store.Reopen(), "cache-b", "backup server two"));
        var taken = await OpenAsync(store.Reopen(), "cache-b", "backup server two", takeOver: true);
        Assert.NotNull(taken);

        // A lease left by an installation that went away expires.
        var stale = new FakeObjectStore(_time);
        await CloseAsync(await CreateAsync(stale, "cache-c"));
        await stale.Reopen().PutAsync("owner.json", Encoding.UTF8.GetBytes(
            $$"""{"OwnerId":"{{Guid.NewGuid()}}","OwnerName":"gone","HeartbeatUtc":"{{_time.GetUtcNow().AddMinutes(-11):O}}"}"""), ifAbsent: false, Ct);
        Assert.NotNull(await OpenAsync(stale.Reopen(), "cache-d"));
    }

    [Fact]
    public async Task Garbage_collection_deletes_empty_packs_at_once_and_repacks_only_old_ones()
    {
        var store = new FakeObjectStore(_time);
        var options = Options("server") with { MinRepackAge = TimeSpan.FromDays(90) };
        var repo = await CreateAsync(store, "cache", options: options);
        repo.RepackUnusedPercent = 50;

        // Eight chunks in two packs; the second restore point keeps one chunk of each, the third has a pack of its own.
        var disk = RandomNumberGenerator.GetBytes(ChunkSize * 8);
        var all = await BackupAsync(repo, "vm-1", disk);
        var keep = new byte[ChunkSize * 2];
        disk.AsSpan(0, ChunkSize).CopyTo(keep);
        disk.AsSpan(ChunkSize * 4, ChunkSize).CopyTo(keep.AsSpan(ChunkSize));
        var kept = await BackupAsync(repo, "vm-2", keep);
        var other = await BackupAsync(repo, "vm-3", RandomNumberGenerator.GetBytes(ChunkSize * 3));
        var packsBefore = PackKeys(store);
        Assert.Equal(3, packsBefore.Count);

        await repo.DeleteRestorePointAsync(all, Ct);
        await repo.DeleteRestorePointAsync(other, Ct);
        _time.Advance(TimeSpan.FromMinutes(11));
        var young = await repo.CollectGarbageAsync(null, Ct);

        // Only the third restore point's pack went: the half-used ones are younger than 90 days.
        Assert.Equal(1, young.PacksDeleted);
        Assert.Equal(0, young.BytesRepacked);
        Assert.Equal(2, PackKeys(store).Count);
        Assert.True(young.UnusedBytes > 0);

        // 91 days later they are repacked into one new pack.
        _time.Advance(TimeSpan.FromDays(91));
        var old = await repo.CollectGarbageAsync(null, Ct);
        Assert.Equal(2, old.PacksDeleted);
        Assert.True(old.BytesRepacked > 0);
        var after = PackKeys(store);
        Assert.Single(after);
        Assert.DoesNotContain(after, packsBefore.Contains);
        Assert.Equal(keep, await ReadDiskAsync(repo, kept));
        Assert.True((await repo.VerifyAsync(kept, VerifyDepth.Full, null, Ct)).Ok);

        // A new cache reads the repacked restore point from what is in the store.
        await CloseAsync(repo);
        Assert.Equal(keep, await ReadDiskAsync(await OpenAsync(store.Reopen(), "cache-2"), kept));
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var repository in _open)
        {
            await repository.DisposeAsync();
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static ObjectStoreOptions Options(string owner, bool takeOver = false) =>
        new() { OwnerId = new Guid(MD5.HashData(Encoding.UTF8.GetBytes(owner))), OwnerName = owner, TakeOver = takeOver };

    private static int Reads(FakeObjectStore store) => store.Requests.GetValueOrDefault("range") + store.Requests.GetValueOrDefault("get") + store.Requests.GetValueOrDefault("head");

    private sealed class ListProgress : IProgress<string>
    {
        private readonly List<string> _messages = [];

        public IReadOnlyList<string> Messages
        {
            get
            {
                lock (_messages)
                {
                    return [.. _messages];
                }
            }
        }

        public void Report(string value)
        {
            lock (_messages)
            {
                _messages.Add(value);
            }
        }
    }

    private static List<string> PackKeys(FakeObjectStore store) => [.. store.Keys.Where(k => k.StartsWith("packs/", StringComparison.Ordinal))];

    private async Task<LocalDirectoryRepository> CreateAsync(FakeObjectStore store, string cache, string owner = "server", ObjectStoreOptions? options = null)
    {
        var repository = await ObjectStoreRepository.CreateAsync(store, Path.Combine(_root, cache), options ?? Options(owner), Ct, ChunkSize, 3, _time, PackSize);
        _open.Add(repository);
        return repository;
    }

    private async Task<LocalDirectoryRepository> OpenAsync(FakeObjectStore store, string cache, string owner = "server", bool takeOver = false)
    {
        var repository = await ObjectStoreRepository.OpenAsync(store, Path.Combine(_root, cache), Options(owner, takeOver), Ct, _time);
        _open.Add(repository);
        return repository;
    }

    private async Task CloseAsync(LocalDirectoryRepository repository)
    {
        _open.Remove(repository);
        await repository.DisposeAsync();
    }

    private static async Task<Guid> BackupAsync(IBackupRepository repo, string vm, byte[] disk, Guid? id = null)
    {
        var restorePointId = id ?? Guid.CreateVersion7();
        await using var writer = await repo.BeginWriteAsync(restorePointId, vm, null, Ct);
        var index = ChunkIndex.CreateEmpty(ChunkSize, disk.Length);
        for (var i = 0; i < index.Entries.Length; i++)
        {
            var data = disk.AsMemory(i * ChunkSize, ChunkSize);
            index.Entries[i] = ChunkId.Compute(data.Span);
            await writer.PutChunkAsync(index.Entries[i], data, Ct);
        }

        var indexRef = await writer.WriteDiskIndexAsync("0", index, Ct);
        await writer.CommitAsync(new RestorePointManifest
        {
            RestorePointId = restorePointId,
            RepositoryId = repo.Info.RepositoryId,
            CreatedUtc = DateTimeOffset.UtcNow,
            Kind = RestorePointKind.Full,
            Source = new ManifestSource(HypervisorKind.XenServer, "pool", vm, vm, null),
            Vm = new VmDescriptor { VmId = vm, Name = vm },
            Chunking = new ManifestChunking(ChunkSize, "sha256", "zstd"),
            Disks = [new ManifestDisk { Key = "0", SourceDiskId = "disk", Name = "disk", CapacityBytes = disk.Length, Index = indexRef, Stats = new DiskBackupStats() }],
        }, Ct);
        return restorePointId;
    }

    private static async Task<byte[]> ReadDiskAsync(IBackupRepository repo, Guid id)
    {
        await using var reader = await repo.OpenRestorePointAsync(id, Ct);
        var index = await reader.ReadDiskIndexAsync("0", Ct);
        var disk = new byte[index.DiskSize];
        for (var i = 0; i < index.Entries.Length; i++)
        {
            await reader.Chunks.ReadAsync(index.Entries[i], disk.AsMemory(i * ChunkSize, ChunkSize), Ct);
        }

        return disk;
    }
}
