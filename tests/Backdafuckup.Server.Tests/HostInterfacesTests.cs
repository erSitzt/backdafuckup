using System.Net;
using Backdafuckup.Contracts;
using Backdafuckup.Core.Proxies;
using Backdafuckup.Server.Engine;
using Microsoft.Extensions.Time.Testing;

namespace Backdafuckup.Server.Tests;

/// <summary>
/// Which interface carries a machine's traffic to an address (spec 2026-11-27-1346, P2): the one whose subnet holds it (the
/// longest prefix), else the one with the default route; and a hop's link use and bottleneck from the interfaces' speed.
/// </summary>
[Trait("Category", "Unit")]
public sealed class HostInterfacesTests
{
    private static readonly IReadOnlyList<HostInterface> Proxy =
    [
        new("ens192", ["10.0.1.21/24", "fe80::1/64"], 1_000_000_000, DefaultRoute: true),
        new("ens224", ["10.20.1.21/24"], 10_000_000_000, DefaultRoute: false),
        new("ens256", ["10.20.0.21/16"], 10_000_000_000, DefaultRoute: false),
    ];

    [Fact]
    public void The_subnet_that_holds_the_peer_wins_the_longest_prefix_first_else_the_default_route()
    {
        Assert.Equal(("ens224", "10.20.1.21", "10.20.1.0/24"), Pick(IPAddress.Parse("10.20.1.8")));
        Assert.Equal(("ens256", "10.20.0.21", "10.20.0.0/16"), Pick(IPAddress.Parse("10.20.9.8")));
        Assert.Equal(("ens192", "10.0.1.21", "10.0.1.0/24"), Pick(IPAddress.Parse("10.0.1.200")));
        Assert.Equal(("ens192", "10.0.1.21", "10.0.1.0/24"), Pick(IPAddress.Parse("203.0.113.9")));
        Assert.Null(HostInterfaces.For([new HostInterface("lan", ["10.0.1.21/24"], null, false)], IPAddress.Parse("203.0.113.9")));
        Assert.Null(HostInterfaces.For(null, IPAddress.Parse("10.0.1.1")));
    }

    [Fact]
    public void The_nearest_address_of_a_peer_shares_a_subnet_with_us_else_it_is_its_first()
    {
        Assert.Equal(IPAddress.Parse("10.20.1.30"), HostInterfaces.Nearest(["192.168.5.30/24", "10.20.1.30/24"], Proxy));
        Assert.Equal(IPAddress.Parse("192.168.5.30"), HostInterfaces.Nearest(["192.168.5.30", "192.168.6.30"], Proxy));
        Assert.Null(HostInterfaces.Nearest([], Proxy));
    }

    [Fact]
    public void A_link_near_its_speed_is_the_bottleneck_before_any_stage()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 27, 22, 0, 0, TimeSpan.Zero));
        var recorder = new DataPathRecorder(Guid.NewGuid(), recording: true, clock);
        var source = DataPathNode.Source("pool/ds1", "ds1");
        var proxy = DataPathNode.Proxy(Guid.NewGuid(), "proxy-dmz");
        var bucket = DataPathNode.Bucket(Guid.NewGuid(), "offsite/site1", "s3.provider.example");
        var flow = recorder.Begin(new DataPathRoute().Data(source, proxy, "nbd", DataPathMeasure.Read).Data(proxy, bucket, "s3", DataPathMeasure.Stored));
        var upload = recorder.Unresolved().Single(l => l.Transport == "s3");
        recorder.SetInterfaces(upload.Id, new DataPathInterfaceDto("ens160", "192.0.2.10", "192.0.2.0/24", 500_000_000), null);
        foreach (var leg in recorder.Unresolved())
        {
            recorder.SetInterfaces(leg.Id, null, null);
        }

        Assert.Empty(recorder.Unresolved());

        // 10 minutes at 57 MB/s up a 500 Mbit/s link: 91 % used; the stages say the source was busier.
        clock.Advance(TimeSpan.FromMinutes(10));
        flow.Report(600 * 60_000_000L, 600 * 57_000_000L);
        flow.ReportLoads(source: 0.95, processing: 0.2, target: 0.3);
        var (path, _) = recorder.Tick(clock.GetUtcNow());

        var edge = path.Edges.Single(e => e.Transport == "s3");
        Assert.Equal(0.912, edge.LinkUse);
        Assert.Equal(edge.Id, path.Bottleneck);
        Assert.Equal("proxy-dmz → offsite/site1, link 91 % used", path.BottleneckReason);
        Assert.Null(path.Edges.Single(e => e.Transport == "nbd").LinkUse);
    }

    [Fact]
    public async Task A_hop_gets_the_interfaces_of_both_ends_by_route_lookup_and_by_subnet()
    {
        var proxyId = Guid.NewGuid();
        var pool = new Proxies([new ProxyInfo(proxyId, "proxy-a", null, null, null, [], Interfaces: Proxy, Addresses: ["10.0.1.21", "10.20.1.21"], RemoteAddress: "10.0.1.21",
            ServerAddress: "10.0.1.5")]);
        var interfaces = new DataPathInterfaces(pool, new FakeTimeProvider())
        {
            OwnInterfaces = () => [new HostInterface("Ethernet0", ["10.0.1.5/24"], 10_000_000_000, true), new HostInterface("Ethernet1", ["10.30.3.146/24"], 10_000_000_000, false)],
            RouteLookup = peer => peer.ToString().StartsWith("10.30.3.", StringComparison.Ordinal) ? IPAddress.Parse("10.30.3.146") : IPAddress.Parse("10.0.1.5"),
        };
        var proxy = DataPathNode.Proxy(proxyId, "proxy-a");

        // The server reads an NBD export of a host on the NBD network: its interface there; of the host only its address, in that subnet.
        var nbd = new DataPathLeg(DataPathNode.Source("pool/sr1", "sr1") with { Machine = "10.30.3.132" }, DataPathNode.Server, "nbd", DataPathMeasure.Read);
        Assert.Equal(
            (new DataPathInterfaceDto(string.Empty, "10.30.3.132", "10.30.3.0/24", null), new DataPathInterfaceDto("Ethernet1", "10.30.3.146", "10.30.3.0/24", 10_000_000_000)),
            await interfaces.ForAsync(nbd, CancellationToken.None));

        // A proxy reads one of the offered endpoints: the one in its storage subnet.
        var offered = new DataPathLeg(DataPathNode.Source("pool/sr1", "sr1") with { Machine = "192.168.9.9,10.20.1.40" }, proxy, "nbd-direct", DataPathMeasure.Read);
        Assert.Equal(
            (new DataPathInterfaceDto(string.Empty, "10.20.1.40", "10.20.1.0/24", null), new DataPathInterfaceDto("ens224", "10.20.1.21", "10.20.1.0/24", 10_000_000_000)),
            await interfaces.ForAsync(offered, CancellationToken.None));

        // A host in no subnet we know (routed): its side stays unknown.
        var routed = new DataPathLeg(DataPathNode.Source("pool/sr1", "sr1") with { Machine = "192.168.9.9" }, proxy, "nbd-direct", DataPathMeasure.Read);
        Assert.Null((await interfaces.ForAsync(routed, CancellationToken.None)).From);

        // The metadata a proxy exchanges with the server: over its control connection.
        var metadata = new DataPathLeg(proxy, DataPathNode.Server, "metadata", DataPathMeasure.None, DataPathEdgeKinds.Metadata);
        Assert.Equal(
            (new DataPathInterfaceDto("ens192", "10.0.1.21", "10.0.1.0/24", 1_000_000_000), new DataPathInterfaceDto("Ethernet0", "10.0.1.5", "10.0.1.0/24", 10_000_000_000)),
            await interfaces.ForAsync(metadata, CancellationToken.None));

        // Proxy and server: each as the control connection shows the other.
        var lane = new DataPathLeg(proxy, DataPathNode.Server, "repository lane", DataPathMeasure.Read);
        Assert.Equal(
            (new DataPathInterfaceDto("ens192", "10.0.1.21", "10.0.1.0/24", 1_000_000_000), new DataPathInterfaceDto("Ethernet0", "10.0.1.5", "10.0.1.0/24", 10_000_000_000)),
            await interfaces.ForAsync(lane, CancellationToken.None));

        // Within one machine: none.
        Assert.Equal((null, null), await interfaces.ForAsync(new DataPathLeg(proxy, DataPathNode.Repository(Guid.NewGuid(), "r", proxyId, "proxy-a"), "local", DataPathMeasure.Stored), CancellationToken.None));
    }

    [Fact]
    public async Task A_computers_hops_get_the_cards_its_agent_reported_once_its_backup_said_them()
    {
        var proxyId = Guid.NewGuid();
        var pool = new Proxies([new ProxyInfo(proxyId, "proxy-a", null, null, null, [], Interfaces: Proxy, Addresses: ["10.0.1.21", "10.20.1.21"], RemoteAddress: "10.0.1.21",
            ServerAddress: "10.0.1.5")]);
        var interfaces = new DataPathInterfaces(pool, new FakeTimeProvider())
        {
            OwnInterfaces = () => [new HostInterface("Ethernet0", ["10.0.1.5/24"], 10_000_000_000, true), new HostInterface("Ethernet1", ["10.30.3.146/24"], 10_000_000_000, false)],
            RouteLookup = _ => IPAddress.Parse("10.30.3.146"),
        };
        var computer = DataPathNode.Source("computer-1", "PC-07", "agent", "computer:computer-1");
        var direct = new DataPathLeg(computer, DataPathNode.Proxy(proxyId, "proxy-a"), "data port", DataPathMeasure.Read);
        Assert.Equal((null, null), await interfaces.ForAsync(direct, CancellationToken.None));

        // Its cards: the one in the proxy's subnet carries the data port hop; the one with the default route the hop to the
        // server, which it reaches at the address its requests came in on (not where the route back would go).
        interfaces.Remember("computer:computer-1", new DataPathHost(
            [new HostInterface("Ethernet", ["10.20.1.77/24"], 1_000_000_000, DefaultRoute: true), new HostInterface("vEthernet (WSL)", ["192.168.80.1/20"], null, DefaultRoute: false)],
            "10.20.1.77",
            "10.0.1.5"));
        Assert.Equal(
            (new DataPathInterfaceDto("Ethernet", "10.20.1.77", "10.20.1.0/24", 1_000_000_000), new DataPathInterfaceDto("ens224", "10.20.1.21", "10.20.1.0/24", 10_000_000_000)),
            await interfaces.ForAsync(direct, CancellationToken.None));
        Assert.Equal(
            (new DataPathInterfaceDto("Ethernet", "10.20.1.77", "10.20.1.0/24", 1_000_000_000), new DataPathInterfaceDto("Ethernet0", "10.0.1.5", "10.0.1.0/24", 10_000_000_000)),
            await interfaces.ForAsync(new DataPathLeg(computer, DataPathNode.Server, "agent-vss", DataPathMeasure.Read), CancellationToken.None));
    }

    [Fact]
    public async Task An_array_snapshot_is_read_over_the_storage_network_from_the_portal_in_the_proxys_subnet()
    {
        var proxyId = Guid.NewGuid();
        IReadOnlyList<HostInterface> san =
        [
            new("Frontend", ["10.0.1.111/24"], 20_000_000_000, DefaultRoute: true),
            new("Storage A", ["10.40.1.111/24"], 10_000_000_000, DefaultRoute: false),
            new("Storage B", ["10.40.2.111/24"], 10_000_000_000, DefaultRoute: false),
        ];
        var pool = new Proxies([new ProxyInfo(proxyId, "san-proxy", null, null, null, [], Interfaces: san, RemoteAddress: "10.0.1.111", ServerAddress: "10.0.1.5")]);
        var interfaces = new DataPathInterfaces(pool, new FakeTimeProvider()) { OwnInterfaces = () => [new HostInterface("Ethernet0", ["10.0.1.5/24"], 10_000_000_000, true)] };

        // The array's portals as the reading proxy reaches them: the one in a subnet of the proxy, the proxy's card there.
        var array = DataPathNode.Source("pool/sr1/array", "sr1", "snapshot on array-1") with { Machine = "10.40.1.25,10.40.2.25" };
        var read = new DataPathLeg(array, DataPathNode.Proxy(proxyId, "san-proxy"), "array-lvhd", DataPathMeasure.Read);
        Assert.Equal(
            (new DataPathInterfaceDto(string.Empty, "10.40.1.25", "10.40.1.0/24", null), new DataPathInterfaceDto("Storage A", "10.40.1.111", "10.40.1.0/24", 10_000_000_000)),
            await interfaces.ForAsync(read, CancellationToken.None));

        // Hot-added by an ESXi host, or Fibre Channel (no portal): not resolved.
        Assert.Equal((null, null), await interfaces.ForAsync(read with { Transport = "array-esxi-hotadd" }, CancellationToken.None));
        Assert.Equal((null, null), await interfaces.ForAsync(read with { From = array with { Machine = null } }, CancellationToken.None));
    }

    [Fact]
    public async Task A_repository_disk_on_an_iscsi_target_is_a_hop_of_its_own_unless_the_target_is_on_the_proxy()
    {
        var proxyId = Guid.NewGuid();
        var repositoryId = Guid.NewGuid();
        var pool = new Proxies(
            [new ProxyInfo(proxyId, "proxy-a", null, null, null, [], Interfaces: Proxy, RemoteAddress: "10.0.1.21", ServerAddress: "10.0.1.5")],
            (id, path) => id == proxyId && path.StartsWith("/srv/disk1/", StringComparison.Ordinal)
                ? new ProxyRepositoryLun("disk1", "iqn.2000-01.com.example:nas-1.default-target.1a2b", ["10.0.1.8:3260"])
                : id == proxyId && path.StartsWith("/srv/disk2/", StringComparison.Ordinal)
                    ? new ProxyRepositoryLun("disk2", "iqn.1991-05.com.example:proxy-a-t1", ["10.20.1.21"])
                    : null);
        var interfaces = new DataPathInterfaces(pool, new FakeTimeProvider()) { OwnInterfaces = () => [new HostInterface("Ethernet0", ["10.0.1.5/24"], 10_000_000_000, true)] };
        var repository = DataPathNode.Repository(repositoryId, "repo", proxyId, "proxy-a") with { Path = "/srv/disk1/repo" };

        var (lun, transport) = interfaces.BackingOf(repository)!.Value;
        Assert.Equal(("iscsi", DataPathNodeKinds.Lun, "nas-1", "10.0.1.8"), (transport, lun.Kind, lun.Name, lun.Machine));
        Assert.Equal(
            (new DataPathInterfaceDto("ens192", "10.0.1.21", "10.0.1.0/24", 1_000_000_000), new DataPathInterfaceDto(string.Empty, "10.0.1.8", "10.0.1.0/24", null)),
            await interfaces.ForAsync(new DataPathLeg(repository, lun, transport, DataPathMeasure.Stored), CancellationToken.None));

        // A target served by the proxy itself: within one machine.
        var (own, loopback) = interfaces.BackingOf(repository with { Path = "/srv/disk2/repo" })!.Value;
        Assert.Equal(DataPathInterfaces.IscsiLoopback, loopback);
        Assert.Equal((null, null), await interfaces.ForAsync(new DataPathLeg(repository, own, loopback, DataPathMeasure.Stored), CancellationToken.None));

        // Elsewhere, on the server, or not a repository: nothing.
        Assert.Null(interfaces.BackingOf(repository with { Path = "/srv/other/repo" }));
        Assert.Null(interfaces.BackingOf(DataPathNode.Repository(repositoryId, "repo", null, null) with { Path = "/srv/disk1/repo" }));
        Assert.Null(interfaces.BackingOf(DataPathNode.Proxy(proxyId, "proxy-a")));
    }

    [Theory]
    [InlineData("10.0.1.8:3260", "10.0.1.8")]
    [InlineData("10.0.1.8", "10.0.1.8")]
    [InlineData("[fd00::8]:3260", "fd00::8")]
    [InlineData("fd00::8", "fd00::8")]
    [InlineData("nas-1.example:3260", "nas-1.example")]
    public void The_address_of_an_endpoint_drops_its_port(string endpoint, string address) => Assert.Equal(address, HostInterfaces.HostOf(endpoint));

    [Theory]
    [InlineData("iqn.2000-01.com.example:nas-1.default-target.1a2b", "nas-1")]
    [InlineData("iqn.1991-05.com.example:proxy-a-t1-target", "proxy-a-t1-target")]
    [InlineData("eui.02004567A425678D", "eui.02004567A425678D")]
    public void A_target_is_named_after_its_iqn(string iqn, string name) => Assert.Equal(name, DataPathNode.TargetName(iqn));

    private sealed class Proxies(IReadOnlyList<ProxyInfo> connected, Func<Guid, string, ProxyRepositoryLun?>? luns = null) : IProxyPool
    {
        public IReadOnlyList<ProxyInfo> Connected() => connected;

        public ProxyRepositoryLun? RepositoryLunOf(Guid proxyId, string path) => luns?.Invoke(proxyId, path);

        public Task<IProxyDisk> AttachAsync(Guid proxyId, string serial, long sizeBytes, bool writable, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static (string, string, string)? Pick(IPAddress peer) =>
        HostInterfaces.For(Proxy, peer) is { } match ? (match.Interface.Name, match.Address, match.Subnet) : null;
}
