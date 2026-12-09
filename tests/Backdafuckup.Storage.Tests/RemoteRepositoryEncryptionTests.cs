using System.Security.Cryptography;
using Backdafuckup.Core.Repository;
using Backdafuckup.Storage.Remote;
using Microsoft.Extensions.Time.Testing;

namespace Backdafuckup.Storage.Tests;

/// <summary>
/// Encrypted repositories on another host (spec 2026-12-09-2316): the repository key travels with create and open, a
/// missing or wrong key comes back as the same typed error the server handles, and a repository found where one was to
/// be created asks for its own key.
/// </summary>
[Trait("Category", "Unit")]
public sealed class RemoteRepositoryEncryptionTests : IAsyncDisposable
{
    private const int ChunkSize = 64 * 1024;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bdfu-remote-encryption-tests", Guid.NewGuid().ToString("N"));
    private readonly CancellationTokenSource _stop = new();
    private readonly RepositoryHost _host = new(new FakeTimeProvider(DateTimeOffset.UtcNow));
    private readonly RepositoryCaller _caller;
    private readonly Task _serving;

    public RemoteRepositoryEncryptionTests()
    {
        var hostSide = new List<RepositoryLane>();
        var callerSide = new List<RepositoryLane>();
        for (var i = 0; i < 2; i++)
        {
            var (a, b) = InMemoryWebSockets.Pair();
            hostSide.Add(new RepositoryLane(a));
            callerSide.Add(new RepositoryLane(b));
        }

        _serving = _host.ServeAsync(hostSide, _stop.Token);
        _caller = new RepositoryCaller(callerSide, "test host");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_key_opens_it_and_without_it_or_with_another_the_host_says_which_key_it_needs()
    {
        var kek = RandomNumberGenerator.GetBytes(32);
        var key = RepositoryKeyArgs.From(TestEncryption.NewSetup(kek));
        Assert.DoesNotContain(key.Key, key.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(key.Key, new OpenArgs(Guid.NewGuid(), _root, null, 20, 1, Encryption: key).ToString(), StringComparison.Ordinal);

        var id = Guid.NewGuid();
        var created = await _caller.CallAsync<OpenedRepository>(RepoOp.Create, new CreateArgs(id, _root, ChunkSize, 3, 4 * (ChunkSize + 1024), Encryption: key), Ct);
        Assert.Equal((key.RepositoryUuid, TestEncryption.Fingerprint, 3, false), (created.RepositoryUuid, created.EncryptionFingerprint, created.FormatVersion, created.Imported));
        await _caller.CallAsync(RepoOp.Close, new RepoArgs(id), Ct);

        // Without a key: the error names the repository and the key, as the server needs them to look the key up.
        var required = await Assert.ThrowsAsync<RepositoryKeyRequiredException>(() => new RemoteRepository(id, _root, key.RepositoryUuid, () => _caller, "test host").EnsureOpenAsync(Ct));
        Assert.Equal((key.RepositoryUuid, TestEncryption.Fingerprint, "argon2id", key.Salt), (required.RepositoryId, required.Encryption.Fingerprint, required.Encryption.Kdf, required.Encryption.Salt));

        // Another KEK, derived for the same repository: the wrong key.
        var wrong = RepositoryKeyArgs.From(TestEncryption.NewSetup(repositoryId: key.RepositoryUuid));
        var mismatch = await Assert.ThrowsAsync<RepositoryKeyMismatchException>(() => new RemoteRepository(id, _root, key.RepositoryUuid, () => _caller, "test host", encryption: wrong).EnsureOpenAsync(Ct));
        Assert.Equal((key.RepositoryUuid, TestEncryption.Fingerprint), (mismatch.RepositoryId, mismatch.Fingerprint));

        // A key derived for another repository is not even tried.
        var other = RepositoryKeyArgs.From(TestEncryption.NewSetup(kek));
        await Assert.ThrowsAsync<ArgumentException>(() => new RemoteRepository(id, _root, key.RepositoryUuid, () => _caller, "test host", encryption: other).EnsureOpenAsync(Ct));

        var repository = new RemoteRepository(id, _root, key.RepositoryUuid, () => _caller, "test host", encryption: key);
        await repository.EnsureOpenAsync(Ct);
        Assert.Equal(TestEncryption.Fingerprint, repository.EncryptionFingerprint);
    }

    [Fact]
    public async Task An_encrypted_repository_found_where_one_is_created_asks_for_its_own_key_and_opens_with_it()
    {
        var kek = RandomNumberGenerator.GetBytes(32);
        var existing = TestEncryption.NewSetup(kek);
        await using (await LocalDirectoryRepository.CreateAsync(_root, Ct, ChunkSize, 3, null, 4 * (ChunkSize + 1024), existing))
        {
        }

        // The server sends a key derived for the new repository it meant to create; the one there needs its own.
        var meantForNew = RepositoryKeyArgs.From(TestEncryption.NewSetup(kek));
        var id = Guid.NewGuid();
        var required = await Assert.ThrowsAsync<RepositoryKeyRequiredException>(() =>
            _caller.CallAsync<OpenedRepository>(RepoOp.Create, new CreateArgs(id, _root, ChunkSize, 3, 4 * (ChunkSize + 1024), Encryption: meantForNew), Ct));
        Assert.Equal(existing.RepositoryId, required.RepositoryId);

        var opened = await _caller.CallAsync<OpenedRepository>(
            RepoOp.Create, new CreateArgs(id, _root, ChunkSize, 3, 4 * (ChunkSize + 1024), Encryption: RepositoryKeyArgs.From(TestEncryption.NewSetup(kek, required.RepositoryId))), Ct);
        Assert.True(opened.Imported);
        Assert.Equal((existing.RepositoryId, TestEncryption.Fingerprint), (opened.RepositoryUuid, opened.EncryptionFingerprint));
    }

    public async ValueTask DisposeAsync()
    {
        await _caller.DisposeAsync();
        await _stop.CancelAsync();
        try
        {
            await _serving;
        }
        catch (Exception)
        {
            // Stopped.
        }

        await _host.DisposeAsync();
        _stop.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
