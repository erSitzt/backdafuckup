using Backdafuckup.Core.Repository;
using Backdafuckup.Storage.S3;
using Backdafuckup.Testing.ObjectStores;

namespace Backdafuckup.Storage.Tests;

/// <summary>An S3-compatible service in a container for the tests of one class, with the buckets "bdfu-tests" and "bdfu-lock" (Object Lock).</summary>
public abstract class S3ServerFixture : IAsyncLifetime
{
    public const string Bucket = "bdfu-tests";

    public const string LockBucket = "bdfu-lock";

    public S3TestServer Server { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Server = await StartAsync(TestContext.Current.CancellationToken);
        await Server.CreateBucketAsync(Bucket, TestContext.Current.CancellationToken);
        await Server.CreateBucketAsync(LockBucket, TestContext.Current.CancellationToken, objectLock: true);
    }

    public async ValueTask DisposeAsync()
    {
        if (Server is not null)
        {
            await Server.DisposeAsync();
        }

        GC.SuppressFinalize(this);
    }

    protected abstract Task<S3TestServer> StartAsync(CancellationToken cancellationToken);
}

public sealed class RustFsFixture : S3ServerFixture
{
    protected override Task<S3TestServer> StartAsync(CancellationToken cancellationToken) => S3TestServer.StartRustFsAsync(cancellationToken);
}

public sealed class SiloFixture : S3ServerFixture
{
    protected override Task<S3TestServer> StartAsync(CancellationToken cancellationToken) => S3TestServer.StartSiloAsync(cancellationToken);
}

/// <summary>The repository contract on a real S3 service (spec 2026-11-27-0924): each test in a prefix of its own.</summary>
public abstract class S3RepositoryContractTests(S3ServerFixture fixture) : RepositoryContractTests
{
    /// <summary>Whether the repository is encrypted (spec 2026-12-09-2316).</summary>
    protected virtual bool Encrypted => false;

    protected override int ExpectedFormatVersion => Encrypted ? 3 : base.ExpectedFormatVersion;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "bdfu-contract-tests", Guid.NewGuid().ToString("N"));
    private LocalDirectoryRepository? _repository;

    protected override async Task<IBackupRepository> CreateAsync() =>
        _repository = await ObjectStoreRepository.CreateAsync(
            new S3ObjectStore(fixture.Server.Settings(S3ServerFixture.Bucket, $"contract/{Guid.NewGuid():N}")), _root,
            new ObjectStoreOptions { OwnerId = Guid.NewGuid(), OwnerName = "contract tests" }, TestContext.Current.CancellationToken, ChunkSize, 3, Time, 4 * (ChunkSize + 1024),
            Encrypted ? TestEncryption.NewSetup() : null);

    public override async ValueTask DisposeAsync()
    {
        if (_repository is not null)
        {
            await _repository.DisposeAsync();
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}

[Trait("Category", "Integration")]
public sealed class RustFsRepositoryContractTests(RustFsFixture fixture) : S3RepositoryContractTests(fixture), IClassFixture<RustFsFixture>;

[Trait("Category", "Integration")]
public sealed class EncryptedRustFsRepositoryContractTests(RustFsFixture fixture) : S3RepositoryContractTests(fixture), IClassFixture<RustFsFixture>
{
    protected override bool Encrypted => true;
}

[Trait("Category", "Integration")]
public sealed class SiloRepositoryContractTests(SiloFixture fixture) : S3RepositoryContractTests(fixture), IClassFixture<SiloFixture>;
