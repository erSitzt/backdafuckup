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
