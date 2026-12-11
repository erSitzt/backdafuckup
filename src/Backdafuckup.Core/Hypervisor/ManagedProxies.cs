using Backdafuckup.Core.Operations;

namespace Backdafuckup.Core.Hypervisor;

/// <summary>How long a managed proxy VM lives.</summary>
public enum ManagedProxyLifecycle
{
    /// <summary>Deployed once, kept and updated like any proxy; removed only by the administrator.</summary>
    Kept,

    /// <summary>Deployed when a run needs one, removed after the last run that uses it and a grace time.</summary>
    PerRun,
}

/// <summary>
/// Proxy VMs the server deploys itself in a vCenter, so that HotAdd needs no proxy VM set up by hand (spec
/// 2026-12-10-1653). Kept on the connection.
/// </summary>
/// <param name="Placements">Where a proxy VM goes, one per cluster (or standalone host) whose VMs it serves.</param>
/// <param name="GraceMinutes"><see cref="ManagedProxyLifecycle.PerRun"/>: how long an unused proxy VM stays for the next run.</param>
/// <param name="NamePrefix">The VMs' and proxies' names start with it, followed by the cluster's name and a number.</param>
/// <param name="NtpServers">For the guest's clock (the cloud image has no VMware Tools to set it); empty: the DHCP's or Debian's.</param>
/// <param name="SshKeys">Public keys for the user "bdfu" (sudo, no password); none: SSH is turned off in the proxy VMs.</param>
public sealed record ManagedProxyConfig(
    bool Enabled,
    ManagedProxyLifecycle Lifecycle,
    IReadOnlyList<ManagedProxyPlacement> Placements,
    int Cpus = 2,
    int MemoryMb = 2048,
    int DiskGb = 8,
    int GraceMinutes = 60,
    string NamePrefix = "bdfu-proxy",
    IReadOnlyList<string>? NtpServers = null,
    IReadOnlyList<string>? SshKeys = null)
{
    public const int MinCpus = 1;
    public const int MaxCpus = 16;
    public const int MinMemoryMb = 1024;
    public const int MaxMemoryMb = 65536;
    public const int MinDiskGb = 6;
    public const int MaxDiskGb = 256;

    /// <summary>The placement for a VM's cluster (or standalone host's compute resource), or null.</summary>
    public ManagedProxyPlacement? PlacementFor(string? computeResourceId) =>
        computeResourceId is null ? null : Placements.FirstOrDefault(p => string.Equals(p.ComputeResourceId, computeResourceId, StringComparison.Ordinal));

    /// <summary>What is wrong with the settings, or an empty list.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (Cpus is < MinCpus or > MaxCpus)
        {
            problems.Add($"vCPUs must be {MinCpus} to {MaxCpus}.");
        }

        if (MemoryMb is < MinMemoryMb or > MaxMemoryMb)
        {
            problems.Add($"Memory must be {MinMemoryMb} to {MaxMemoryMb} MB.");
        }

        if (DiskGb is < MinDiskGb or > MaxDiskGb)
        {
            problems.Add($"The disk must be {MinDiskGb} to {MaxDiskGb} GB.");
        }

        if (GraceMinutes is < 0 or > 7 * 24 * 60)
        {
            problems.Add("The grace time must be 0 to 10080 minutes.");
        }

        if (string.IsNullOrWhiteSpace(NamePrefix) || NamePrefix.Length > 40 || NamePrefix.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
        {
            problems.Add("The name prefix needs 1 to 40 letters, digits, '-' or '_'.");
        }

        foreach (var server in NtpServers ?? [])
        {
            if (Uri.CheckHostName(server) == UriHostNameType.Unknown)
            {
                problems.Add($"NTP server '{server}' is no host name or address.");
            }
        }

        foreach (var key in SshKeys ?? [])
        {
            if (key.Split(' ', StringSplitOptions.RemoveEmptyEntries) is not [var type, _, ..] || !(type.StartsWith("ssh-", StringComparison.Ordinal) || type.StartsWith("ecdsa-", StringComparison.Ordinal))
                || key.Contains('\n', StringComparison.Ordinal))
            {
                problems.Add("An SSH key must be one line in the form \"ssh-ed25519 AAAA… comment\".");
                break;
            }
        }

        if (Enabled && Placements.Count == 0)
        {
            problems.Add("Add a placement for at least one cluster.");
        }

        foreach (var group in Placements.GroupBy(p => p.ComputeResourceId, StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            problems.Add($"Cluster {group.Key} has more than one placement.");
        }

        foreach (var placement in Placements)
        {
            problems.AddRange(placement.Problems());
        }

        return problems;
    }
}

/// <summary>Where the proxy VMs for one cluster go (vCenter object ids).</summary>
/// <param name="ComputeResourceId">The cluster (or a standalone host's compute resource) whose VMs they serve and where they run.</param>
/// <param name="FolderId">The VM folder; null: the datacenter's VM folder.</param>
/// <param name="ResourcePoolId">Null: the cluster's root resource pool.</param>
public sealed record ManagedProxyPlacement(
    string ComputeResourceId,
    string DatastoreId,
    string NetworkId,
    ManagedProxyNetwork Network,
    string? FolderId = null,
    string? ResourcePoolId = null)
{
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(ComputeResourceId) || string.IsNullOrWhiteSpace(DatastoreId) || string.IsNullOrWhiteSpace(NetworkId))
        {
            problems.Add("A placement needs a cluster, a datastore and a network.");
        }

        problems.AddRange(Network.Problems().Select(p => $"Cluster {ComputeResourceId}: {p}"));
        return problems;
    }
}

/// <summary>The guest network of the proxy VMs: DHCP, or addresses from a static pool.</summary>
/// <param name="Addresses">Static: the addresses the proxy VMs take, each with its prefix ("192.0.2.20/24").</param>
public sealed record ManagedProxyNetwork(
    bool Dhcp,
    IReadOnlyList<string>? Addresses = null,
    string? Gateway = null,
    IReadOnlyList<string>? DnsServers = null,
    IReadOnlyList<string>? SearchDomains = null)
{
    public IReadOnlyList<string> Problems()
    {
        if (Dhcp)
        {
            return [];
        }

        var problems = new List<string>();
        if (Addresses is not { Count: > 0 })
        {
            problems.Add("A static network needs at least one address.");
        }

        foreach (var address in Addresses ?? [])
        {
            if (ParseAddress(address) is null)
            {
                problems.Add($"'{address}' is no address with a prefix (192.0.2.20/24).");
            }
        }

        if (Gateway is { Length: > 0 } gateway && !System.Net.IPAddress.TryParse(gateway, out _))
        {
            problems.Add($"The gateway '{gateway}' is no IP address.");
        }

        foreach (var dns in DnsServers ?? [])
        {
            if (!System.Net.IPAddress.TryParse(dns, out _))
            {
                problems.Add($"The DNS server '{dns}' is no IP address.");
            }
        }

        return problems;
    }

    /// <summary>"192.0.2.20/24" as address and prefix length, or null.</summary>
    public static (System.Net.IPAddress Address, int Prefix)? ParseAddress(string? text)
    {
        var parts = text?.Split('/') ?? [];
        if (parts.Length != 2 || !System.Net.IPAddress.TryParse(parts[0], out var ip)
            || !int.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var prefix))
        {
            return null;
        }

        var max = ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? 128 : 32;
        return prefix is >= 1 && prefix <= max ? (ip, prefix) : null;
    }
}

/// <summary>A proxy VM to deploy.</summary>
/// <param name="SeedIso">The cloud-init NoCloud seed (ISO 9660, label CIDATA): network, install command, NTP.</param>
public sealed record ManagedProxyDeployment(
    Guid ProxyId,
    string VmName,
    ManagedProxyPlacement Placement,
    int Cpus,
    int MemoryMb,
    int DiskGb,
    byte[] SeedIso);

/// <summary>A deployed proxy VM.</summary>
/// <param name="SeedFile">The seed ISO's datastore path ("[datastore] folder/file.iso"), removed once the proxy enrolled.</param>
/// <param name="DatacenterId">The datacenter of the seed's datastore.</param>
public sealed record ManagedProxyVm(string VmId, string Name, string? SeedFile, string? DatacenterId);

/// <summary>A VM marked as a managed proxy of this server (<see cref="Guid.Empty"/> for a template), or a template.</summary>
/// <param name="ImageVersion">A template: the image build it was made from.</param>
public sealed record ManagedProxyVmInfo(string VmId, string Name, Guid ProxyId, string PowerState, bool IsTemplate, string? ImageVersion = null, string? DatastoreId = null);

/// <summary>The disk image proxy VMs are made from (the raw disk of a cloud image).</summary>
public interface IManagedProxyImage
{
    /// <summary>Names the image and its build ("debian-13-genericcloud-amd64-20261209-2687"); part of the template's name.</summary>
    string Version { get; }

    /// <summary>The raw disk's size in bytes (a multiple of 512).</summary>
    long Length { get; }

    /// <summary>The raw disk, from its first byte; the caller disposes it.</summary>
    Task<Stream> OpenAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Deploys and removes managed proxy VMs on a hypervisor (vSphere). Optional on an <see cref="IHypervisorSession"/>. It
/// touches only VMs it marked as managed proxies of this server.
/// </summary>
public interface IManagedProxyPlatform
{
    /// <summary>What keeps the settings from working (objects that do not exist, privileges that are missing); empty: none.</summary>
    Task<IReadOnlyList<string>> CheckManagedProxiesAsync(ManagedProxyConfig config, CancellationToken cancellationToken);

    /// <summary>
    /// Deploys a proxy VM: makes the placement's template from <paramref name="image"/> if it has none yet, clones it with
    /// the seed as its CD-ROM, sizes it and powers it on.
    /// </summary>
    Task<ManagedProxyVm> DeployManagedProxyAsync(ManagedProxyDeployment deployment, IManagedProxyImage image, IOperationLog log, CancellationToken cancellationToken);

    /// <summary>After the proxy enrolled: disconnects its seed and deletes the seed file (it holds the spent install token).</summary>
    Task FinishManagedProxyAsync(ManagedProxyVm vm, IOperationLog log, CancellationToken cancellationToken);

    /// <summary>
    /// Powers off and destroys the proxy VM of <paramref name="proxyId"/> (with <see cref="Guid.Empty"/>: a proxy template), and its
    /// seed ISO if one is still attached; refuses a VM not marked so. A VM that is gone is fine.
    /// </summary>
    Task RemoveManagedProxyAsync(string vmId, Guid proxyId, IOperationLog log, CancellationToken cancellationToken);

    /// <summary>The VMs and templates marked as managed proxies of this server.</summary>
    Task<IReadOnlyList<ManagedProxyVmInfo>> FindManagedProxiesAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Deletes the seed ISO of <paramref name="proxyId"/> next to every proxy template, where a deployment that never got to
    /// its clone (the server stopped in between) left it. A seed that is not there is fine.
    /// </summary>
    Task RemoveManagedProxySeedAsync(Guid proxyId, IOperationLog log, CancellationToken cancellationToken);
}

/// <summary>What a run needs a managed proxy for.</summary>
/// <param name="ComputeResourceId">The cluster (or standalone host's compute resource) of the VM whose disks it reads or writes.</param>
/// <param name="DatastoreIds">The datastores it must see.</param>
/// <param name="Purpose">For the log: "the backup of VM app01".</param>
public sealed record ManagedProxyNeed(string? ComputeResourceId, IReadOnlyList<string> DatastoreIds, string Purpose);

/// <summary>A managed proxy a run uses; disposing it ends the use (a per-run proxy is removed after the grace time).</summary>
public interface IManagedProxyLease : IAsyncDisposable
{
    Guid ProxyId { get; }

    string Name { get; }
}

/// <summary>Hands out managed proxies to runs: an existing one, or a new one it deploys and waits for.</summary>
public interface IManagedProxyBroker
{
    /// <summary>
    /// A connected managed proxy for <paramref name="need"/>, deployed first if there is none; null when managed proxies
    /// are off for the connection or have no placement for the VM's cluster (the log says which).
    /// </summary>
    Task<IManagedProxyLease?> AcquireAsync(Guid connectionId, ManagedProxyNeed need, IOperationLog log, CancellationToken cancellationToken);
}
