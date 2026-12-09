using System.Security.Cryptography;
using Backdafuckup.Storage.Crypto;

namespace Backdafuckup.Storage.Tests;

/// <summary>Encryption setups for tests: a random KEK instead of one from a passphrase (no Argon2 in hot tests).</summary>
internal static class TestEncryption
{
    public const string Fingerprint = "ABCD-EF01-2345-6789";

    public static RepositoryEncryptionSetup NewSetup(byte[]? kek = null, Guid? repositoryId = null)
    {
        kek ??= RandomNumberGenerator.GetBytes(32);
        var id = repositoryId ?? Guid.CreateVersion7();
        return new RepositoryEncryptionSetup(id, RepositoryKey.FromKek(kek, id), Fingerprint, "argon2id", 1024, 1, 1, Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)));
    }
}
