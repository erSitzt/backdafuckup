using Backdafuckup.Core.Repository;

namespace Backdafuckup.Storage.Crypto;

/// <summary>
/// What a new encrypted repository needs: its id (chosen by the caller, because the key is derived for it), its key, and
/// how <c>repo.json</c> describes the key encryption key it comes from (fingerprint and Argon2id parameters, no key
/// material), so that another server can add the key by its passphrase.
/// </summary>
public sealed record RepositoryEncryptionSetup(Guid RepositoryId, RepositoryKey Key, string Fingerprint, string Kdf, int MemoryKiB, int Iterations, int Parallelism, string Salt)
{
    /// <summary>The descriptor of a new repository made encrypted: format 3, the feature, and the key's description with its check.</summary>
    internal RepositoryDescriptor Apply(RepositoryDescriptor descriptor)
    {
        if (!descriptor.IsPacked)
        {
            throw new ArgumentException("An encrypted repository keeps its chunks in packs; give it a pack size.", nameof(descriptor));
        }

        var features = (descriptor.Features ?? []).Append(RepositoryDescriptor.EncryptionFeature).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var result = descriptor with
        {
            FormatVersion = RepositoryDescriptor.FeatureFormatVersion,
            RepositoryId = RepositoryId,
            Features = features,
            Encryption = new RepositoryEncryption(RepositoryEncryption.Aes256Gcm, Fingerprint, Kdf, MemoryKiB, Iterations, Parallelism, Salt, Check: string.Empty),
        };

        using var cipher = new RepositoryCipher(Key);
        return result with { Encryption = result.Encryption with { Check = cipher.DescriptorCheck(result) } };
    }
}
