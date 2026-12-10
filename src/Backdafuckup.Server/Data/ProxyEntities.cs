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

    /// <summary>A managed proxy VM (spec 2026-12-10-1653): the vCenter connection that deployed it; null for a proxy set up by hand.</summary>
    public Guid? ManagedConnectionId { get; set; }

    /// <summary>Where a managed proxy VM stands (<see cref="ManagedProxyStates"/>).</summary>
    public string? ManagedState { get; set; }

    /// <summary>The cluster (compute resource) a managed proxy VM serves.</summary>
    public string? ManagedComputeResourceId { get; set; }

    /// <summary>The VM's id in vCenter, once cloned.</summary>
    public string? ManagedVmId { get; set; }

    /// <summary>Its static address from the placement's pool ("a.b.c.d/nn"); null with DHCP.</summary>
    public string? ManagedAddress { get; set; }

    /// <summary>The seed ISO still attached ("[datastore] folder/file.iso") and its datacenter; null once removed.</summary>
    public string? ManagedSeedFile { get; set; }

    public string? ManagedDatacenterId { get; set; }

    /// <summary>The image build it was made from.</summary>
    public string? ManagedImageVersion { get; set; }

    /// <summary>When a run last used it (or it became ready): per-run proxies go after the grace time.</summary>
    public DateTimeOffset? ManagedLastUsedUtc { get; set; }

    /// <summary>Why the last deploy or removal failed, or null.</summary>
    public string? ManagedError { get; set; }
}

/// <summary>The states of a managed proxy VM.</summary>
public static class ManagedProxyStates
{
    /// <summary>The record exists; the VM is being cloned (a crash here leaves a record the sweeper cleans up).</summary>
    public const string Deploying = "deploying";

    /// <summary>The VM runs; the server waits for its agent to enroll and connect.</summary>
    public const string Starting = "starting";

    /// <summary>Enrolled, its seed CD removed: it serves runs.</summary>
    public const string Ready = "ready";

    /// <summary>Its VM is being removed.</summary>
    public const string Removing = "removing";
}
