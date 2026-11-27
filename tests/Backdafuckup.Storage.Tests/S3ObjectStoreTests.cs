using System.Security.Cryptography;
using System.Text;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Storage.S3;

namespace Backdafuckup.Storage.Tests;

/// <summary>
/// The S3 client against real S3-compatible services (spec 2026-11-27-0924): whole objects, ranges, paged listings,
/// conditional puts, uploads in parts, and an endpoint whose certificate is not trusted.
/// </summary>
public abstract class S3ObjectStoreTests(S3ServerFixture fixture) : IAsyncDisposable
{
    private readonly string _prefix = $"client/{Guid.NewGuid():N}";
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "bdfu-s3-tests", Guid.NewGuid().ToString("N"));
    private readonly List<S3ObjectStore> _stores = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Objects_are_put_read_by_range_listed_in_pages_and_deleted()
    {
        var store = Store(listPageSize: 2);
        for (var i = 0; i < 5; i++)
        {
            await store.PutAsync($"area/obj-{i}", Encoding.ASCII.GetBytes($"object number {i}"), ifAbsent: false, Ct);
        }

        await store.PutAsync("other", "x"u8.ToArray(), ifAbsent: false, Ct);
        var listed = await store.ListAsync("area/", Ct).ToListAsync(Ct);
        Assert.Equal(["area/obj-0", "area/obj-1", "area/obj-2", "area/obj-3", "area/obj-4"], listed.Select(o => o.Key));
        Assert.All(listed, o => Assert.Equal(15, o.Size));
        Assert.All(listed, o => Assert.True(Math.Abs((o.LastModified - DateTimeOffset.UtcNow).TotalMinutes) < 10, $"{o.LastModified}"));

        var range = new byte[6];
        await store.ReadRangeAsync("area/obj-3", 7, range, Ct);
        Assert.Equal("number", Encoding.ASCII.GetString(range));
        Assert.Equal(Encoding.ASCII.GetBytes("object number 2"), await store.TryGetAsync("area/obj-2", Ct));
        Assert.Equal(15, (await store.HeadAsync("area/obj-1", Ct))!.Size);

        var file = Path.Combine(Directory.CreateDirectory(_temp).FullName, "obj-4");
        await store.GetFileAsync("area/obj-4", file, Ct);
        Assert.Equal("object number 4", await File.ReadAllTextAsync(file, Ct));

        await store.DeleteAsync("area/obj-0", Ct);
        await store.DeleteAsync("area/never-there", Ct);
        Assert.Null(await store.HeadAsync("area/obj-0", Ct));
        Assert.Equal(4, await store.ListAsync("area/", Ct).CountAsync(Ct));
    }

    [Fact]
    public async Task A_put_that_must_not_overwrite_keeps_the_object_there()
    {
        var store = Store();
        await store.PutAsync("manifest.json", "first"u8.ToArray(), ifAbsent: true, Ct);
        await Assert.ThrowsAsync<ObjectExistsException>(() => store.PutAsync("manifest.json", "second"u8.ToArray(), ifAbsent: true, Ct));
        Assert.Equal("first"u8.ToArray(), await store.TryGetAsync("manifest.json", Ct));
    }

    [Fact]
    public async Task A_large_file_goes_up_in_parts_and_comes_back_whole()
    {
        var store = Store(multipartThreshold: 6L << 20, partSize: 5L << 20);
        var content = RandomNumberGenerator.GetBytes((11 << 20) + 12345);
        var file = Path.Combine(Directory.CreateDirectory(_temp).FullName, "large.pack");
        await File.WriteAllBytesAsync(file, content, Ct);
        await store.PutFileAsync("packs/ab/large.pack", file, Ct);

        Assert.Equal(content.Length, (await store.HeadAsync("packs/ab/large.pack", Ct))!.Size);
        var tail = new byte[1000];
        await store.ReadRangeAsync("packs/ab/large.pack", content.Length - 1000, tail, Ct);
        Assert.Equal(content.AsSpan(content.Length - 1000).ToArray(), tail);
        Assert.Equal(content, await store.TryGetAsync("packs/ab/large.pack", Ct));
        Assert.Equal(0, await store.AbortStaleUploadsAsync(DateTimeOffset.UtcNow.AddDays(1), Ct));
    }

    [Fact]
    public async Task A_missing_object_and_a_short_range_are_told_apart()
    {
        var store = Store();
        await store.PutAsync("short", new byte[100], ifAbsent: false, Ct);
        await Assert.ThrowsAsync<ObjectNotFoundException>(() => store.ReadRangeAsync("absent", 0, new byte[10], Ct));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadRangeAsync("short", 90, new byte[20], Ct));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadRangeAsync("short", 200, new byte[20], Ct));
        Assert.Null(await store.TryGetAsync("absent", Ct));
    }

    [Fact]
    public async Task An_endpoint_whose_certificate_is_not_trusted_is_refused_and_named_by_its_key()
    {
        var settings = fixture.Server.Settings(S3ServerFixture.Bucket, _prefix);
        var system = Track(new S3ObjectStore(settings with { TrustMode = TlsTrustMode.SystemCa, PinnedSpkiSha256 = [] }));
        var refused = await Assert.ThrowsAsync<IOException>(() => system.HeadAsync("anything", Ct));
        Assert.Contains(fixture.Server.SpkiSha256, refused.Message, StringComparison.Ordinal);
        Assert.Contains("pin its key", refused.Message, StringComparison.Ordinal);

        var wrong = Track(new S3ObjectStore(settings with { PinnedSpkiSha256 = [new string('0', 64)] }));
        await Assert.ThrowsAsync<IOException>(() => wrong.HeadAsync("anything", Ct));
        Assert.Throws<ArgumentException>(() => new S3ObjectStore(settings with { Endpoint = new Uri("http://localhost:9000") }));
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var store in _stores)
        {
            await store.DisposeAsync();
        }

        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    private S3ObjectStore Store(int listPageSize = 1000, long multipartThreshold = 256L << 20, long partSize = 64L << 20) =>
        Track(new S3ObjectStore(fixture.Server.Settings(S3ServerFixture.Bucket, _prefix)) { ListPageSize = listPageSize, MultipartThreshold = multipartThreshold, PartSize = partSize });

    private S3ObjectStore Track(S3ObjectStore store)
    {
        _stores.Add(store);
        return store;
    }
}

[Trait("Category", "Integration")]
public sealed class RustFsObjectStoreTests(RustFsFixture fixture) : S3ObjectStoreTests(fixture), IClassFixture<RustFsFixture>;

[Trait("Category", "Integration")]
public sealed class SiloObjectStoreTests(SiloFixture fixture) : S3ObjectStoreTests(fixture), IClassFixture<SiloFixture>;
