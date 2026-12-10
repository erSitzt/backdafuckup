namespace Backdafuckup.Contracts;

/// <summary>How long a managed proxy VM lives.</summary>
public enum ManagedProxyLifecycleDto
{
    /// <summary>Deployed once per cluster and kept running.</summary>
    Kept,

    /// <summary>Deployed when a run needs it, removed after the last run that uses it and the grace time.</summary>
    PerRun,
}

/// <summary>The network of a placement's proxy VMs: DHCP, or a static address from <paramref name="Addresses"/> ("a.b.c.d/nn" each).</summary>
public sealed record ManagedProxyNetworkDto(
    bool Dhcp,
    IReadOnlyList<string>? Addresses = null,
    string? Gateway = null,
    IReadOnlyList<string>? DnsServers = null,
    IReadOnlyList<string>? SearchDomains = null);

/// <summary>Where the proxy VMs for one cluster go (vCenter object ids); null folder or pool: the datacenter's VM folder, the cluster's root pool.</summary>
public sealed record ManagedProxyPlacementDto(
    string ComputeResourceId,
    string DatastoreId,
    string NetworkId,
    ManagedProxyNetworkDto Network,
    string? FolderId = null,
    string? ResourcePoolId = null);

/// <summary>The managed proxy VMs of a vCenter connection (spec 2026-12-10-1653).</summary>
/// <param name="SshKeys">Public keys for the user "bdfu" in the VMs; none: SSH is off.</param>
public sealed record ManagedProxySettingsDto(
    bool Enabled,
    ManagedProxyLifecycleDto Lifecycle,
    IReadOnlyList<ManagedProxyPlacementDto> Placements,
    int Cpus = 2,
    int MemoryMb = 2048,
    int DiskGb = 8,
    int GraceMinutes = 60,
    string NamePrefix = "bdfu-proxy",
    IReadOnlyList<string>? NtpServers = null,
    IReadOnlyList<string>? SshKeys = null);

/// <summary>A managed proxy VM.</summary>
/// <param name="State">deploying, starting, ready or removing.</param>
/// <param name="Leases">Runs using it now.</param>
public sealed record ManagedProxyVmDto(
    Guid ProxyId,
    string Name,
    string State,
    bool Online,
    string? ComputeResourceId,
    string? VmId,
    string? Address,
    string? ImageVersion,
    DateTimeOffset CreatedUtc,
    DateTimeOffset? LastUsedUtc,
    int Leases,
    string? Error);

/// <summary>The image of managed proxy VMs: where it comes from, its SHA-512, whether the server has it.</summary>
/// <param name="Url">Where the server downloads it; null for an image from the settings that is copied or uploaded.</param>
/// <param name="Folder">Where the server keeps it: an installation without internet access copies the file there.</param>
/// <param name="FromSettings">The server's settings name this image (such as the proxy appliance), not the pinned Debian cloud image.</param>
/// <param name="Problem">Why the last download started from the console failed.</param>
/// <param name="Downloading">A download runs: <paramref name="DownloadedBytes"/> of <paramref name="DownloadTotal"/> so far.</param>
public sealed record ManagedProxyImageDto(
    string Version,
    string FileName,
    string? Url,
    string Sha512,
    bool Present,
    long? Bytes,
    string? Folder = null,
    string? Problem = null,
    bool Downloading = false,
    long? DownloadedBytes = null,
    long? DownloadTotal = null,
    bool FromSettings = false);

/// <summary>A vCenter connection's managed proxy settings (null: never set), its proxy VMs and the image.</summary>
public sealed record ManagedProxiesDto(ManagedProxySettingsDto? Settings, IReadOnlyList<ManagedProxyVmDto> Proxies, ManagedProxyImageDto Image);

/// <summary>What the settings test found (empty: the placements resolve and the account has the privileges).</summary>
public sealed record ManagedProxyTestDto(IReadOnlyList<string> Problems);
