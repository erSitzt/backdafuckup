using System.Security.Cryptography;
using Backdafuckup.Storage.S3;
using Backdafuckup.Testing.ObjectStores;
using Microsoft.Extensions.Time.Testing;

namespace Backdafuckup.Storage.Tests;

/// <summary>
/// Versions and S3 Object Lock as the object stores offer them (spec 2026-12-09-2316, P5): a locked version survives a
/// plain delete and an overwrite and cannot be deleted by id; its retention only grows; it can be deleted once its
/// retention is over; a put that must not overwrite works on a versioned bucket.
/// </summary>
public abstract class ObjectLockContractTests
{
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A store in a prefix of its own, in a bucket with Object Lock (or without).</summary>
    protected abstract IVersionedObjectStore Create(bool objectLock);

    /// <summary>Now, as the store's locks see it.</summary>
    protected abstract DateTimeOffset Now { get; }

    /// <summary>Lets time pass for the store's locks.</summary>
    protected abstract Task PassAsync(TimeSpan time);

    private static void AssertAbout(DateTimeOffset expected, DateTimeOffset actual) =>
        Assert.InRange(actual, expected.AddSeconds(-1.5), expected.AddSeconds(1.5));

    [Fact]
    public async Task A_locked_version_survives_a_plain_delete_and_an_overwrite_and_comes_back_as_a_copy()
    {
        await using var store = Create(objectLock: true);
        Assert.Equal(new BucketLockState(true, true, null), await store.GetLockStateAsync(Ct));
        var first = RandomNumberGenerator.GetBytes(4096);
        var until = Now.AddHours(1);
        var v1 = await store.PutVersionAsync("packs/a", first, ifAbsent: false, new ObjectRetention(ObjectLockMode.Compliance, until), Ct);
        var head = (await store.HeadVersionAsync("packs/a", null, Ct))!;
        Assert.Equal((v1, 4096L, ObjectLockMode.Compliance), (head.VersionId, head.Size, head.Retention!.Mode));
        AssertAbout(until, head.Retention.Until);

        // A plain delete leaves a delete marker; the version stays and cannot be deleted by its id.
        await store.DeleteAsync("packs/a", Ct);
        Assert.Null(await store.TryGetAsync("packs/a", Ct));
        Assert.Null(await store.HeadVersionAsync("packs/a", null, Ct));
        var versions = await store.ListVersionsAsync("packs/", Ct).ToListAsync(Ct);
        Assert.Equal([(true, true), (false, false)], versions.Select(v => (v.IsLatest, v.IsDeleteMarker)));
        Assert.Equal(v1, versions[1].VersionId);
        await Assert.ThrowsAsync<ObjectLockedException>(() => store.DeleteVersionAsync("packs/a", v1, Ct));
        Assert.Equal(first, await store.TryGetVersionAsync("packs/a", v1, Ct));

        // Copied back, it is the current version again; an overwrite adds a version and leaves it.
        var v2 = await store.CopyVersionAsync("packs/a", v1, new ObjectRetention(ObjectLockMode.Compliance, until), Ct);
        Assert.NotEqual(v1, v2);
        Assert.Equal(first, await store.TryGetAsync("packs/a", Ct));
        var second = RandomNumberGenerator.GetBytes(100);
        await store.PutAsync("packs/a", second, ifAbsent: false, Ct);
        Assert.Equal(second, await store.TryGetAsync("packs/a", Ct));
        Assert.Equal(first, await store.TryGetVersionAsync("packs/a", v1, Ct));
        await Assert.ThrowsAsync<ObjectLockedException>(() => store.DeleteVersionAsync("packs/a", v2, Ct));
    }

    [Fact]
    public async Task Retention_only_grows_and_governance_does_not_yield_without_the_permission()
    {
        await using var store = Create(objectLock: true);
        var until = Now.AddHours(1);
        var compliance = await store.PutVersionAsync("index/c", new byte[10], ifAbsent: false, new ObjectRetention(ObjectLockMode.Compliance, until), Ct);
        await store.ExtendRetentionAsync("index/c", compliance, new ObjectRetention(ObjectLockMode.Compliance, until.AddHours(1)), Ct);
        AssertAbout(until.AddHours(1), (await store.HeadVersionAsync("index/c", compliance, Ct))!.Retention!.Until);
        await Assert.ThrowsAsync<ObjectLockedException>(() => store.ExtendRetentionAsync("index/c", compliance, new ObjectRetention(ObjectLockMode.Compliance, until), Ct));

        var governance = await store.PutVersionAsync("index/g", new byte[10], ifAbsent: false, new ObjectRetention(ObjectLockMode.Governance, until), Ct);
        await Assert.ThrowsAsync<ObjectLockedException>(() => store.ExtendRetentionAsync("index/g", governance, new ObjectRetention(ObjectLockMode.Governance, Now.AddMinutes(5)), Ct));
        await Assert.ThrowsAsync<ObjectLockedException>(() => store.DeleteVersionAsync("index/g", governance, Ct));
        await store.ExtendRetentionAsync("index/g", governance, new ObjectRetention(ObjectLockMode.Governance, until.AddMinutes(30)), Ct);
    }

    [Fact]
    public async Task Once_its_retention_is_over_a_version_can_be_deleted_for_good()
    {
        await using var store = Create(objectLock: true);
        var version = await store.PutVersionAsync("packs/short", new byte[10], ifAbsent: false, new ObjectRetention(ObjectLockMode.Compliance, Now.AddSeconds(2)), Ct);
        await Assert.ThrowsAsync<ObjectLockedException>(() => store.DeleteVersionAsync("packs/short", version, Ct));
        await PassAsync(TimeSpan.FromSeconds(4));
        await store.DeleteVersionAsync("packs/short", version, Ct);
        Assert.Empty(await store.ListVersionsAsync("packs/short", Ct).ToListAsync(Ct));
        Assert.Null(await store.TryGetAsync("packs/short", Ct));
    }

    [Fact]
    public async Task A_put_that_must_not_overwrite_is_refused_on_a_versioned_bucket_until_a_delete_marker_hides_the_object()
    {
        await using var store = Create(objectLock: true);
        await store.PutVersionAsync("restore-points/m/manifest.json", new byte[] { 1 }, ifAbsent: true, null, Ct);
        await Assert.ThrowsAsync<ObjectExistsException>(() => store.PutVersionAsync("restore-points/m/manifest.json", new byte[] { 2 }, ifAbsent: true, null, Ct));
        await store.DeleteAsync("restore-points/m/manifest.json", Ct);
        await store.PutVersionAsync("restore-points/m/manifest.json", new byte[] { 3 }, ifAbsent: true, null, Ct);
        Assert.Equal(new byte[] { 3 }, await store.TryGetAsync("restore-points/m/manifest.json", Ct));
    }

    [Fact]
    public async Task A_large_file_goes_up_locked_and_its_version_is_named()
    {
        await using var store = Create(objectLock: true);
        var path = Path.Combine(Path.GetTempPath(), $"bdfu-lock-{Guid.NewGuid():N}.bin");
        try
        {
            await File.WriteAllBytesAsync(path, RandomNumberGenerator.GetBytes(11 << 20), Ct);
            var until = Now.AddHours(1);
            var version = await store.PutFileVersionAsync("packs/large", path, new ObjectRetention(ObjectLockMode.Compliance, until), Ct);
            var head = (await store.HeadVersionAsync("packs/large", version, Ct))!;
            Assert.Equal((11L << 20, ObjectLockMode.Compliance), (head.Size, head.Retention!.Mode));
            AssertAbout(until, head.Retention.Until);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Without_object_lock_the_bucket_says_so_and_a_locked_put_is_refused()
    {
        await using var store = Create(objectLock: false);
        Assert.False((await store.GetLockStateAsync(Ct)).ObjectLockEnabled);
        await Assert.ThrowsAnyAsync<IOException>(() => store.PutVersionAsync("packs/x", new byte[10], ifAbsent: false, new ObjectRetention(ObjectLockMode.Compliance, Now.AddHours(1)), Ct));
        Assert.InRange((await store.ServerTimeAsync(Ct))!.Value, Now.AddMinutes(-5), Now.AddMinutes(5));
    }
}

[Trait("Category", "Unit")]
public sealed class FakeObjectLockTests : ObjectLockContractTests
{
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);

    protected override DateTimeOffset Now => _time.GetUtcNow();

    protected override IVersionedObjectStore Create(bool objectLock) => new FakeObjectStore(_time) { Versioning = objectLock, ObjectLock = objectLock };

    protected override Task PassAsync(TimeSpan time)
    {
        _time.Advance(time);
        return Task.CompletedTask;
    }
}

/// <summary>The same against a real S3 service: parts of 5 MiB above 6 MiB, so that the large file goes in parts.</summary>
public abstract class S3ObjectLockTests(S3ServerFixture fixture) : ObjectLockContractTests
{
    protected override DateTimeOffset Now => DateTimeOffset.UtcNow;

    protected override IVersionedObjectStore Create(bool objectLock) =>
        new S3ObjectStore(fixture.Server.Settings(objectLock ? S3ServerFixture.LockBucket : S3ServerFixture.Bucket, $"lock/{Guid.NewGuid():N}"))
        {
            MultipartThreshold = 6 << 20,
            PartSize = 5 << 20,
        };

    protected override Task PassAsync(TimeSpan time) => Task.Delay(time, Ct);
}

[Trait("Category", "Integration")]
public sealed class RustFsObjectLockTests(RustFsFixture fixture) : S3ObjectLockTests(fixture), IClassFixture<RustFsFixture>;

[Trait("Category", "Integration")]
public sealed class SiloObjectLockTests(SiloFixture fixture) : S3ObjectLockTests(fixture), IClassFixture<SiloFixture>;
