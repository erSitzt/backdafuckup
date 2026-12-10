using System.Security.Cryptography;
using System.Text;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Repository;
using Backdafuckup.Testing.ObjectStores;
using Microsoft.Extensions.Time.Testing;

namespace Backdafuckup.Storage.Tests;

/// <summary>
/// A repository on object storage with S3 Object Lock (spec 2026-12-09-2316, P6): a restore point cannot be deleted
/// before its period ends, the packs it uses are locked at least as long (extended at commit, about once a week),
/// garbage collection waits for a pack's lock, deleting an object or a pack removes the repository's own versions for
/// good, and somebody who deletes or overwrites objects with the repository's credentials removes nothing that is locked.
/// </summary>
public sealed class ObjectLockRepositoryTests : IAsyncDisposable
{
    private const int ChunkSize = 64 * 1024;
    private const long PackSize = 4 * (ChunkSize + 1024);
    private const int Days = 2;
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow.AddHours(1));
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bdfu-object-lock-tests", Guid.NewGuid().ToString("N"));
    private readonly List<LocalDirectoryRepository> _open = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeSpan Period = TimeSpan.FromDays(Days);

    private static readonly TimeSpan Grace = TimeSpan.FromDays(7);

    [Fact]
    public async Task A_restore_point_cannot_be_deleted_before_its_period_ends_and_then_goes_for_good()
    {
        var store = NewStore();
        var repo = await CreateAsync(store);
        Assert.Equal(3, repo.FormatVersion);
        var committed = _time.GetUtcNow();
        var id = await BackupAsync(repo, "vm-1", RandomNumberGenerator.GetBytes(ChunkSize * 6));

        var manifest = (await repo.ListRestorePointsAsync(Ct).SingleAsync(Ct)).Manifest;
        Assert.InRange(manifest.ImmutableUntilUtc!.Value, committed + Period, committed + Period + TimeSpan.FromSeconds(2));
        var objectKeys = store.Keys.Where(k => k.StartsWith("restore-points/", StringComparison.Ordinal)).ToList();
        Assert.Contains(objectKeys, k => k.EndsWith("/manifest.json", StringComparison.Ordinal));
        foreach (var key in objectKeys)
        {
            var head = (await store.HeadVersionAsync(key, null, Ct))!;
            Assert.Equal((ObjectLockMode.Compliance, manifest.ImmutableUntilUtc), (head.Retention!.Mode, head.Retention.Until));
        }

        var refused = await Assert.ThrowsAsync<ImmutableObjectException>(() => repo.DeleteRestorePointAsync(id, Ct));
        Assert.Equal((id, manifest.ImmutableUntilUtc.Value), (refused.Id, refused.Until));
        Assert.Contains("immutable until", refused.Message, StringComparison.Ordinal);
        Assert.Single(await repo.ListRestorePointsAsync(Ct).ToListAsync(Ct));

        _time.Advance(Period + TimeSpan.FromMinutes(1));
        await repo.DeleteRestorePointAsync(id, Ct);
        Assert.Empty(await repo.ListRestorePointsAsync(Ct).ToListAsync(Ct));
        Assert.Empty(await store.ListVersionsAsync("restore-points/", Ct).ToListAsync(Ct));
    }

    [Fact]
    public async Task Packs_are_locked_for_the_period_and_a_week_and_extended_when_a_later_restore_point_still_uses_them()
    {
        var store = NewStore();
        var repo = await CreateAsync(store);
        var disk = RandomNumberGenerator.GetBytes(ChunkSize * 6);
        var first = _time.GetUtcNow();
        await BackupAsync(repo, "vm-1", disk);
        var packs = PackKeys(store);
        Assert.NotEmpty(packs);
        foreach (var key in packs.Append("repo.json"))
        {
            Assert.InRange((await store.HeadVersionAsync(key, null, Ct))!.Retention!.Until, first + Period + Grace - TimeSpan.FromSeconds(1), first + Period + Grace + TimeSpan.FromSeconds(2));
        }

        // A day later the same disk again (every chunk reused): the locks last long enough, nothing is extended.
        _time.Advance(TimeSpan.FromDays(1));
        var locks = store.Requests.GetValueOrDefault("lock");
        await BackupAsync(repo, "vm-1", disk);
        Assert.Equal(locks, store.Requests.GetValueOrDefault("lock"));

        // Eight days after the first, the packs' locks would end before the new restore point's: they are extended.
        _time.Advance(TimeSpan.FromDays(7));
        var second = _time.GetUtcNow();
        var incremental = (byte[])disk.Clone();
        RandomNumberGenerator.Fill(incremental.AsSpan(0, ChunkSize));
        await BackupAsync(repo, "vm-1", incremental);
        foreach (var key in packs.Append("repo.json"))
        {
            Assert.InRange((await store.HeadVersionAsync(key, null, Ct))!.Retention!.Until, second + Period + Grace - TimeSpan.FromSeconds(1), second + Period + Grace + TimeSpan.FromSeconds(2));
        }

        // The ledger was saved: another installation knows the locks without asking for each.
        await CloseAsync(repo);
        var reopened = store.Reopen();
        Assert.NotNull(await reopened.TryGetAsync("index/retention", Ct));
        var again = await OpenAsync(reopened, "cache-b");
        var heads = reopened.Requests.GetValueOrDefault("head");
        _time.Advance(TimeSpan.FromHours(1));
        await BackupAsync(again, "vm-1", incremental);
        Assert.Equal(heads, reopened.Requests.GetValueOrDefault("head"));
    }

    [Fact]
    public async Task Garbage_collection_keeps_a_locked_pack_nothing_uses_and_deletes_it_for_good_once_its_lock_ends()
    {
        var store = NewStore();
        var repo = await CreateAsync(store);
        var id = await BackupAsync(repo, "vm-1", RandomNumberGenerator.GetBytes(ChunkSize * 6));
        var packs = PackKeys(store);
        _time.Advance(Period + TimeSpan.FromMinutes(1));
        await repo.DeleteRestorePointAsync(id, Ct);

        // Nothing uses the packs, but they are locked for another week.
        await repo.CollectGarbageAsync(null, Ct);
        Assert.Equal(packs, PackKeys(store));

        _time.Advance(Grace + TimeSpan.FromMinutes(10));
        var result = await repo.CollectGarbageAsync(null, Ct);
        Assert.Equal(packs.Count, result.PacksDeleted);
        Assert.Empty(PackKeys(store));
        Assert.Empty(await store.ListVersionsAsync("packs/", Ct).ToListAsync(Ct));
    }

    [Fact]
    public async Task Whoever_deletes_or_overwrites_objects_with_the_repositorys_credentials_removes_nothing_that_is_locked()
    {
        var store = NewStore();
        var repo = await CreateAsync(store);
        var disk = RandomNumberGenerator.GetBytes(ChunkSize * 6);
        var id = await BackupAsync(repo, "vm-1", disk);
        await CloseAsync(repo);
        var attacker = store.Reopen();
        var locked = new List<ObjectVersion>();
        await foreach (var version in attacker.ListVersionsAsync(string.Empty, Ct))
        {
            if ((await attacker.HeadVersionAsync(version.Key, version.VersionId, Ct))?.Retention is not null)
            {
                locked.Add(version);
            }
        }

        Assert.Contains(locked, v => v.Key.StartsWith("packs/", StringComparison.Ordinal));
        Assert.Contains(locked, v => v.Key.EndsWith("/manifest.json", StringComparison.Ordinal));

        // Everything is deleted, overwritten, and every version deleted that can be.
        var keys = attacker.Keys.ToList();
        foreach (var key in keys)
        {
            await attacker.PutAsync(key, Encoding.UTF8.GetBytes("encrypted by somebody else"), ifAbsent: false, Ct);
            await attacker.DeleteAsync(key, Ct);
        }

        foreach (var version in await attacker.ListVersionsAsync(string.Empty, Ct).ToListAsync(Ct))
        {
            try
            {
                await attacker.DeleteVersionAsync(version.Key, version.VersionId, Ct);
            }
            catch (ObjectLockedException)
            {
            }
        }

        var left = await attacker.ListVersionsAsync(string.Empty, Ct).ToListAsync(Ct);
        foreach (var version in locked)
        {
            Assert.Contains(left, v => v.Key == version.Key && v.VersionId == version.VersionId);
        }

        // The locked versions still hold the restore point: copied back, it reads as it was.
        foreach (var version in locked)
        {
            await attacker.CopyVersionAsync(version.Key, version.VersionId, null, Ct);
        }

        var restored = await OpenAsync(attacker.Reopen(), "cache-c", takeOver: true);
        Assert.Equal(disk, await ReadDiskAsync(restored, id));
    }

    [Fact]
    public async Task A_rollback_brings_back_what_was_deleted_or_overwritten_after_a_point_in_time_and_drops_what_came_later()
    {
        var store = NewStore();
        var repo = await CreateAsync(store);
        var disk = RandomNumberGenerator.GetBytes(ChunkSize * 6);
        var id = await BackupAsync(repo, "vm-1", disk);
        await CloseAsync(repo);
        _time.Advance(TimeSpan.FromMinutes(30));
        var before = _time.GetUtcNow();
        _time.Advance(TimeSpan.FromMinutes(30));

        // The attack: the manifest deleted, one pack overwritten, another overwritten with a lock of its own, the index
        // gone, objects of its own (one locked).
        var attacker = store.Reopen();
        var manifest = attacker.Keys.Single(k => k.EndsWith("/manifest.json", StringComparison.Ordinal));
        var packs = PackKeys(attacker);
        Assert.True(packs.Count >= 2, $"{packs.Count} pack(s)");
        var garbage = Encoding.UTF8.GetBytes("encrypted by somebody else");
        var theirLock = new ObjectRetention(ObjectLockMode.Compliance, _time.GetUtcNow().AddDays(365));
        await attacker.DeleteAsync(manifest, Ct);
        await attacker.PutAsync(packs[0], garbage, ifAbsent: false, Ct);
        await attacker.PutVersionAsync(packs[1], garbage, ifAbsent: false, theirLock, Ct);
        foreach (var version in await attacker.ListVersionsAsync("index/", Ct).ToListAsync(Ct))
        {
            await attacker.DeleteVersionAsync(version.Key, version.VersionId, Ct);
        }

        await attacker.PutAsync("ransom.txt", garbage, ifAbsent: false, Ct);
        await attacker.PutVersionAsync("restore-points/evil.json", garbage, ifAbsent: false, theirLock, Ct);

        // The preview changes nothing and says what a rollback does.
        var preview = await ObjectStoreRollback.RunAsync(attacker, before, preview: true, Ct, _time);
        Assert.Equal((1, 3, 1, 1, 3), (preview.RestorePoints, preview.Restored, preview.CopiedBack, preview.Hidden, preview.VersionsRemoved));
        Assert.Equal([packs[1], "restore-points/evil.json"], preview.Locked.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(manifest, attacker.Keys);

        var result = await ObjectStoreRollback.RunAsync(attacker, before, preview: false, Ct, _time);
        Assert.Equal((false, 1, 3, 1, 1, 3), (result.Preview, result.RestorePoints, result.Restored, result.CopiedBack, result.Hidden, result.VersionsRemoved));
        Assert.Contains(manifest, attacker.Keys);
        Assert.DoesNotContain("ransom.txt", attacker.Keys);
        Assert.DoesNotContain("restore-points/evil.json", attacker.Keys);

        // Opened from the bucket alone (a new cache): the index is rebuilt from the packs and the restore point reads as it was.
        var restored = await OpenAsync(attacker.Reopen(), "cache-rollback", takeOver: true);
        Assert.Contains(await restored.ListRestorePointsAsync(Ct).ToListAsync(Ct), p => p.RestorePointId == id);
        Assert.Equal(disk, await ReadDiskAsync(restored, id));
        await CloseAsync(restored);
    }

    [Fact]
    public async Task An_open_after_repo_json_was_overwritten_or_deleted_names_the_attack_and_when_it_began()
    {
        var store = NewStore();
        var repo = await CreateAsync(store);
        var id = await BackupAsync(repo, "vm-1", RandomNumberGenerator.GetBytes(ChunkSize * 3));
        await CloseAsync(repo);
        var repositoryId = System.Text.Json.JsonSerializer.Deserialize(store.Get(LocalDirectoryRepository.DescriptorFileName), CoreJsonContext.Default.RepositoryDescriptor)!.RepositoryId;
        Assert.Null(await ObjectStoreRepository.FindHiddenAsync(store.Reopen(), Ct));
        _time.Advance(TimeSpan.FromMinutes(30));
        var before = _time.GetUtcNow();
        _time.Advance(TimeSpan.FromMinutes(30));

        // Overwritten: the open names the attack, the repository its kept version belongs to, and when it began.
        var attacker = store.Reopen();
        var overwritten = _time.GetUtcNow();
        await attacker.PutAsync(LocalDirectoryRepository.DescriptorFileName, Encoding.UTF8.GetBytes("encrypted by somebody else"), ifAbsent: false, Ct);
        var tampered = await Assert.ThrowsAsync<RepositoryTamperedException>(() => OpenAsync(attacker.Reopen(), "cache-1", takeOver: true));
        Assert.Equal((repositoryId, overwritten, false), (tampered.RepositoryId, tampered.ChangedUtc, tampered.Deleted));
        Assert.Contains("overwritten at the provider", tampered.Message, StringComparison.Ordinal);
        Assert.Contains("Roll back", tampered.Message, StringComparison.Ordinal);

        // Then deleted as well: still since the first change; and the same across a proxy connection.
        _time.Advance(TimeSpan.FromMinutes(1));
        await attacker.DeleteAsync(LocalDirectoryRepository.DescriptorFileName, Ct);
        tampered = await Assert.ThrowsAsync<RepositoryTamperedException>(() => OpenAsync(attacker.Reopen(), "cache-2", takeOver: true));
        Assert.Equal((repositoryId, overwritten, true), (tampered.RepositoryId, tampered.ChangedUtc, tampered.Deleted));
        var across = Assert.IsType<RepositoryTamperedException>(Remote.RemoteJson.ToException(Remote.RemoteJson.FromException(tampered)));
        Assert.Equal((tampered.Message, repositoryId, overwritten, true), (across.Message, across.RepositoryId, across.ChangedUtc, across.Deleted));

        // Nothing new is created over it.
        var replaced = await Assert.ThrowsAsync<InvalidOperationException>(() => ObjectStoreRepository.CreateAsync(
            attacker.Reopen(), Path.Combine(_root, "cache-new"), new ObjectStoreOptions { OwnerId = Guid.NewGuid(), OwnerName = "test" }, Ct, ChunkSize, 3, _time));
        Assert.Contains("roll that repository back", replaced.Message, StringComparison.Ordinal);

        // Rolled back, it opens again.
        await ObjectStoreRollback.RunAsync(attacker, before, preview: false, Ct, _time);
        var restored = await OpenAsync(attacker.Reopen(), "cache-3", takeOver: true);
        Assert.Contains(await restored.ListRestorePointsAsync(Ct).ToListAsync(Ct), p => p.RestorePointId == id);
        await CloseAsync(restored);

        // Without versions a missing repo.json is just that.
        var plain = new FakeObjectStore(_time);
        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() => ObjectStoreRepository.OpenAsync(
            plain, Path.Combine(_root, "cache-plain"), new ObjectStoreOptions { OwnerId = Guid.NewGuid(), OwnerName = "test" }, Ct, _time));
        Assert.IsNotType<RepositoryTamperedException>(missing);
        Assert.Contains("is not a backup repository", missing.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_rollback_needs_versions_and_object_lock_and_a_time_in_the_past()
    {
        var plain = new FakeObjectStore(_time);
        await plain.PutAsync("repo.json", "{}"u8.ToArray(), ifAbsent: false, Ct);
        var refused = await Assert.ThrowsAsync<NotSupportedException>(() => ObjectStoreRollback.RunAsync(plain, _time.GetUtcNow().AddHours(-1), preview: false, Ct, _time));
        Assert.Contains("versioning", refused.Message, StringComparison.Ordinal);
        Assert.Contains("repo.json", plain.Keys);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ObjectStoreRollback.RunAsync(NewStore(), _time.GetUtcNow().AddHours(1), preview: true, Ct, _time));
    }

    [Fact]
    public async Task The_lease_the_ledger_and_deleted_index_segments_leave_no_versions_behind()
    {
        var store = NewStore();
        var repo = await CreateAsync(store);
        for (var i = 0; i < 5; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            await BackupAsync(repo, "vm-1", RandomNumberGenerator.GetBytes(ChunkSize * 6));
        }

        await Task.Yield();
        Assert.InRange(await VersionsOfAsync(store, "owner.json"), 1, 2);
        Assert.Equal(1, await VersionsOfAsync(store, "index/retention"));

        // Merged and deleted segments are gone with every version.
        _time.Advance(TimeSpan.FromDays(1));
        await repo.CollectGarbageAsync(null, Ct);
        var segments = store.Keys.Where(k => k.StartsWith("index/", StringComparison.Ordinal) && k != "index/retention").ToList();
        var segmentVersions = await store.ListVersionsAsync("index/", Ct).Where(v => v.Key != "index/retention").ToListAsync(Ct);
        Assert.Equal(segments.Order(), segmentVersions.Select(v => v.Key).Order());

        await CloseAsync(repo);
        Assert.Equal(0, await VersionsOfAsync(store.Reopen(), "owner.json"));
    }

    [Fact]
    public async Task A_bucket_without_object_lock_or_with_a_default_retention_or_a_prefix_with_old_versions_is_refused()
    {
        var plain = new FakeObjectStore(_time) { Versioning = true };
        Assert.Contains("no S3 Object Lock", (await Assert.ThrowsAsync<InvalidOperationException>(() => CreateAsync(plain))).Message, StringComparison.Ordinal);

        var defaulted = new FakeObjectStore(_time) { Versioning = true, ObjectLock = true, DefaultRetention = new BucketDefaultRetention(ObjectLockMode.Governance, 30, null) };
        Assert.Contains("default", (await Assert.ThrowsAsync<InvalidOperationException>(() => CreateAsync(defaulted))).Message, StringComparison.Ordinal);

        var used = NewStore();
        await used.PutAsync("old/thing", new byte[1], ifAbsent: false, Ct);
        await used.DeleteAsync("old/thing", Ct);
        Assert.Contains("holds versions of 'old/thing'", (await Assert.ThrowsAsync<InvalidOperationException>(() => CreateAsync(used))).Message, StringComparison.Ordinal);

        Assert.Throws<ArgumentException>(() => LocalDirectoryRepository.NewDescriptor(ChunkSize, 3, PackSize, _time, false, objectLock: new RepositoryObjectLock("forever", 1)));
        Assert.Throws<ArgumentException>(() => LocalDirectoryRepository.NewDescriptor(ChunkSize, 3, PackSize, _time, false, objectLock: new RepositoryObjectLock(RepositoryObjectLock.Compliance, 0)));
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

    private FakeObjectStore NewStore() => new(_time) { Versioning = true, ObjectLock = true };

    private static async Task<int> VersionsOfAsync(FakeObjectStore store, string key) =>
        await store.ListVersionsAsync(key, Ct).CountAsync(v => v.Key == key, Ct);

    private static ObjectStoreOptions Options(string owner, bool takeOver = false) =>
        new() { OwnerId = new Guid(MD5.HashData(Encoding.UTF8.GetBytes(owner))), OwnerName = owner, TakeOver = takeOver };

    private static List<string> PackKeys(FakeObjectStore store) => [.. store.Keys.Where(k => k.StartsWith("packs/", StringComparison.Ordinal)).Order()];

    private async Task<LocalDirectoryRepository> CreateAsync(FakeObjectStore store)
    {
        var repository = await ObjectStoreRepository.CreateAsync(
            store, Path.Combine(_root, "cache-a"), Options("server"), Ct, ChunkSize, 3, _time, PackSize, objectLock: new RepositoryObjectLock(RepositoryObjectLock.Compliance, Days));
        _open.Add(repository);
        return repository;
    }

    private async Task<LocalDirectoryRepository> OpenAsync(FakeObjectStore store, string cache, bool takeOver = false)
    {
        var repository = await ObjectStoreRepository.OpenAsync(store, Path.Combine(_root, cache), Options("server", takeOver), Ct, _time);
        _open.Add(repository);
        return repository;
    }

    private async Task CloseAsync(LocalDirectoryRepository repository)
    {
        _open.Remove(repository);
        await repository.DisposeAsync();
    }

    private static async Task<Guid> BackupAsync(IBackupRepository repo, string vm, byte[] disk)
    {
        var restorePointId = Guid.CreateVersion7();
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
