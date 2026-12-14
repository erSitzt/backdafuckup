using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Reflection;
using Backdafuckup.Contracts;
using Backdafuckup.Core.HyperV;
using Backdafuckup.Core.Proxies;
using Backdafuckup.Proxy;
using Backdafuckup.Proxy.HyperV;
using Backdafuckup.Testing.HyperV;
using Backdafuckup.Testing.Proxy;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Demo;

/// <summary>
/// The demo company's Hyper-V failover cluster: two fake nodes with one cluster shared volume, and a host agent on each
/// node (the Windows proxy agent's client with the Hyper-V module), enrolled through the API and connected to the demo
/// server until it stops. The fakes keep their files in the demo's folder; the nodes report Windows names and paths.
/// </summary>
internal sealed class DemoHyperVCluster : IAsyncDisposable
{
    /// <summary>The cluster shared volume as Windows names it (its label) and where every node mounts it.</summary>
    public const string SharedVolume = "CSV-01";

    public const string SharedVolumePath = @"C:\ClusterStorage\Volume1";

    /// <summary>Windows Server 2025 on both nodes.</summary>
    public const string OsVersion = "10.0.26100";

    public static readonly IReadOnlyList<string> Switches = ["Server LAN", "Isolated"];

    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _agents = [];

    public DemoHyperVCluster(string folder)
    {
        Cluster = new FakeHyperVCluster(DemoCompany.HyperVCluster, folder);
        Nodes = [.. DemoCompany.HyperVNodes.Select(name => new FakeHyperVHost(name, Path.Combine(folder, name.ToLowerInvariant()), Cluster))];
    }

    public FakeHyperVCluster Cluster { get; }

    public IReadOnlyList<FakeHyperVHost> Nodes { get; }

    /// <summary>The cluster's DNS name, which the connection is added with.</summary>
    public static string Fqdn => $"{DemoCompany.HyperVCluster.ToLowerInvariant()}.{DemoCompany.Domain}";

    /// <summary>A clustered VM by name (every node sees the cluster's roles).</summary>
    public FakeVm Vm(string name) => Nodes[0].Vm(name);

    /// <summary>The proxy (host agent) name the server gives a node: its computer name in lower case.</summary>
    public static string AgentName(int node) => DemoCompany.HyperVNodes[node].ToLowerInvariant();

    /// <summary>A node's address on the backup network, where its agent's data goes to the backup server.</summary>
    public static string BackupAddress(int node) => $"198.51.100.{41 + node}";

    /// <summary>
    /// Creates and enrolls a proxy for each node, as the server's agent install would, starts the node's host agent and
    /// waits until the server knows both as Hyper-V hosts.
    /// </summary>
    public async Task StartHostAgentsAsync(DemoInstance demo, HttpClient api, CancellationToken ct)
    {
        var version = typeof(Server.Hosting.ProductInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        var ids = new List<Guid>();
        for (var i = 0; i < Nodes.Count; i++)
        {
            var node = Nodes[i];
            var proxy = await DemoSetup.Read<ProxyInstallDto>(api.PostAsJsonAsync("api/proxies", new CreateProxyDto(AgentName(i)), ct));
            var key = (await DemoSetup.Read<EnrollProxyResponseDto>(api.PostAsJsonAsync("api/agent/proxies/enroll",
                new EnrollProxyRequestDto(proxy.Proxy.Id, proxy.InstallToken, node.ComputerName), ct))).AgentKey;
            var agent = new ProxyAgentClient(
                new ProxyAgentSettings(new Uri(demo.Url + "/"), proxy.Proxy.Id, key),
                new ProxyHostInfo(node.ComputerName, null, null, [$"192.0.2.{201 + i}", BackupAddress(i)], version, null, ProxyPlatforms.Windows, HotAdd: false),
                new FileBlockDevices(), ConnectAsync, _ => { }, hyperV: new DemoHyperVHost(node, this));
            _agents.Add(agent.RunAsync(_stop.Token));
            ids.Add(proxy.Proxy.Id);
        }

        var hosts = demo.Services.GetRequiredService<IHyperVHosts>();
        var until = DateTime.UtcNow.AddSeconds(30);
        while (!ids.All(id => hosts.Hosts().Any(h => h.ProxyId == id)))
        {
            if (DateTime.UtcNow > until)
            {
                throw new InvalidOperationException($"The host agents of {string.Join(", ", DemoCompany.HyperVNodes)} did not connect to {demo.Url} within 30 s.");
            }

            await Task.Delay(200, ct);
        }
    }

    /// <summary>The failover cluster as each node reports it.</summary>
    internal HyperVClusterFacts Facts() => new(
        DemoCompany.HyperVCluster, Fqdn, DemoCompany.HyperVNodes,
        [new HyperVSharedVolume(SharedVolume, SharedVolumePath, 12 * DemoCompany.TiB, 5 * DemoCompany.TiB + 220 * DemoCompany.GiB)]);

    /// <summary>A path of the fakes' folder as the nodes have it: below the cluster shared volume.</summary>
    internal string Windows(string path) =>
        path.StartsWith(Cluster.SharedVolume, StringComparison.Ordinal)
            ? SharedVolumePath + path[Cluster.SharedVolume.Length..].Replace('/', '\\')
            : path;

    private static async Task<WebSocket> ConnectAsync(Uri uri, string bearer, CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + bearer);
        try
        {
            await socket.ConnectAsync(new UriBuilder(uri) { Scheme = uri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws" }.Uri, ct);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try
        {
            await Task.WhenAll(_agents);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
        {
            // Stopped with the demo.
        }

        _stop.Dispose();
    }
}

/// <summary>
/// A node of the demo's cluster as its host agent reports it: the fake host's VMs and operations, with the DNS name,
/// volumes, switches and paths of a Windows host.
/// </summary>
internal sealed class DemoHyperVHost(FakeHyperVHost fake, DemoHyperVCluster cluster) : IHyperVHost
{
    public Task<HyperVHostFacts> FactsAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new HyperVHostFacts(
            fake.ComputerName, $"{fake.ComputerName.ToLowerInvariant()}.{DemoCompany.Domain}", DemoHyperVCluster.OsVersion, cluster.Facts(),
            [new HyperVSharedVolume("C:", @"C:\", 480 * DemoCompany.GiB, 391 * DemoCompany.GiB)], DemoHyperVCluster.Switches));

    public async Task<IReadOnlyList<HyperVVm>> VmsAsync(string? vmId, CancellationToken cancellationToken) =>
        [.. (await fake.VmsAsync(vmId, cancellationToken)).Select(vm => vm with
        {
            ConfigurationPath = cluster.Windows(vm.ConfigurationPath),
            Disks = [.. vm.Disks.Select(d => d with { Path = d.Path is null ? null : cluster.Windows(d.Path) })],
        })];

    public Task<HyperVCheckpoint> CheckpointAsync(string vmId, int consistency, string name, CancellationToken cancellationToken) =>
        fake.CheckpointAsync(vmId, consistency, name, cancellationToken);

    public Task<HyperVChanges> QueryChangesAsync(string path, string rctId, long length, CancellationToken cancellationToken) =>
        fake.QueryChangesAsync(path, rctId, length, cancellationToken);

    public Task<HyperVReferencePoint> ConvertToReferencePointAsync(string snapshotId, CancellationToken cancellationToken) =>
        fake.ConvertToReferencePointAsync(snapshotId, cancellationToken);

    public Task DestroySnapshotAsync(string snapshotId, CancellationToken cancellationToken) => fake.DestroySnapshotAsync(snapshotId, cancellationToken);

    public Task DestroyReferencePointAsync(string referencePointId, CancellationToken cancellationToken) =>
        fake.DestroyReferencePointAsync(referencePointId, cancellationToken);

    public Task<IReadOnlyList<HyperVArtifact>> ArtifactsAsync(CancellationToken cancellationToken) => fake.ArtifactsAsync(cancellationToken);

    public Task<(string Id, IReadOnlyList<string> Warnings)> DefineVmAsync(HyperVVmDefinition definition, CancellationToken cancellationToken) =>
        fake.DefineVmAsync(definition, cancellationToken);

    public Task SetStateAsync(string vmId, string state, CancellationToken cancellationToken) => fake.SetStateAsync(vmId, state, cancellationToken);

    public Task RenameVmAsync(string vmId, string name, CancellationToken cancellationToken) => fake.RenameVmAsync(vmId, name, cancellationToken);

    public Task<HyperVCheckpoint> SafetyCheckpointAsync(string vmId, string name, CancellationToken cancellationToken) =>
        fake.SafetyCheckpointAsync(vmId, name, cancellationToken);

    public Task ApplyCheckpointAsync(string vmId, string snapshotId, CancellationToken cancellationToken) =>
        fake.ApplyCheckpointAsync(vmId, snapshotId, cancellationToken);

    public Task<bool> RemoveCheckpointAsync(string vmId, string snapshotId, CancellationToken cancellationToken) =>
        fake.RemoveCheckpointAsync(vmId, snapshotId, cancellationToken);

    public Task ResetTrackingAsync(string vmId, string path, CancellationToken cancellationToken) => fake.ResetTrackingAsync(vmId, path, cancellationToken);

    public bool AuthorizeInstant(IPEndPoint initiator, string initiatorName, int port) => fake.AuthorizeInstant(initiator, initiatorName, port);

    public Task<IReadOnlyList<int>> AttachInstantAsync(int port, string targetName, IReadOnlyList<string> serials, CancellationToken cancellationToken) =>
        fake.AttachInstantAsync(port, targetName, serials, cancellationToken);

    public Task DetachInstantAsync(int port, string targetName, CancellationToken cancellationToken) => fake.DetachInstantAsync(port, targetName, cancellationToken);

    public Task<IReadOnlyList<string>> SwapToVhdxAsync(
        string vmId, IReadOnlyList<(int DiskNumber, string Path)> disks, bool clustered, string configurationFolder, CancellationToken cancellationToken) =>
        fake.SwapToVhdxAsync(vmId, disks, clustered, configurationFolder, cancellationToken);

    public Task<HyperVGuestState> GuestStateAsync(string snapshotId, CancellationToken cancellationToken) => fake.GuestStateAsync(snapshotId, cancellationToken);

    public Task RestoreGuestStateAsync(string vmId, string stagedFile, bool newKeyProtector, CancellationToken cancellationToken) =>
        fake.RestoreGuestStateAsync(vmId, stagedFile, newKeyProtector, cancellationToken);

    public Task<HyperVImported> ImportVmAsync(string stagedConfiguration, HyperVVmDefinition definition, CancellationToken cancellationToken) =>
        fake.ImportVmAsync(stagedConfiguration, definition, cancellationToken);
}
