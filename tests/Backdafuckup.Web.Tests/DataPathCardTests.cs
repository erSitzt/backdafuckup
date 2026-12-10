using Backdafuckup.Contracts;
using Backdafuckup.Web.Components;
using Backdafuckup.Web.Services;
using Bunit;
using MudBlazor;
using MudBlazor.Services;

namespace Backdafuckup.Web.Tests;

/// <summary>
/// A session's data path in the console (spec 2026-11-27-1346): collapsed, a chain per route with Ø, transport and the
/// bottleneck; expanded into the stages (a diagram and a row per hop) and the networks (a band per subnet); recorded
/// without numbers, it says so.
/// </summary>
public sealed class DataPathCardTests : BunitContext
{
    public DataPathCardTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
    }

    private static DataPathDto Path(bool recording = true) => new()
    {
        Recording = recording,
        StartedUtc = DateTimeOffset.UtcNow.AddHours(-2),
        UpdatedUtc = DateTimeOffset.UtcNow,
        Nodes =
        [
            new("source:pool/ds1", DataPathNodeKinds.Source, "DS-SAN-01", "Lab vCenter") { Busy = 0.31, Roles = ["source"] },
            new("proxy:a", DataPathNodeKinds.Proxy, "proxy-a") { Busy = 0.41, Roles = ["read"] },
            new("repository:r", DataPathNodeKinds.Repository, "lab1", "on proxy-b") { Roles = ["store"] },
            new("server", DataPathNodeKinds.Server, "Backup server") { Roles = ["metadata"] },
        ],
        Edges =
        [
            new("e1", "source:pool/ds1", "proxy:a", DataPathEdgeKinds.Data, "hotadd")
            {
                Bytes = 18_200_000_000, ActiveSeconds = 46_500, AverageBytesPerSecond = recording ? 391_000_000 : 0, RecentBytesPerSecond = recording ? 402_000_000 : null,
                Active = true, Busy = 0.31,
            },
            new("e2", "proxy:a", "repository:r", DataPathEdgeKinds.Data, "data port")
            {
                Bytes = 4_300_000_000, ActiveSeconds = 45_700, AverageBytesPerSecond = recording ? 94_000_000 : 0, RecentBytesPerSecond = recording ? 96_000_000 : null,
                Active = true, Busy = 0.92, LinkUse = 0.75,
                FromInterface = new("ens192", "10.0.1.21", "10.0.1.0/24", 1_000_000_000), ToInterface = new("ens160", "10.0.1.22", "10.0.1.0/24", 1_000_000_000),
            },
            new("m1", "proxy:a", "server", DataPathEdgeKinds.Metadata, "metadata"),
        ],
        Bottleneck = recording ? "e2" : null,
        BottleneckReason = recording ? "proxy-a → lab1, 92 % busy" : null,
    };

    [Fact]
    public void Collapsed_it_shows_the_route_with_its_averages_and_the_bottleneck_and_expands_into_stages_and_networks()
    {
        Render<MudPopoverProvider>();
        var cut = Render<DataPathCard>(p => p
            .Add(c => c.Path, Path())
            .Add(c => c.Summary, new DataPathSummaryDto("DS-SAN-01 › proxy-a › lab1", 94_000_000, "proxy-a → lab1, 92 % busy"))
            .Add(c => c.Running, true));

        // Collapsed: the chain, Ø per hop with its transport and link speed, the bottleneck in orange, moving dashes.
        var strip = cut.Find(".dp-strip");
        Assert.Equal(["DS-SAN-01", "proxy-a", "lab1", "Backup server"], strip.QuerySelectorAll(".dp-node-name").Select(e => e.TextContent));
        Assert.Equal($"Ø {Fmt.Rate(94_000_000)}", strip.QuerySelector(".dp-edge.dp-hot .dp-rate")!.TextContent);
        Assert.Equal("data port · 1 GbE", strip.QuerySelector(".dp-edge.dp-hot .dp-transport")!.TextContent);
        Assert.Equal(2, strip.QuerySelectorAll(".dp-line.dp-flow").Length);
        Assert.Contains("Bottleneck: proxy-a → lab1, 92 % busy", cut.Markup, StringComparison.Ordinal);
        var hop = strip.QuerySelector(".dp-edge.dp-hot")!.GetAttribute("aria-label")!;
        Assert.Contains("proxy-a to lab1", hop, StringComparison.Ordinal);
        Assert.Contains("On proxy-a ens192 · 10.0.1.21 · 1 GbE", hop, StringComparison.Ordinal);
        Assert.Contains("Link use 75", hop, StringComparison.Ordinal);

        // Stages: a box per machine, the hops in a table, the bottleneck's row marked.
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Stages").Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".dp-diagram svg")));
        Assert.Equal(["DS-SAN-01", "proxy-a", "lab1", "Backup server"], cut.FindAll(".dp-svg-name").Select(e => e.TextContent).OrderBy(n => n == "Backup server").ToList());
        Assert.Single(cut.FindAll(".dp-svg-edge.dp-meta"));
        Assert.Contains("proxy-a → lab1", cut.Find(".dp-row-hot").TextContent, StringComparison.Ordinal);

        // Networks: a band for the subnet with its interfaces and speed, one for what has no network.
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Networks").Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".dp-band-label")));
        var bands = cut.FindAll(".dp-band-label").Select(e => e.TextContent).ToList();
        Assert.Equal("10.0.1.0/24 · ens192, ens160 · 1 GbE", bands[0]);
        Assert.Contains("On one machine, or not resolved", bands);
        Assert.Contains("ens192 (10.0.1.21) → ens160 (10.0.1.22)", cut.Find(".dp-row-hot").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public void In_the_networks_view_the_array_the_lun_and_the_server_sit_in_their_subnets()
    {
        var path = new DataPathDto
        {
            Recording = true,
            StartedUtc = DateTimeOffset.UtcNow.AddMinutes(-5),
            UpdatedUtc = DateTimeOffset.UtcNow,
            Nodes =
            [
                new("source:pool/sr1/array", DataPathNodeKinds.Source, "sr1", "snapshot on array-1") { Roles = ["source"] },
                new("proxy:p", DataPathNodeKinds.Proxy, "san-proxy") { Roles = ["read"] },
                new("repository:r", DataPathNodeKinds.Repository, "nas1", "on proxy-b") { Roles = ["store"] },
                new("lun:b/disk1", DataPathNodeKinds.Lun, "nas-1", "iSCSI LUN of repository disk disk1") { Roles = ["write"] },
                new("server", DataPathNodeKinds.Server, "Backup server") { Roles = ["metadata"] },
            ],
            Edges =
            [
                new("e1", "source:pool/sr1/array", "proxy:p", DataPathEdgeKinds.Data, "array-lvhd")
                {
                    Bytes = 9_700_000_000, ActiveSeconds = 17, AverageBytesPerSecond = 579_000_000,
                    FromInterface = new(string.Empty, "10.40.1.25", "10.40.1.0/24", null), ToInterface = new("Storage A", "10.40.1.111", "10.40.1.0/24", 10_000_000_000),
                },
                new("e2", "proxy:p", "repository:r", DataPathEdgeKinds.Data, "data port")
                {
                    Bytes = 7_000_000, ActiveSeconds = 17, AverageBytesPerSecond = 400_000,
                    FromInterface = new("Frontend", "10.0.1.111", "10.0.1.0/24", 20_000_000_000), ToInterface = new("ens224", "10.0.2.73", "10.0.2.0/24", 10_000_000_000),
                },
                new("e3", "repository:r", "lun:b/disk1", DataPathEdgeKinds.Data, "iscsi")
                {
                    Bytes = 7_000_000, ActiveSeconds = 17, AverageBytesPerSecond = 400_000,
                    FromInterface = new("ens224", "10.0.2.73", "10.0.2.0/24", 10_000_000_000), ToInterface = new(string.Empty, "10.0.1.8", "10.0.1.0/24", null),
                },
                new("m1", "proxy:p", "server", DataPathEdgeKinds.Metadata, "metadata")
                {
                    FromInterface = new("Frontend", "10.0.1.111", "10.0.1.0/24", 20_000_000_000), ToInterface = new("Ethernet0", "10.0.1.5", "10.0.1.0/24", 10_000_000_000),
                },
            ],
        };
        Render<MudPopoverProvider>();
        var cut = Render<DataPathCard>(p => p.Add(c => c.Path, path));
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Networks").Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".dp-band-label")));

        // A band per subnet; the array's portal and the NAS only by address; the server where the proxy reaches it.
        Assert.Equal(
            ["10.40.1.0/24 · Storage A · 10 GbE", "10.0.1.0/24 · Frontend, Ethernet0 · 20 GbE", "10.0.2.0/24 · ens224 · 10 GbE"],
            cut.FindAll(".dp-band-label").Select(e => e.TextContent).ToList());
        Assert.Contains("Backup server", cut.FindAll(".dp-svg-name").Select(e => e.TextContent));
        Assert.Contains("10.40.1.25 → Storage A (10.40.1.111)", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("ens224 (10.0.2.73) → 10.0.1.8", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void A_subnet_inside_a_wider_one_of_the_path_is_one_network_and_a_computer_sits_in_its_own()
    {
        // The server's card says 198.18.0.0/15, the proxy's 198.18.1.0/24 inside it: one LAN. The computer sends to the proxy's card in its own subnet.
        var path = new DataPathDto
        {
            Recording = true,
            StartedUtc = DateTimeOffset.UtcNow.AddMinutes(-5),
            UpdatedUtc = DateTimeOffset.UtcNow,
            Nodes =
            [
                new("source:pc", DataPathNodeKinds.Source, "PC-07", "agent") { Roles = ["source"] },
                new("proxy:p", DataPathNodeKinds.Proxy, "proxy01", "192.0.2.125:9556") { Roles = ["store"] },
                new("repository:r", DataPathNodeKinds.Repository, "nas1", "on proxy01") { Roles = ["store"] },
                new("lun:p/disk1", DataPathNodeKinds.Lun, "nas-1", "iSCSI LUN of repository disk disk1") { Roles = ["write"] },
                new("server", DataPathNodeKinds.Server, "Backup server") { Roles = ["metadata"] },
            ],
            Edges =
            [
                new("e1", "source:pc", "proxy:p", DataPathEdgeKinds.Data, "data port")
                {
                    Bytes = 9_700_000_000, ActiveSeconds = 17, AverageBytesPerSecond = 579_000_000,
                    FromInterface = new("Ethernet", "192.0.2.194", "192.0.2.0/24", 1_000_000_000), ToInterface = new("ens256", "192.0.2.125", "192.0.2.0/24", 10_000_000_000),
                },
                new("e2", "proxy:p", "repository:r", DataPathEdgeKinds.Data, "local") { Bytes = 7_000_000, ActiveSeconds = 17, AverageBytesPerSecond = 400_000 },
                new("e3", "repository:r", "lun:p/disk1", DataPathEdgeKinds.Data, "iscsi")
                {
                    Bytes = 7_000_000, ActiveSeconds = 17, AverageBytesPerSecond = 400_000,
                    FromInterface = new("ens161", "198.18.1.204", "198.18.1.0/24", 10_000_000_000), ToInterface = new(string.Empty, "198.18.1.8", "198.18.1.0/24", null),
                },
                new("m1", "proxy:p", "server", DataPathEdgeKinds.Metadata, "metadata")
                {
                    FromInterface = new("ens161", "198.18.1.204", "198.18.1.0/24", 10_000_000_000), ToInterface = new("Ethernet0", "198.18.1.201", "198.18.0.0/15", 10_000_000_000),
                },
            ],
        };
        Render<MudPopoverProvider>();
        var cut = Render<DataPathCard>(p => p.Add(c => c.Path, path));
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Networks").Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".dp-band-label")));
        Assert.Equal(
            ["192.0.2.0/24 · Ethernet, ens256 · 10 GbE", "198.18.0.0/15 · ens161, Ethernet0 · 10 GbE"],
            cut.FindAll(".dp-band-label").Select(e => e.TextContent).ToList());
        Assert.Contains("Ethernet (192.0.2.194) → ens256 (192.0.2.125)", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void A_repository_on_the_san_proxys_own_disk_sits_beside_it_in_its_network()
    {
        // The SAN proxy reads the array snapshot over iSCSI and writes into the repository on its own disk (a hop on one machine).
        var path = new DataPathDto
        {
            Recording = true,
            StartedUtc = DateTimeOffset.UtcNow.AddMinutes(-5),
            UpdatedUtc = DateTimeOffset.UtcNow,
            Nodes =
            [
                new("source:pool/sr1/array", DataPathNodeKinds.Source, "array-2", "snapshot on 10.40.4.25") { Roles = ["source"] },
                new("proxy:p", DataPathNodeKinds.Proxy, "san-proxy") { Roles = ["read"] },
                new("repository:r", DataPathNodeKinds.Repository, "extent-2", "on san-proxy") { Roles = ["store"] },
                new("server", DataPathNodeKinds.Server, "Backup server") { Roles = ["metadata"] },
            ],
            Edges =
            [
                new("e1", "source:pool/sr1/array", "proxy:p", DataPathEdgeKinds.Data, "array-lvhd-direct")
                {
                    Bytes = 12_100_000_000, ActiveSeconds = 27, AverageBytesPerSecond = 451_000_000,
                    FromInterface = new(string.Empty, "10.40.1.25", "10.40.1.0/24", null), ToInterface = new("iSCSI_1", "10.40.1.111", "10.40.1.0/24", 25_000_000_000),
                },
                new("e2", "proxy:p", "repository:r", DataPathEdgeKinds.Data, "local") { Bytes = 2_500_000_000, ActiveSeconds = 27, AverageBytesPerSecond = 93_800_000 },
                new("m1", "proxy:p", "server", DataPathEdgeKinds.Metadata, "metadata")
                {
                    FromInterface = new("Frontend", "10.0.1.111", "10.0.1.0/24", 20_000_000_000), ToInterface = new("Ethernet0", "10.0.1.5", "10.0.1.0/24", 10_000_000_000),
                },
            ],
        };
        Render<MudPopoverProvider>();
        var cut = Render<DataPathCard>(p => p.Add(c => c.Path, path));
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Networks").Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".dp-band-label")));

        // No band for "one machine": the repository stands in the proxy's band, the server in the one the proxy reaches it by.
        Assert.Equal(
            ["10.40.1.0/24 · iSCSI_1 · 25 GbE", "10.0.1.0/24 · Frontend, Ethernet0 · 20 GbE"],
            cut.FindAll(".dp-band-label").Select(e => e.TextContent).ToList());
        var layout = new DataPathLayout(path);
        Assert.Equal(layout.Band("proxy:p"), layout.Band("repository:r"));
        Assert.Equal("10.0.1.0/24", layout.Band("server"));
    }

    [Fact]
    public void Recorded_without_numbers_it_shows_the_path_and_says_so()
    {
        Render<MudPopoverProvider>();
        var cut = Render<DataPathCard>(p => p.Add(c => c.Path, Path(recording: false)));
        Assert.Contains("was off for this session", cut.Markup, StringComparison.Ordinal);
        Assert.All(cut.FindAll(".dp-rate"), e => Assert.Equal("–", e.TextContent));
        Assert.Empty(cut.FindAll(".dp-busy"));
        Assert.Empty(cut.FindAll(".dp-line.dp-flow"));
    }
}
