using Backdafuckup.Core.HyperV;
using Backdafuckup.Core.Hypervisor;

namespace Backdafuckup.HyperV;

/// <summary>Timeouts of the Hyper-V provider.</summary>
public sealed class HyperVOptions
{
    /// <summary>How long a host agent may take for one operation (inventory, reference points, a new VM).</summary>
    public TimeSpan CommandTimeout { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>How long a recovery checkpoint may take (VSS in the guest, with every writer).</summary>
    public TimeSpan CheckpointTimeout { get; set; } = TimeSpan.FromMinutes(15);
}

/// <summary>What the Hyper-V provider records in the artifact ledger and the restore point.</summary>
public static class HyperVArtifactKinds
{
    /// <summary>A recovery checkpoint of a backup (native id: its id; reference: the VM id).</summary>
    public const string Checkpoint = "hyperv-checkpoint";

    /// <summary>A VHDX file a restore created (native id: its path; reference: the host agent's proxy id).</summary>
    public const string RestoredDisk = "hyperv-restored-disk";

    /// <summary>A VM a restore created (native id: its id; reference: the host agent's proxy id).</summary>
    public const string RestoredVm = "hyperv-restored-vm";

    /// <summary>The disks an instant recovery presents on a host (native id: the presentation's id; reference: the host agent's proxy id).</summary>
    public const string InstantDisks = "hyperv-instant-disks";

    /// <summary>The VM of an instant recovery (native id: its id; reference: the host agent's proxy id).</summary>
    public const string InstantVm = "hyperv-instant-vm";

    /// <summary>The safety checkpoint of a quick rollback (native id: its id; reference: the VM id).</summary>
    public const string RollbackCheckpoint = "hyperv-rollback-checkpoint";

    /// <summary>The format of the VM configuration stored with a restore point (<see cref="HyperVVmConfig"/>).</summary>
    public const string MetadataFormat = "hyperv-vm-v1";

    /// <summary>The transport of a disk read from its frozen VHDX file by the host agent.</summary>
    public const string Transport = "vhdx";

    /// <summary>The name our recovery checkpoints start with.</summary>
    public const string CheckpointPrefix = "backdafuckup";
}

/// <summary>
/// Hyper-V hosts and failover clusters (spec 2026-12-13-2014). The provider talks to them only through the host agents
/// (the Windows proxy agent with the Hyper-V capability on each host or node): no WinRM, no remote WMI.
/// </summary>
public sealed class HyperVProvider(IHyperVHosts hosts, HyperVOptions? options = null) : IHypervisorProvider
{
    public HypervisorKind Kind => HypervisorKind.HyperV;

    internal IHyperVHosts Hosts => hosts;

    internal HyperVOptions Options { get; } = options ?? new HyperVOptions();

    public Task<CertificateProbe> ProbeCertificateAsync(string address, int port, CancellationToken cancellationToken) =>
        throw new NotSupportedException("A Hyper-V connection has no certificate to trust: the server talks to the host agents, which connect to it.");

    public Task<ConnectResult> TestConnectionAsync(ConnectionSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var topology = HyperVTopology.Resolve(hosts, settings.Address);
        if (topology.Refusal is { } refusal)
        {
            return Task.FromResult(new ConnectResult(false, refusal, null, [], []));
        }

        return Task.FromResult(new ConnectResult(true, null, topology.Platform(settings.Address), [], []));
    }

    public Task<IHypervisorSession> OpenAsync(ConnectionSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return Task.FromResult<IHypervisorSession>(new HyperVHypervisorSession(this, settings));
    }
}

/// <summary>
/// The host agents behind a connection's address: the one host it names, or every node of the cluster it names. A
/// cluster needs an agent on every node, because a live migration moves a VM's backups to whichever node owns it.
/// </summary>
internal sealed record HyperVTopology(IReadOnlyList<HyperVHostAgent> Agents, HyperVClusterFacts? Cluster, IReadOnlyList<string> MissingNodes, string Address)
{
    public static HyperVTopology Resolve(IHyperVHosts hosts, string address)
    {
        var answering = hosts.Hosts().Where(h => h.Host.Answers(address))
            .GroupBy(h => h.Host.ComputerName, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
        var cluster = answering.Select(a => a.Host.Cluster).FirstOrDefault(c => c is not null && NamesCluster(c, address));
        if (cluster is null)
        {
            return new HyperVTopology(answering.Take(1).ToList(), null, [], address);
        }

        var nodes = answering.Where(a => a.Host.Cluster is { } c && string.Equals(c.Name, cluster.Name, StringComparison.OrdinalIgnoreCase)).ToList();
        var missing = cluster.Nodes.Where(n => !nodes.Any(a => string.Equals(a.Host.ComputerName, n, StringComparison.OrdinalIgnoreCase))).ToList();
        return new HyperVTopology(nodes, cluster, missing, address);
    }

    /// <summary>Why the connection cannot be used, or null.</summary>
    public string? Refusal => Agents.Count == 0
        ? $"No host agent answers for {Address}: install the host agent (the Windows proxy agent) on the Hyper-V host, or on every node of the cluster, " +
          "and give the host's or the cluster's name as it reports itself (computer name, DNS name, or the cluster name)."
        : Cluster is null && Agents[0].Host.Cluster is { } partOf
            ? $"{Agents[0].Host.ComputerName} ({Address}) is a node of the failover cluster {partOf.Name}: add the cluster ({partOf.Fqdn}) instead, " +
              "so that its VMs are found on whichever node owns them."
        : MissingNodes.Count > 0
            ? $"Cluster {Cluster!.Name} ({Address}): the nodes {string.Join(", ", MissingNodes)} have no host agent connected (connected: {string.Join(", ", Agents.Select(a => a.Host.ComputerName))}). " +
              "Every node needs one, because a VM's backup runs on the node that owns it."
            : null;

    public PlatformInfo Platform(string address)
    {
        var first = Agents[0].Host;
        return Cluster is { } cluster
            ? new PlatformInfo($"hyperv-cluster:{cluster.Fqdn.ToLowerInvariant()}", cluster.Name, address, "Hyper-V failover cluster", first.OsVersion)
            : new PlatformInfo($"hyperv-host:{first.Fqdn.ToLowerInvariant()}", first.ComputerName, address, "Hyper-V", first.OsVersion);
    }

    /// <summary>Throws with <see cref="Refusal"/> when the connection cannot be used.</summary>
    public HyperVTopology Usable() => Refusal is { } refusal ? throw new InvalidOperationException(refusal) : this;

    /// <summary>
    /// Like <see cref="Usable"/>, but other nodes of a cluster may be without their agent for a while (one updating): for
    /// what runs on one host only, such as an instant recovery.
    /// </summary>
    public HyperVTopology Answering() => MissingNodes.Count == 0 && Refusal is { } refusal
        ? throw (Agents.Count == 0 ? new HyperVHostAgentMissingException(refusal) : new InvalidOperationException(refusal))
        : this;

    private static bool NamesCluster(HyperVClusterFacts cluster, string address)
    {
        var a = address.Trim().TrimEnd('.');
        return string.Equals(a, cluster.Name, StringComparison.OrdinalIgnoreCase) || string.Equals(a, cluster.Fqdn, StringComparison.OrdinalIgnoreCase)
            || string.Equals(a, cluster.Fqdn.Split('.')[0], StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// The host agent a Hyper-V operation needs is not connected to this server: it is not installed, or it has not connected
/// again yet after a restart of this server or of the agent.
/// </summary>
public sealed class HyperVHostAgentMissingException(string message) : InvalidOperationException(message);
