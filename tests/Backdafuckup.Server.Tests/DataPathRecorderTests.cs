using Backdafuckup.Contracts;
using Backdafuckup.Server.Engine;
using Microsoft.Extensions.Time.Testing;

namespace Backdafuckup.Server.Tests;

/// <summary>
/// The data path's numbers (spec 2026-11-27-1346): bytes per edge from the flows' counters, Ø over the time an edge carried
/// data, the last 15 minutes, 15-minute buckets, busy shares and the bottleneck; abandoned routes leave no trace; switched
/// off, the path stays without numbers.
/// </summary>
[Trait("Category", "Unit")]
public sealed class DataPathRecorderTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 27, 22, 0, 0, TimeSpan.Zero);
    private readonly FakeTimeProvider _clock = new(Start);

    private static readonly DataPathNode Source = DataPathNode.Source("pool/ds1", "ds1", "pool");
    private static readonly DataPathNode ProxyA = DataPathNode.Proxy(Guid.Parse("00000000-0000-0000-0000-00000000000a"), "proxy-a");
    private static readonly DataPathNode Repository = DataPathNode.Repository(Guid.Parse("00000000-0000-0000-0000-0000000000b1"), "lab1", Guid.Parse("00000000-0000-0000-0000-00000000000b"), "proxy-b");

    private DataPathRoute Route() => new DataPathRoute()
        .Data(Source, ProxyA, "hotadd", DataPathMeasure.Read)
        .Data(ProxyA, Repository, "data port", DataPathMeasure.Stored)
        .Metadata(ProxyA);

    [Fact]
    public void Edges_sum_their_flows_and_average_over_the_time_they_carried_data()
    {
        var recorder = new DataPathRecorder(Guid.NewGuid(), recording: true, _clock);
        var first = recorder.Begin(Route());
        var second = recorder.Begin(Route());

        // 10 minutes: both disks run; 400 MB read and 100 MB stored each.
        _clock.Advance(TimeSpan.FromMinutes(10));
        first.Report(400_000_000, 100_000_000);
        second.Report(400_000_000, 100_000_000);
        var (path, changed) = recorder.Tick(_clock.GetUtcNow());
        Assert.True(changed);

        var read = path.Edges.Single(e => e.Transport == "hotadd");
        var port = path.Edges.Single(e => e.Transport == "data port");
        Assert.Equal((800_000_000L, 200_000_000L), (read.Bytes, port.Bytes));
        Assert.Equal(600, read.ActiveSeconds, 1);
        Assert.Equal(800_000_000 / 600.0, read.AverageBytesPerSecond, 0);
        Assert.Equal(800_000_000 / 600.0, read.RecentBytesPerSecond!.Value, 0);
        Assert.True(read.Active);

        var metadata = path.Edges.Single(e => e.Kind == DataPathEdgeKinds.Metadata);
        Assert.Equal((ProxyA.Id, "server", 0L), (metadata.From, metadata.To, metadata.Bytes));
        Assert.Equal(["source"], path.Nodes.Single(n => n.Id == Source.Id).Roles);
        Assert.Equal(["read"], path.Nodes.Single(n => n.Id == ProxyA.Id).Roles);
        Assert.Equal(["store"], path.Nodes.Single(n => n.Id == Repository.Id).Roles);

        // Both end; an idle hour later the edge's Ø stays that of its active time, its recent Ø drops to nothing.
        first.End();
        second.End();
        recorder.Tick(_clock.GetUtcNow());
        _clock.Advance(TimeSpan.FromHours(1));
        (path, changed) = recorder.Tick(_clock.GetUtcNow());
        Assert.False(changed);
        read = path.Edges.Single(e => e.Transport == "hotadd");
        Assert.Equal(600, read.ActiveSeconds, 1);
        Assert.Equal(800_000_000 / 600.0, read.AverageBytesPerSecond, 0);
        Assert.Equal(0, read.RecentBytesPerSecond!.Value, 0);
        Assert.False(read.Active);
    }

    [Fact]
    public void An_edge_that_carried_data_for_less_than_a_tenth_of_a_second_reports_that_time_not_zero()
    {
        // A small disk on a fast machine: 4 MB in 24 ms. Bytes / ActiveSeconds must stay the average the edge shows.
        var recorder = new DataPathRecorder(Guid.NewGuid(), recording: true, _clock);
        var flow = recorder.Begin(Route());
        _clock.Advance(TimeSpan.FromMilliseconds(24));
        flow.Report(4_194_304, 3_407_975);
        flow.End();
        var (path, _) = recorder.Tick(_clock.GetUtcNow());

        var read = path.Edges.Single(e => e.Transport == "hotadd");
        Assert.Equal(0.024, read.ActiveSeconds, 3);
        Assert.Equal(read.Bytes / read.ActiveSeconds, read.AverageBytesPerSecond, 0);
    }

    [Fact]
    public void A_repository_on_a_lun_gets_the_hop_to_it_for_what_is_stored_and_from_it_for_what_is_read()
    {
        var lun = new DataPathNode("lun:b/disk1", DataPathNodeKinds.Lun, "nas-1", "iSCSI LUN of repository disk disk1", "10.0.1.8");
        var recorder = new DataPathRecorder(Guid.NewGuid(), recording: true, _clock)
        {
            Backing = node => node.Id == Repository.Id ? (lun, "iscsi") : null,
        };
        var backup = recorder.Begin(Route());
        var restore = recorder.Begin(new DataPathRoute().Data(Repository, ProxyA, "data port", DataPathMeasure.Read));
        _clock.Advance(TimeSpan.FromMinutes(1));
        backup.Report(400_000_000, 100_000_000);
        restore.Report(50_000_000, 0);
        var (path, _) = recorder.Tick(_clock.GetUtcNow());

        var into = path.Edges.Single(e => e.From == Repository.Id && e.To == lun.Id);
        var from = path.Edges.Single(e => e.From == lun.Id && e.To == Repository.Id);
        Assert.Equal(("iscsi", 100_000_000L), (into.Transport, into.Bytes));
        Assert.Equal(("iscsi", 50_000_000L), (from.Transport, from.Bytes));
        Assert.Contains("write", path.Nodes.Single(n => n.Id == lun.Id).Roles);
        Assert.Single(path.Nodes, n => n.Id == lun.Id);

        // Every new hop is looked up once, the metadata to the server too.
        Assert.Contains(recorder.Unresolved(), l => l.Kind == DataPathEdgeKinds.Metadata);
        Assert.Contains(recorder.Unresolved(), l => l.Transport == "iscsi");
    }

    [Fact]
    public void Bytes_go_into_15_minute_buckets_from_the_start_of_the_session()
    {
        var recorder = new DataPathRecorder(Guid.NewGuid(), recording: true, _clock);
        var flow = recorder.Begin(Route());
        long read = 0;
        for (var tick = 1; tick <= 70; tick++)
        {
            // 30 s ticks: 10 MB per tick for 20 minutes, then 30 MB per tick.
            _clock.Advance(TimeSpan.FromSeconds(30));
            read += tick <= 40 ? 10_000_000 : 30_000_000;
            flow.Report(read, read / 4);
            recorder.Tick(_clock.GetUtcNow());
        }

        var path = recorder.Current();
        var edge = path.Edges.Single(e => e.Transport == "hotadd");
        Assert.Equal(900, path.BucketSeconds);

        // Buckets: ticks 1–29 (up to 14:30), 30–59 (11 of 10 MB, 19 of 30 MB), 60–70; each tick's bytes go to the bucket it ends in.
        Assert.Equal([290_000_000L, (11 * 10_000_000L) + (19 * 30_000_000L), 11 * 30_000_000L], edge.Buckets);
        Assert.Equal(read, edge.Buckets.Sum());

        // The last 15 minutes: 30 MB per 30 s.
        Assert.Equal(1_000_000, edge.RecentBytesPerSecond!.Value, 0);
    }

    [Fact]
    public void The_busiest_stage_from_85_percent_on_is_the_bottleneck()
    {
        var recorder = new DataPathRecorder(Guid.NewGuid(), recording: true, _clock);
        var flow = recorder.Begin(Route());
        _clock.Advance(TimeSpan.FromSeconds(30));
        flow.Report(100, 50);
        flow.ReportLoads(source: 0.3, processing: 0.4, target: 0.92);
        var (path, _) = recorder.Tick(_clock.GetUtcNow());

        var port = path.Edges.Single(e => e.Transport == "data port");
        Assert.Equal(0.92, port.Busy);
        Assert.Equal(0.3, path.Edges.Single(e => e.Transport == "hotadd").Busy);
        Assert.Equal(0.3, path.Nodes.Single(n => n.Id == Source.Id).Busy);
        Assert.Equal(0.4, path.Nodes.Single(n => n.Id == ProxyA.Id).Busy);
        Assert.Equal(port.Id, path.Bottleneck);
        Assert.Equal("proxy-a → lab1, 92 % busy", path.BottleneckReason);

        // Below the threshold: balanced.
        flow.ReportLoads(0.5, 0.6, 0.7);
        _clock.Advance(TimeSpan.FromSeconds(30));
        (path, _) = recorder.Tick(_clock.GetUtcNow());
        Assert.Null(path.Bottleneck);
    }

    [Fact]
    public void An_abandoned_route_leaves_no_edges_or_nodes_behind()
    {
        var recorder = new DataPathRecorder(Guid.NewGuid(), recording: true, _clock);
        var refused = recorder.Begin(Route());
        recorder.Abandon(refused);

        // The fallback: through the server.
        var here = recorder.Begin(new DataPathRoute()
            .Data(Source, ProxyA, "hotadd", DataPathMeasure.Read)
            .Data(ProxyA, DataPathNode.Server, "tunnel", DataPathMeasure.Read)
            .Data(DataPathNode.Server, Repository, "repository lane", DataPathMeasure.Stored));
        _clock.Advance(TimeSpan.FromSeconds(30));
        here.Report(1000, 300);
        var (path, _) = recorder.Tick(_clock.GetUtcNow());

        Assert.DoesNotContain(path.Edges, e => e.Transport == "data port");
        Assert.DoesNotContain(path.Edges, e => e.Kind == DataPathEdgeKinds.Metadata);
        Assert.Equal(["hotadd", "tunnel", "repository lane"], path.Edges.Select(e => e.Transport));
        Assert.Equal([1000L, 1000L, 300L], path.Edges.Select(e => e.Bytes));
        Assert.Equal(4, path.Nodes.Count);
        Assert.Equal("ds1 › proxy-a › Backup server › lab1", DataPathSummary.Of(path)!.Chain);
    }

    [Fact]
    public void Switched_off_the_path_stays_without_numbers()
    {
        var recorder = new DataPathRecorder(Guid.NewGuid(), recording: false, _clock);
        var flow = recorder.Begin(Route());
        flow.Report(1000, 300);
        flow.ReportLoads(1, 1, 1);
        _clock.Advance(TimeSpan.FromMinutes(5));
        var (path, _) = recorder.Tick(_clock.GetUtcNow());

        Assert.False(path.Recording);
        Assert.Equal(3, path.Edges.Count);
        Assert.All(path.Edges, e => Assert.Equal((0L, 0.0, (double?)null, (double?)null), (e.Bytes, e.AverageBytesPerSecond, e.RecentBytesPerSecond, e.Busy)));
        Assert.Null(path.Bottleneck);
        var summary = DataPathSummary.Of(path)!;
        Assert.Equal(("ds1 › proxy-a › lab1", (double?)null), (summary.Chain, summary.BytesPerSecond));
    }
}
