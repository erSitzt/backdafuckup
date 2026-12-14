using Backdafuckup.Core.HyperV;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Proxies;

namespace Backdafuckup.HyperV.Tests;

public sealed class HyperVTopologyTests
{
    private static readonly HyperVClusterFacts Cluster = new("hvc", "hvc.lab.example", ["HV-NODE1", "HV-NODE2"], []);

    [Fact]
    public async Task A_standalone_host_is_found_by_its_computer_name_or_dns_name()
    {
        var hosts = new AgentList(Agent("HV01", null));
        var provider = new HyperVProvider(hosts);
        foreach (var address in new[] { "HV01", "hv01.lab.example", "hv01.lab.example." })
        {
            var result = await provider.TestConnectionAsync(Settings(address), TestContext.Current.CancellationToken);
            Assert.True(result.Success, result.Error);
            Assert.Equal("hyperv-host:hv01.lab.example", result.Platform!.PlatformId);
            Assert.Equal("Hyper-V", result.Platform.ProductName);
        }

        var nobody = await provider.TestConnectionAsync(Settings("hv02.lab.example"), TestContext.Current.CancellationToken);
        Assert.False(nobody.Success);
        Assert.StartsWith("No host agent answers for hv02.lab.example", nobody.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_cluster_needs_an_agent_on_every_node_and_a_node_alone_is_refused()
    {
        var provider = new HyperVProvider(new AgentList(Agent("HV-NODE1", Cluster)));
        var half = await provider.TestConnectionAsync(Settings("hvc"), TestContext.Current.CancellationToken);
        Assert.False(half.Success);
        Assert.Contains("the nodes HV-NODE2 have no host agent connected (connected: HV-NODE1)", half.Error, StringComparison.Ordinal);

        provider = new HyperVProvider(new AgentList(Agent("HV-NODE1", Cluster), Agent("HV-NODE2", Cluster)));
        var whole = await provider.TestConnectionAsync(Settings("hvc.lab.example"), TestContext.Current.CancellationToken);
        Assert.True(whole.Success, whole.Error);
        Assert.Equal(("hyperv-cluster:hvc.lab.example", "hvc", "Hyper-V failover cluster"), (whole.Platform!.PlatformId, whole.Platform.PlatformName, whole.Platform.ProductName));

        var node = await provider.TestConnectionAsync(Settings("hv-node2.lab.example"), TestContext.Current.CancellationToken);
        Assert.False(node.Success);
        Assert.StartsWith("HV-NODE2 (hv-node2.lab.example) is a node of the failover cluster hvc: add the cluster (hvc.lab.example) instead", node.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_instant_recovery_needs_only_the_agent_of_the_host_it_runs_on()
    {
        var provider = new HyperVProvider(new AgentList(Agent("HV-NODE1", Cluster)));
        await using var session = await provider.OpenAsync(Settings("hvc"), TestContext.Current.CancellationToken);
        var instant = (IHyperVInstantPlatform)session;
        var host = instant.Resolve("HV-NODE1", null);
        Assert.Equal(("HV-NODE1", "hvc"), (host.Agent.Host.ComputerName, host.Cluster));

        var away = Assert.Throws<HyperVHostAgentMissingException>(() => instant.Resolve("HV-NODE2", null));
        Assert.Equal("HV-NODE2 is not a host of hvc with a connected host agent (connected: HV-NODE1).", away.Message);

        await using var none = await new HyperVProvider(new AgentList()).OpenAsync(Settings("hvc"), TestContext.Current.CancellationToken);
        Assert.StartsWith("No host agent answers for hvc", Assert.Throws<HyperVHostAgentMissingException>(() => ((IHyperVInstantPlatform)none).Resolve("HV-NODE1", null)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task There_is_no_certificate_to_probe()
    {
        var provider = new HyperVProvider(new AgentList());
        await Assert.ThrowsAsync<NotSupportedException>(() => provider.ProbeCertificateAsync("hv01", 443, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void A_change_token_holds_the_rct_id_and_the_disk_size_and_its_epoch_is_the_rct_file()
    {
        const string rct = "rctX:4abf2d0e:7f44:4d2b:9d3a:0a1b2c3d4e5f:00000007";
        var value = HyperVTokens.Format(rct, 64L << 30);
        Assert.Equal($"{rct}|{64L << 30}", value);
        Assert.Equal(new HyperVTokens.ChangeTokenValue(rct, 64L << 30), HyperVTokens.Parse(value));
        Assert.Equal("rctX:4abf2d0e:7f44:4d2b:9d3a:0a1b2c3d4e5f", HyperVTokens.Epoch(rct));
        Assert.NotEqual(HyperVTokens.Epoch(rct), HyperVTokens.Epoch("rctX:5bbf2d0e:7f44:4d2b:9d3a:0a1b2c3d4e5f:00000008"));
        Assert.Null(HyperVTokens.Parse("cbt-42"));
        Assert.Null(HyperVTokens.Parse($"{rct}|big"));
        Assert.Null(HyperVTokens.Parse("snapshot|12"));
    }

    [Fact]
    public void A_change_token_names_the_reference_point_its_checkpoint_became_and_tokens_without_it_still_parse()
    {
        const string rct = "rctX:4abf2d0e:7f44:4d2b:9d3a:0a1b2c3d4e5f:00000000";
        const string reference = "Microsoft:6C1E8A2B-2D4F-4E3A-9C1B-7A0D5E4F3B21";
        var value = HyperVTokens.Format(rct, 64L << 30, reference);
        Assert.Equal($"{rct}|{64L << 30}|{reference}", value);
        Assert.Equal(new HyperVTokens.ChangeTokenValue(rct, 64L << 30, reference), HyperVTokens.Parse(value));

        // Two backups of a disk nobody wrote to: the same RCT id, but tokens that tell their reference points apart.
        Assert.NotEqual(value, HyperVTokens.Format(rct, 64L << 30, "Microsoft:0D9B3C4E-5F6A-4B7C-8D9E-0F1A2B3C4D5E"));

        // As older versions wrote them (and before the conversion): no reference point.
        Assert.Equal($"{rct}|{64L << 30}", HyperVTokens.Format(rct, 64L << 30, null));
        Assert.Equal(new HyperVTokens.ChangeTokenValue(rct, 64L << 30, null), HyperVTokens.Parse($"{rct}|{64L << 30}"));
        Assert.Null(HyperVTokens.Parse($"{rct}|{64L << 30}|"));
        Assert.Null(HyperVTokens.Parse($"{rct}|-1|{reference}"));
    }

    private static ConnectionSettings Settings(string address) =>
        new(Guid.NewGuid(), HypervisorKind.HyperV, address, 0, new System.Net.NetworkCredential("LAB\\backup", "x"), default, [], new Dictionary<string, string>());

    private static HyperVHostAgent Agent(string name, HyperVClusterFacts? cluster) =>
        new(Guid.NewGuid(), name.ToLowerInvariant(), new HyperVHostFacts(name, $"{name.ToLowerInvariant()}.lab.example", "10.0.26100", cluster));

    private sealed class AgentList(params HyperVHostAgent[] agents) : IHyperVHosts
    {
        public IReadOnlyList<HyperVHostAgent> Hosts() => agents;

        public Task<HyperVResult> RunAsync(Guid proxyId, HyperVCommand command, TimeSpan timeout, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IProxyDisk> OpenFileAsync(Guid proxyId, string path, VhdxCreateRequest? create, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IProxyDisk> UpdateFileAsync(Guid proxyId, string path, CancellationToken cancellationToken) => throw new NotSupportedException();

        public HyperVTunnel ExpectTunnel(Guid proxyId) => throw new NotSupportedException();
    }
}
