using System.Collections.Concurrent;
using System.Security.Cryptography;
using Backdafuckup.Core.Repository;
using Backdafuckup.Server.Data;
using Backdafuckup.Storage.Crypto;
using Backdafuckup.Storage.Remote;
using Backdafuckup.Tape.Crypto;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Engine;

/// <summary>
/// Keys of encrypted repositories (spec 2026-12-09-2316), from the shared key list (the keys tape pools use too).
/// Every repository gets its own repository key, derived from a key's KEK and the repository's id; the KEK never
/// leaves this server, a proxy that holds a repository gets only that repository's key.
/// </summary>
public sealed class RepositoryKeys(IDbContextFactory<AppDbContext> dbFactory, CredentialProtector protector)
{
    // Keys repositories asked for that this server does not have, by fingerprint: how their KEK is derived, so that
    // adding a key by its passphrase can try them (as it tries the keys tape labels name).
    private readonly ConcurrentDictionary<string, RepositoryEncryption> _wanted = new(StringComparer.Ordinal);

    /// <summary>The keys repositories asked for that are not in the key list (no key material: fingerprints and Argon2id parameters).</summary>
    public IReadOnlyList<RepositoryEncryption> Wanted => [.. _wanted.Values.OrderBy(e => e.Fingerprint, StringComparer.Ordinal)];

    /// <summary>
    /// What a repository that needs a key not in the list asked for; the message says which key and where to add it.
    /// </summary>
    public string Want(RepositoryEncryption encryption, string what)
    {
        ArgumentNullException.ThrowIfNull(encryption);

        // Only parameters a passphrase can sensibly be tried with: repo.json is not trusted, and a key added by passphrase
        // derives with them on this server.
        if (Plausible(encryption))
        {
            _wanted[encryption.Fingerprint] = encryption;
        }

        return $"{what} is encrypted with the key {encryption.Fingerprint}, which is not in this server's key list. " +
            "Add it under Settings → Keys (its key file, or its passphrase), then try again.";
    }

    private static bool Plausible(RepositoryEncryption e)
    {
        Span<byte> salt = stackalloc byte[64];
        return e.Kdf == TapeKdfParameters.Name && e.MemoryKiB is >= 8 and <= 4 * 1024 * 1024 && e.Iterations is >= 1 and <= 64 && e.Parallelism is >= 1 and <= 64
            && e.Fingerprint.Length <= 32 && Convert.TryFromBase64String(e.Salt, salt, out var length) && length >= 8;
    }

    /// <summary>A key was added: repositories that asked for it do not any more.</summary>
    public void Added(string fingerprint) => _wanted.TryRemove(fingerprint, out _);

    /// <summary>The setup of a new repository <paramref name="repositoryUuid"/> encrypted with key <paramref name="keyId"/>; the caller disposes its key.</summary>
    public async Task<(RepositoryEncryptionSetup Setup, string Fingerprint)> SetupAsync(Guid keyId, Guid repositoryUuid, CancellationToken cancellationToken)
    {
        var key = await FindAsync(keyId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"The key {keyId} is not in the key list (Settings → Keys).");
        return (Setup(key, repositoryUuid), key.Fingerprint);
    }

    /// <summary>The key of repository <paramref name="repositoryUuid"/> from key <paramref name="keyId"/>, as it travels to a proxy.</summary>
    public async Task<RepositoryKeyArgs> ArgsAsync(Guid keyId, Guid repositoryUuid, CancellationToken cancellationToken)
    {
        var (setup, _) = await SetupAsync(keyId, repositoryUuid, cancellationToken).ConfigureAwait(false);
        using (setup.Key)
        {
            return RepositoryKeyArgs.From(setup);
        }
    }

    /// <summary>The key in the list with this fingerprint and the key of repository <paramref name="repositoryUuid"/> from it; null: not in the list.</summary>
    public async Task<(Guid KeyId, RepositoryKeyArgs Args)?> ByFingerprintAsync(string fingerprint, Guid repositoryUuid, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var key = await db.TapeKeys.AsNoTracking().FirstOrDefaultAsync(k => k.Fingerprint == fingerprint, cancellationToken).ConfigureAwait(false);
        if (key is null)
        {
            return null;
        }

        var setup = Setup(key, repositoryUuid);
        using (setup.Key)
        {
            return (key.Id, RepositoryKeyArgs.From(setup));
        }
    }

    private async Task<TapeKeyEntity?> FindAsync(Guid keyId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.TapeKeys.AsNoTracking().FirstOrDefaultAsync(k => k.Id == keyId, cancellationToken).ConfigureAwait(false);
    }

    private RepositoryEncryptionSetup Setup(TapeKeyEntity key, Guid repositoryUuid)
    {
        var kek = Convert.FromBase64String(protector.Unprotect(key.ProtectedKek));
        try
        {
            return new RepositoryEncryptionSetup(
                repositoryUuid, RepositoryKey.FromKek(kek, repositoryUuid), key.Fingerprint, TapeKdfParameters.Name, key.MemoryKiB, key.Iterations, key.Parallelism, key.Salt);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
    }
}
