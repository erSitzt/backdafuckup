namespace Backdafuckup.Server.Data;

/// <summary>
/// A backup proxy. Its secrets are kept only as SHA-256 hashes: the one-time install token (valid until
/// <see cref="InstallTokenExpiresUtc"/>) and, after enrollment, the agent's key.
/// </summary>
public sealed class ProxyEntity
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public required string Name { get; set; }

    public DateTimeOffset CreatedUtc { get; set; }

    public byte[]? InstallTokenHash { get; set; }

    public DateTimeOffset? InstallTokenExpiresUtc { get; set; }

    public byte[]? KeyHash { get; set; }

    public DateTimeOffset? EnrolledUtc { get; set; }

    public DateTimeOffset? LastSeenUtc { get; set; }

    /// <summary>Where it connected from last (address:port).</summary>
    public string? LastAddress { get; set; }

    public string? HostName { get; set; }

    public string? AgentVersion { get; set; }

    /// <summary>Where the agent runs (<see cref="Core.Proxies.ProxyPlatforms"/>), from its last hello; null before the first.</summary>
    public string? Platform { get; set; }

    /// <summary>The SMBIOS UUID of the machine (finds the proxy's VM in vCenter).</summary>
    public string? SmbiosUuid { get; set; }

    public string? BiosSerial { get; set; }

    /// <summary>
    /// The proxy may serve its machine's tape drives and changers (a tape host like a tape agent). Off by default: until it
    /// is turned on, the agent opens no tape channel and touches no tape device.
    /// </summary>
    public bool TapeEnabled { get; set; }

    /// <summary>
    /// The proxy may prepare repository disks: log in to a target the admin names, and partition, format and mount a blank
    /// LUN of it (spec 2026-11-24-1246, stage 2). Off by default; the console turns it on per proxy.
    /// </summary>
    public bool RepositoryDisksEnabled { get; set; }

    /// <summary>
    /// Jobs and restores that choose their proxies automatically leave this proxy out: it reads sources and moves data only
    /// for jobs that name it. Repositories and tape it holds are served as before. Off by default.
    /// </summary>
    public bool ExcludeFromAutomatic { get; set; }
}
