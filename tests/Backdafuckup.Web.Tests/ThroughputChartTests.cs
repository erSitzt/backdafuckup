using System.Globalization;
using Backdafuckup.Contracts;
using Backdafuckup.Web.Components;
using Bunit;
using MudBlazor.Services;

namespace Backdafuckup.Web.Tests;

/// <summary>The throughput chart on the session page: both rates on one axis, the hover readout, the table, and SVG numbers in any culture.</summary>
public sealed class ThroughputChartTests : BunitContext
{
    private const double Mb = 1 << 20;
    private static readonly DateTimeOffset Start = new(2026, 11, 22, 21, 0, 0, TimeSpan.Zero);

    public ThroughputChartTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
    }

    private static SessionThroughputDto Data { get; } = new(Start, 60, 10,
    [
        new(10, 300 * Mb, 150 * Mb, 60 * Mb),
        new(20, 400 * Mb, 180 * Mb, 70 * Mb),
        new(30, 0, 0, 0),
        new(60, 200 * Mb, 90 * Mb, 30 * Mb),
    ]);

    [Fact]
    public void A_finished_session_shows_read_and_transferred_with_average_peak_readout_and_table()
    {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            var cut = Render<ThroughputChart>(p => p.Add(c => c.Data, Data));

            // The axis tops out at 200 MB/s (the highest rate, 180 MB/s, rounded up); SVG coordinates use dots in a German console too.
            Assert.Equal(["200,0 MB/s", "100,0 MB/s"], cut.FindAll(".tp-ticks span").Select(s => s.TextContent));
            var read = cut.Find("path.tp-line.tp-first").GetAttribute("d")!;
            Assert.StartsWith("M166.67,25 L333.33,10 L500,100 L1000,55", read, StringComparison.Ordinal);
            Assert.Single(cut.FindAll("path.tp-line.tp-second"));

            // Average over the sampled time (weighted by each point's span), peak, and one hover column per point.
            Assert.Contains("average 100,0 MB/s · peak 180,0 MB/s", cut.Find(".tp-figure").TextContent, StringComparison.Ordinal);
            Assert.Equal(4, cut.FindAll(".tp-col").Count);
            Assert.Contains("Read 180,0 MB/s", cut.FindAll(".tp-tip")[1].TextContent.Replace("\n", " ", StringComparison.Ordinal).Replace("  ", " ", StringComparison.Ordinal), StringComparison.Ordinal);
            Assert.Contains("flip", cut.FindAll(".tp-tip")[3].ClassName, StringComparison.Ordinal);
            Assert.Equal(4, cut.FindAll(".tp-table tbody tr").Count);
            Assert.Contains("Transferred", cut.Find(".tp-table thead").TextContent, StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public void A_running_session_shows_its_current_rate_and_a_single_series_chart_has_no_second_line()
    {
        var cut = Render<ThroughputChart>(p => p.Add(c => c.Data, Data).Add(c => c.Running, true).Add(c => c.Current, 250 * Mb)
            .Add(c => c.FirstLabel, "Copied").Add(c => c.Second, null).Add(c => c.SecondLabel, null));
        Assert.Contains("now 250", cut.Find(".tp-figure").TextContent, StringComparison.Ordinal);
        Assert.Empty(cut.FindAll("path.tp-line.tp-second"));
        Assert.Single(cut.FindAll(".tp-legend span"));

        var empty = Render<ThroughputChart>(p => p.Add(c => c.Data, Data with { Points = [] }).Add(c => c.Running, true));
        Assert.Contains("The chart starts once data moves", empty.Markup, StringComparison.Ordinal);
        Assert.Empty(empty.FindAll("svg"));
    }
}
