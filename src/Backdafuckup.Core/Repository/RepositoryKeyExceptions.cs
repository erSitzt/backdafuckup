namespace Backdafuckup.Core.Repository;

/// <summary>An encrypted repository was opened without its key.</summary>
public sealed class RepositoryKeyRequiredException(Guid repositoryId, string location, RepositoryEncryption encryption)
    : InvalidOperationException(
        $"The repository {repositoryId} at {location} is encrypted with the key {encryption.Fingerprint}, which was not given. " +
        "Add that key (its key file or its passphrase), then open the repository again.")
{
    public Guid RepositoryId { get; } = repositoryId;

    public string Location { get; } = location;

    /// <summary>The key's fingerprint and how its KEK is derived from the passphrase.</summary>
    public RepositoryEncryption Encryption { get; } = encryption;
}

/// <summary>The key given for an encrypted repository does not open it (another key, or <c>repo.json</c> was changed).</summary>
public sealed class RepositoryKeyMismatchException(Guid repositoryId, string location, string fingerprint)
    : InvalidOperationException(
        $"The key given for the repository {repositoryId} at {location} does not open it: it is not the key {fingerprint}, " +
        "or the repository's repo.json was changed.")
{
    public Guid RepositoryId { get; } = repositoryId;

    public string Location { get; } = location;

    public string Fingerprint { get; } = fingerprint;
}
