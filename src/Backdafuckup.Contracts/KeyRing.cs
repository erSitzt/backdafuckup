namespace Backdafuckup.Contracts;

/// <summary>
/// The server's key ring: how many keys it has, the newest one, and its last export. <see cref="Current"/>: the last
/// export holds every key the ring has now; after a new key (the ring adds one about every 90 days) it must be exported
/// again, or the secrets stored since cannot be read with the old file.
/// </summary>
/// <param name="MachineBound">On Windows the keys on disk can only be read on this machine (DPAPI): only an export brings them to another one.</param>
public sealed record KeyRingStatusDto(
    int Keys,
    DateTimeOffset? NewestKeyCreatedUtc,
    bool MachineBound,
    DateTimeOffset? ExportedUtc,
    string? ExportedBy,
    int ExportedKeys,
    bool Current,
    int MinPassphraseLength);

/// <summary>Exports the key ring, encrypted with <see cref="Passphrase"/>.</summary>
public sealed record KeyRingExportDto
{
    public required string Passphrase { get; init; }
}
