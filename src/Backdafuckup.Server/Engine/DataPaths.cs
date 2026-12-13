using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Backdafuckup.Server.Engine;

/// <summary>Which of a flow's counters a leg carries.</summary>
public enum DataPathMeasure
{
    /// <summary>Not measured (metadata).</summary>
    None,

    /// <summary>Bytes read from the source.</summary>
    Read,

    /// <summary>Bytes written to the target: stored after compression, sent by a copy, written to tape or a restore target.</summary>
    Stored,
}

/// <summary>A machine or store on a session's path.</summary>
/// <param name="Machine">Where it runs, for its network interfaces: <c>server</c>, <c>proxy:&lt;id&gt;</c>, or an address.</param>
public sealed record DataPathNode(string Id, string Kind, string Name, string? Detail = null, string? Machine = null)
{
    /// <summary>A repository's directory on the machine that holds it (to find the repository disk under it); not shown.</summary>
    public string? Path { get; init; }

    public static DataPathNode Server { get; } = new("server", DataPathNodeKinds.Server, "Backup server", null, "server");

    public static DataPathNode Proxy(Guid id, string name, string? detail = null) =>
        new($"proxy:{id:N}", DataPathNodeKinds.Proxy, name, detail, $"proxy:{id:N}");

    /// <param name="holderProxyId">The proxy that holds it; null: this server.</param>
    public static DataPathNode Repository(Guid id, string name, Guid? holderProxyId, string? holderName) =>
        new($"repository:{id:N}", DataPathNodeKinds.Repository, name, holderName is null ? null : $"on {holderName}", holderProxyId is { } p ? $"proxy:{p:N}" : "server");

    public static DataPathNode Bucket(Guid repositoryId, string location, string? endpoint) =>
        new($"bucket:{repositoryId:N}", DataPathNodeKinds.Bucket, location, endpoint, endpoint);

    /// <summary>A catalogued repository (or extent) and, on object storage, its bucket.</summary>
    /// <param name="holderName">The name of the proxy that holds it (null: this server).</param>
    public static (DataPathNode Repository, DataPathNode? Bucket) For(Data.BackupRepositoryEntity repository, string? holderName)
    {
        ArgumentNullException.ThrowIfNull(repository);
        var node = Repository(repository.Id, repository.Name, repository.HostProxyId, repository.HostProxyId is null ? null : holderName ?? "a proxy") with
        {
            Path = repository.HostProxyId is null ? null : repository.Path,
        };
        if (repository.ObjectStore is not { } store)
        {
            return (node, null);
        }

        var endpoint = Uri.TryCreate(store.Endpoint, UriKind.Absolute, out var uri) ? uri.Host : store.Endpoint;
        var location = string.IsNullOrEmpty(store.Prefix) ? store.Bucket : $"{store.Bucket}/{store.Prefix.Trim('/')}";
        return (node, Bucket(repository.Id, location, endpoint));
    }

    /// <param name="key">What makes it unique in the session: the connection and the storage.</param>
    public static DataPathNode Source(string key, string name, string? detail = null, string? address = null) =>
        new($"source:{key}", DataPathNodeKinds.Source, name, detail, address);

    /// <param name="detail">Where it is attached: "on proxy01", "on tape agent tapehost".</param>
    /// <param name="machine">The machine it is attached to (<c>server</c>, <c>proxy:&lt;id&gt;</c>, an address).</param>
    public static DataPathNode Drive(Guid id, string name, string? detail, string? machine) =>
        new($"drive:{id:N}", DataPathNodeKinds.Drive, name, detail, machine);

    public static DataPathNode Target(string key, string name, string? detail = null, string? address = null) =>
        new($"target:{key}", DataPathNodeKinds.Target, name, detail, address);

    /// <summary>The iSCSI LUN under a repository disk of a proxy: named after its target, reached at its portals.</summary>
    public static DataPathNode Lun(Guid proxyId, Core.Proxies.ProxyRepositoryLun lun)
    {
        ArgumentNullException.ThrowIfNull(lun);
        var portals = lun.Portals.Select(Core.Proxies.HostInterfaces.HostOf).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new($"lun:{proxyId:N}/{lun.Disk}", DataPathNodeKinds.Lun, TargetName(lun.TargetIqn), $"iSCSI LUN of repository disk {lun.Disk}",
            portals.Count > 0 ? string.Join(",", portals) : null);
    }

    /// <summary>
    /// "srv-nas" of "iqn.2000-01.com.example:srv-nas.default-target.1a2b": the part after the colon up to its first dot; other
    /// names (eui., naa.) as they are.
    /// </summary>
    public static string TargetName(string iqn)
    {
        ArgumentNullException.ThrowIfNull(iqn);
        var colon = iqn.IndexOf(':', StringComparison.Ordinal);
        if (colon < 0 || colon == iqn.Length - 1)
        {
            return iqn;
        }

        var name = iqn[(colon + 1)..];
        var dot = name.IndexOf('.', StringComparison.Ordinal);
        return dot > 0 ? name[..dot] : name;
    }
}

/// <summary>One hop of a flow.</summary>
public sealed record DataPathLeg(DataPathNode From, DataPathNode To, string Transport, DataPathMeasure Measure, string Kind = DataPathEdgeKinds.Data)
{
    public string Id => $"{From.Id}>{To.Id}>{Kind}>{Transport}";
}

/// <summary>The legs of one flow, built in order from the source to the target.</summary>
public sealed class DataPathRoute
{
    private readonly List<DataPathLeg> _legs = [];

    public IReadOnlyList<DataPathLeg> Legs => _legs;

    public DataPathRoute Data(DataPathNode from, DataPathNode to, string transport, DataPathMeasure measure)
    {
        if (from.Id != to.Id)
        {
            _legs.Add(new DataPathLeg(from, to, transport, measure));
        }

        return this;
    }

    /// <summary>Indexes, manifests and status between <paramref name="from"/> and the server (not measured).</summary>
    public DataPathRoute Metadata(DataPathNode from)
    {
        if (from.Id != DataPathNode.Server.Id)
        {
            _legs.Add(new DataPathLeg(from, DataPathNode.Server, "metadata", DataPathMeasure.None, DataPathEdgeKinds.Metadata));
        }

        return this;
    }
}

/// <summary>
/// One disk, object, archive or restore on its route. The runner reports its cumulative counters where it reports progress
/// anyway; the recorder reads them every tick.
/// </summary>
public sealed class DataFlow : IDisposable
{
    private readonly TimeProvider _time;
    private long _read;
    private long _stored;
    private double _sourceLoad = -1;
    private double _processingLoad = -1;
    private double _targetLoad = -1;
    private long _endedTicks;

    internal DataFlow(DataPathRecorder recorder, IReadOnlyList<DataPathLeg> legs, TimeProvider time, bool recording)
    {
        Recorder = recorder;
        Legs = legs;
        _time = time;
        Recording = recording;
        Started = time.GetUtcNow();
    }

    internal DataPathRecorder Recorder { get; }

    internal IReadOnlyList<DataPathLeg> Legs { get; }

    internal bool Recording { get; }

    internal DateTimeOffset Started { get; }

    internal DateTimeOffset? Ended => Interlocked.Read(ref _endedTicks) is var t and > 0 ? new DateTimeOffset(t, TimeSpan.Zero) : null;

    internal long Read => Volatile.Read(ref _read);

    internal long Stored => Volatile.Read(ref _stored);

    internal double? SourceLoad => Load(ref _sourceLoad);

    internal double? ProcessingLoad => Load(ref _processingLoad);

    internal double? TargetLoad => Load(ref _targetLoad);

    /// <summary>Cumulative bytes of this flow so far (read from the source; written to the target).</summary>
    public void Report(long readBytes, long storedBytes)
    {
        if (!Recording)
        {
            return;
        }

        Volatile.Write(ref _read, Math.Max(0, readBytes));
        Volatile.Write(ref _stored, Math.Max(0, storedBytes));
    }

    /// <summary>The share of time the source, the processing and the target were busy (0..1), as the pipeline measures it.</summary>
    public void ReportLoads(double source, double processing, double target)
    {
        if (!Recording)
        {
            return;
        }

        Volatile.Write(ref _sourceLoad, source);
        Volatile.Write(ref _processingLoad, processing);
        Volatile.Write(ref _targetLoad, target);
    }

    /// <summary>The flow is done: its counters stay, it no longer counts as running.</summary>
    public void End() => Interlocked.CompareExchange(ref _endedTicks, _time.GetUtcNow().UtcTicks, 0);

    public void Dispose() => End();

    private static double? Load(ref double field) => Volatile.Read(ref field) is var v and >= 0 ? v : null;
}

/// <summary>The path of one session: its nodes and edges, fed by its flows, turned into numbers every tick.</summary>
public sealed class DataPathRecorder
{
    /// <summary>Ø of the last this long.</summary>
    public static readonly TimeSpan RecentWindow = TimeSpan.FromMinutes(15);

    /// <summary>From this busy share or link use on, a stage or link is the bottleneck.</summary>
    public const double BottleneckThreshold = 0.85;

    private readonly object _lock = new();
    private readonly List<DataPathNode> _nodes = [];
    private readonly Dictionary<string, NodeState> _nodeStates = new(StringComparer.Ordinal);
    private readonly List<EdgeState> _edges = [];
    private readonly Dictionary<string, EdgeState> _edgesById = new(StringComparer.Ordinal);
    private readonly List<DataFlow> _running = [];
    private readonly TimeProvider _time;
    private DateTimeOffset _lastTick;
    private DataPathDto? _last;
    private bool _changed = true;

    internal DataPathRecorder(Guid sessionId, bool recording, TimeProvider time)
    {
        SessionId = sessionId;
        Recording = recording;
        _time = time;
        Started = time.GetUtcNow();
        _lastTick = Started;
    }

    /// <summary>A recorder that keeps nothing (sessions without a recorder, e.g. in tests that run a runner alone).</summary>
    public static DataPathRecorder None { get; } = new(Guid.Empty, recording: false, TimeProvider.System) { Discards = true };

    public Guid SessionId { get; }

    public bool Recording { get; }

    public DateTimeOffset Started { get; }

    internal bool Discards { get; private init; }

    internal int BucketSeconds { get; init; } = 900;

    /// <summary>
    /// What a repository lies on, when that is a machine of its own (the iSCSI LUN under a proxy's repository disk): the node
    /// and the transport to it. Null: nothing is added.
    /// </summary>
    internal Func<DataPathNode, (DataPathNode Node, string Transport)?>? Backing { get; init; }

    /// <summary>Takes a machine's cards for the interfaces of its hops (a computer's, as its agent reported them).</summary>
    internal Action<string, DataPathHost>? Hosts { get; init; }

    /// <summary>A computer's cards, as its agent reported them with the backup: the interfaces of its hops are looked up in them.</summary>
    public void Remember(string machine, DataPathHost host)
    {
        if (!Discards)
        {
            Hosts?.Invoke(machine, host);
        }
    }

    /// <summary>The route of a disk, object, archive or restore is decided: its legs join the path, and its counters are read from now on.</summary>
    public DataFlow Begin(DataPathRoute route)
    {
        ArgumentNullException.ThrowIfNull(route);
        var legs = Backing is null || Discards ? route.Legs : WithBacking(route.Legs, Backing);
        var flow = new DataFlow(this, [.. legs], _time, Recording && !Discards);
        if (Discards || legs.Count == 0)
        {
            return flow;
        }

        lock (_lock)
        {
            foreach (var leg in legs)
            {
                AddNode(leg.From);
                AddNode(leg.To);
                if (!_edgesById.TryGetValue(leg.Id, out var edge))
                {
                    edge = new EdgeState(leg, _time.GetUtcNow());
                    _edges.Add(edge);
                    _edgesById[leg.Id] = edge;
                    _changed = true;
                }

                if (leg.Measure != DataPathMeasure.None)
                {
                    edge.Flows.Add(flow);
                }
            }

            _running.Add(flow);
        }

        return flow;
    }

    /// <summary>
    /// The route of <paramref name="flow"/> was not taken after all (refused before anything was written; a fallback
    /// follows): its edges and nodes go again unless another flow uses them or they carried data.
    /// </summary>
    public void Abandon(DataFlow flow)
    {
        ArgumentNullException.ThrowIfNull(flow);
        flow.End();
        if (Discards)
        {
            return;
        }

        lock (_lock)
        {
            _running.Remove(flow);
            foreach (var leg in flow.Legs)
            {
                if (_edgesById.TryGetValue(leg.Id, out var edge))
                {
                    edge.Flows.Remove(flow);
                    if (edge.Flows.Count == 0 && edge.Bytes == 0 && !_running.Any(f => f.Legs.Any(l => l.Id == leg.Id)))
                    {
                        _edges.Remove(edge);
                        _edgesById.Remove(leg.Id);
                        _changed = true;
                    }
                }
            }

            foreach (var node in _nodes.Where(n => !_edges.Any(e => e.Leg.From.Id == n.Id || e.Leg.To.Id == n.Id)).ToList())
            {
                _nodes.Remove(node);
                _nodeStates.Remove(node.Id);
                _changed = true;
            }
        }
    }

    /// <summary>Data hops whose network interfaces were not looked up yet.</summary>
    internal IReadOnlyList<DataPathLeg> Unresolved()
    {
        lock (_lock)
        {
            return [.. _edges.Where(e => !e.Resolved).Select(e => e.Leg)];
        }
    }

    /// <summary>The interfaces on both ends of a hop (null where not known); looked up once.</summary>
    internal void SetInterfaces(string legId, DataPathInterfaceDto? from, DataPathInterfaceDto? to)
    {
        lock (_lock)
        {
            if (_edgesById.TryGetValue(legId, out var edge))
            {
                edge.FromInterface = from;
                edge.ToInterface = to;
                edge.Resolved = true;
                _changed |= from is not null || to is not null;
            }
        }
    }

    /// <summary>Whether anything was declared (a path to show).</summary>
    public bool HasPath
    {
        get
        {
            lock (_lock)
            {
                return _nodes.Count > 0;
            }
        }
    }

    /// <summary>The path with the numbers of the last tick (or without numbers before the first).</summary>
    public DataPathDto Current()
    {
        lock (_lock)
        {
            return _last ?? Build(_time.GetUtcNow());
        }
    }

    /// <summary>
    /// Reads the flows' counters: bytes and active time per edge, the 15-minute buckets and the recent window, busy
    /// shares and the bottleneck. Returns the path and whether it changed since the last tick.
    /// </summary>
    internal (DataPathDto Path, bool Changed) Tick(DateTimeOffset now)
    {
        lock (_lock)
        {
            var changed = _changed;
            if (Recording)
            {
                var from = _lastTick;
                foreach (var edge in _edges)
                {
                    changed |= edge.Advance(from, now, Started, BucketSeconds);
                }

                foreach (var node in _nodeStates.Values)
                {
                    node.Busy = null;
                }

                // Busy shares of the running flows (the last value stays once a flow ended).
                foreach (var flow in _running)
                {
                    ApplyLoads(flow);
                }

                _running.RemoveAll(f => f.Ended is { } ended && ended <= now);
                foreach (var node in _nodeStates.Values)
                {
                    node.LastBusy = node.Busy ?? node.LastBusy;
                }

                foreach (var edge in _edges)
                {
                    edge.LastBusy = edge.Busy ?? edge.LastBusy;
                }
            }

            _lastTick = now;
            _changed = false;
            _last = Build(now);
            return (_last, changed);
        }
    }

    private void ApplyLoads(DataFlow flow)
    {
        // The source's load on the first read hop and the source; processing where the last read hop ends (a proxy that
        // only relays through a tunnel does not process).
        var firstRead = flow.Legs.FirstOrDefault(l => l.Measure == DataPathMeasure.Read);
        var lastRead = flow.Legs.LastOrDefault(l => l.Measure == DataPathMeasure.Read);
        foreach (var leg in flow.Legs)
        {
            if (!_edgesById.ContainsKey(leg.Id))
            {
                continue;
            }

            if (leg.Measure == DataPathMeasure.Read)
            {
                if (ReferenceEquals(leg, firstRead))
                {
                    Max(_nodeStates[leg.From.Id], flow.SourceLoad);
                    _edgesById[leg.Id].Busy = Larger(_edgesById[leg.Id].Busy, flow.SourceLoad);
                }

                if (ReferenceEquals(leg, lastRead))
                {
                    Max(_nodeStates[leg.To.Id], flow.ProcessingLoad);
                }
            }
            else if (leg.Measure == DataPathMeasure.Stored && leg.To.Kind is DataPathNodeKinds.Repository or DataPathNodeKinds.Drive or DataPathNodeKinds.Target)
            {
                _edgesById[leg.Id].Busy = Larger(_edgesById[leg.Id].Busy, flow.TargetLoad);
            }
        }
    }

    private static void Max(NodeState node, double? load) => node.Busy = Larger(node.Busy, load);

    private static double? Larger(double? a, double? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);

    /// <summary>
    /// The legs with the hops to what their repositories lie on: what is stored into a repository goes on to its LUN, what is
    /// read from one comes from its LUN first.
    /// </summary>
    private static IReadOnlyList<DataPathLeg> WithBacking(IReadOnlyList<DataPathLeg> legs, Func<DataPathNode, (DataPathNode Node, string Transport)?> backing)
    {
        List<DataPathLeg>? result = null;
        foreach (var leg in legs)
        {
            if (leg.Kind != DataPathEdgeKinds.Data)
            {
                continue;
            }

            if (leg.Measure == DataPathMeasure.Stored && leg.To.Kind == DataPathNodeKinds.Repository && backing(leg.To) is { } into)
            {
                Add(new DataPathLeg(leg.To, into.Node, into.Transport, DataPathMeasure.Stored));
            }

            if (leg.Measure == DataPathMeasure.Read && leg.From.Kind == DataPathNodeKinds.Repository && backing(leg.From) is { } from)
            {
                Add(new DataPathLeg(from.Node, leg.From, from.Transport, DataPathMeasure.Read));
            }
        }

        return result ?? legs;

        void Add(DataPathLeg added)
        {
            result ??= [.. legs];
            if (result.All(l => l.Id != added.Id))
            {
                result.Add(added);
            }
        }
    }

    private void AddNode(DataPathNode node)
    {
        if (_nodeStates.ContainsKey(node.Id))
        {
            return;
        }

        _nodes.Add(node);
        _nodeStates[node.Id] = new NodeState();
        _changed = true;
    }

    private DataPathDto Build(DateTimeOffset now)
    {
        var roles = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        void Role(string node, string role)
        {
            var list = roles.TryGetValue(node, out var l) ? l : roles[node] = [];
            if (!list.Contains(role, StringComparer.Ordinal))
            {
                list.Add(role);
            }
        }

        foreach (var edge in _edges)
        {
            var leg = edge.Leg;
            switch (leg.Measure)
            {
                case DataPathMeasure.Read:
                    Role(leg.From.Id, "source");
                    Role(leg.To.Id, "read");
                    break;
                case DataPathMeasure.Stored:
                    Role(leg.To.Id, leg.To.Kind switch
                    {
                        DataPathNodeKinds.Repository => "store",
                        DataPathNodeKinds.Bucket => "upload",
                        DataPathNodeKinds.Drive or DataPathNodeKinds.Lun => "write",
                        DataPathNodeKinds.Target => "restore",
                        _ => "relay",
                    });
                    break;
                default:
                    Role(leg.To.Id, "metadata");
                    break;
            }
        }

        var nodes = _nodes.Select(n => new DataPathNodeDto(n.Id, n.Kind, n.Name, n.Detail)
        {
            Busy = Recording ? Round(_nodeStates[n.Id].LastBusy) : null,
            Roles = roles.GetValueOrDefault(n.Id) ?? [],
        }).ToList();
        var edges = _edges.Select(e => e.ToDto(Recording)).ToList();

        // The bottleneck: the busiest measured stage or hop, from the threshold on.
        string? bottleneck = null;
        string? reason = null;
        if (Recording)
        {
            var links = edges.Where(e => e.LinkUse >= BottleneckThreshold).OrderByDescending(e => e.LinkUse).FirstOrDefault();
            var candidates = edges.Where(e => e.Busy is not null).Select(e => (e.Id, Busy: e.Busy!.Value, Label: $"{Name(nodes, e.From)} → {Name(nodes, e.To)}"))
                .Concat(nodes.Where(n => n.Busy is not null && n.Roles.Contains("read", StringComparer.Ordinal))
                    .Select(n => (n.Id, Busy: n.Busy!.Value, Label: $"processing on {n.Name}")))
                .OrderByDescending(c => c.Busy)
                .ToList();
            if (links is not null)
            {
                // A link that runs near its speed limits the session, whatever the stages measure.
                bottleneck = links.Id;
                reason = $"{Name(nodes, links.From)} → {Name(nodes, links.To)}, link {links.LinkUse!.Value.ToString("P0", CultureInfo.CurrentCulture)} used";
            }
            else if (candidates.FirstOrDefault() is { Id: not null } top && top.Busy >= BottleneckThreshold)
            {
                bottleneck = top.Id;
                reason = $"{top.Label}, {top.Busy.ToString("P0", CultureInfo.CurrentCulture)} busy";
            }
        }

        return new DataPathDto
        {
            Recording = Recording,
            StartedUtc = Started,
            UpdatedUtc = now,
            BucketSeconds = BucketSeconds,
            Nodes = nodes,
            Edges = edges,
            Bottleneck = bottleneck,
            BottleneckReason = reason,
        };
    }

    private static string Name(List<DataPathNodeDto> nodes, string id) => nodes.FirstOrDefault(n => n.Id == id)?.Name ?? id;

    private static double? Round(double? value) => value is { } v ? Math.Round(v, 3) : null;

    private sealed class NodeState
    {
        public double? Busy { get; set; }

        public double? LastBusy { get; set; }
    }

    private sealed class EdgeState(DataPathLeg leg, DateTimeOffset created)
    {
        // Cumulative bytes at each tick of the last 15 minutes, from nothing at the edge's start.
        private readonly Queue<(DateTimeOffset At, long Bytes)> _window = new([(created, 0L)]);
        private long _endedBytes;

        public DataPathLeg Leg { get; } = leg;

        /// <summary>Flows on it that still run (ended ones are folded into <see cref="_endedBytes"/>).</summary>
        public List<DataFlow> Flows { get; } = [];

        public long Bytes { get; private set; }

        public double ActiveSeconds { get; private set; }

        public List<long> Buckets { get; } = [];

        public bool Active { get; private set; }

        public double? Recent { get; private set; }

        public double? Busy { get; set; }

        public double? LastBusy { get; set; }

        public bool Resolved { get; set; }

        public DataPathInterfaceDto? FromInterface { get; set; }

        public DataPathInterfaceDto? ToInterface { get; set; }

        /// <summary>Counts the flows' bytes up to <paramref name="now"/>; true when anything moved.</summary>
        public bool Advance(DateTimeOffset from, DateTimeOffset now, DateTimeOffset started, int bucketSeconds)
        {
            Busy = null;
            long total = _endedBytes;
            DateTimeOffset? first = null;
            DateTimeOffset? last = null;
            foreach (var flow in Flows)
            {
                var value = Leg.Measure == DataPathMeasure.Read ? flow.Read : flow.Stored;
                total += value;
                var end = flow.Ended ?? now;
                if (flow.Started < now && end > from)
                {
                    first = first is { } f && f < flow.Started ? f : flow.Started;
                    last = last is { } l && l > end ? l : end;
                }
            }

            // Ended flows keep their bytes and leave the list.
            foreach (var flow in Flows.Where(f => f.Ended is { } e && e <= now).ToList())
            {
                _endedBytes += Leg.Measure == DataPathMeasure.Read ? flow.Read : flow.Stored;
                Flows.Remove(flow);
            }

            if (first is { } begin && last is { } finish)
            {
                var span = (Min(finish, now) - Max(begin, from)).TotalSeconds;
                ActiveSeconds += Math.Max(0, span);
            }

            var delta = Math.Max(0, total - Bytes);
            Bytes = Math.Max(Bytes, total);
            Active = delta > 0;
            if (delta > 0)
            {
                var index = Math.Max(0, (int)((now - started).TotalSeconds / bucketSeconds));
                while (Buckets.Count <= index)
                {
                    Buckets.Add(0);
                }

                // A tick's bytes go to the bucket the tick ends in (at most one tick off at a boundary).
                Buckets[index] += delta;
            }

            _window.Enqueue((now, Bytes));
            while (_window.Count > 1 && _window.ElementAt(1).At <= now - RecentWindow)
            {
                _window.Dequeue();
            }

            var oldest = _window.Peek();
            var seconds = (now - oldest.At).TotalSeconds;
            Recent = seconds >= 60 ? (Bytes - oldest.Bytes) / seconds : null;
            return delta > 0;
        }

        public DataPathEdgeDto ToDto(bool recording)
        {
            var average = recording && ActiveSeconds > 0 ? Math.Round(Bytes / ActiveSeconds) : 0;
            var speed = new[] { FromInterface?.SpeedBitsPerSecond, ToInterface?.SpeedBitsPerSecond }.Where(s => s is > 0).Min();
            return new DataPathEdgeDto(Leg.Id, Leg.From.Id, Leg.To.Id, Leg.Kind, Leg.Transport)
            {
                Bytes = recording ? Bytes : 0,
                // Milliseconds: a small disk on a fast machine is done in a few of them, and Bytes / ActiveSeconds is the Ø.
                ActiveSeconds = recording ? Math.Round(ActiveSeconds, 3) : 0,
                AverageBytesPerSecond = average,
                RecentBytesPerSecond = recording && Recent is { } r ? Math.Round(r) : null,
                Buckets = recording ? [.. Buckets] : [],
                Active = recording && Active,
                Busy = recording ? Round(LastBusy) : null,
                FromInterface = FromInterface,
                ToInterface = ToInterface,

                // The share of the slower end's link speed the hop used on average.
                LinkUse = recording && speed is { } bits && average > 0 ? Math.Round(Math.Min(1, average * 8 / bits), 3) : null,
            };
        }

        private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

        private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;
    }
}

/// <summary>Routes of the runners that move whole objects between repositories (copy jobs, moves, tape, restores).</summary>
public static class DataPathRoutes
{
    /// <summary>A copy between two repositories (or extents) on its path: on one proxy, from proxy to proxy, or through the server.</summary>
    public static async Task<DataPathRoute> CopyAsync(IDbContextFactory<AppDbContext> dbFactory, Copy.CopyPath path, Guid sourceId, Guid targetId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        var nodes = await RepositoriesAsync(dbFactory, [sourceId, targetId], cancellationToken).ConfigureAwait(false);
        var (source, sourceBucket, sourceHolder) = nodes[sourceId];
        var (target, targetBucket, targetHolder) = nodes[targetId];
        var route = new DataPathRoute();
        if (sourceBucket is not null)
        {
            route.Data(sourceBucket, source, "s3", DataPathMeasure.Read);
        }

        switch (path.Route)
        {
            case Copy.CopyRoute.Proxy when sourceHolder is { } proxy:
                route.Data(source, proxy, "local", DataPathMeasure.Read).Data(proxy, target, "local", DataPathMeasure.Stored).Metadata(proxy);
                break;
            case Copy.CopyRoute.ProxyToProxy when sourceHolder is { } from:
                route.Data(source, from, "local", DataPathMeasure.Read).Data(from, target, "data port", DataPathMeasure.Stored).Metadata(from);
                break;
            default:
                route.Data(source, DataPathNode.Server, sourceHolder is null ? "local" : "repository lane", DataPathMeasure.Read)
                    .Data(DataPathNode.Server, target, targetHolder is null ? "local" : "repository lane", DataPathMeasure.Stored);
                break;
        }

        if (targetBucket is not null)
        {
            route.Data(target, targetBucket, "s3", DataPathMeasure.Stored);
        }

        return route;
    }

    /// <summary>
    /// Archive files onto tape: from the repository through the server to the drive (attached to the server, a tape agent
    /// or a proxy), or on the proxy that holds both, from its disk to its drive.
    /// </summary>
    public static async Task<DataPathRoute> TapeAsync(
        IDbContextFactory<AppDbContext> dbFactory, Guid repositoryId, Data.TapeLibraryEntity library, Data.TapeDriveEntity drive, bool writtenOnProxy, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(drive);
        var (repository, bucket, holder) = (await RepositoriesAsync(dbFactory, [repositoryId], cancellationToken).ConfigureAwait(false))[repositoryId];
        var proxyId = Data.TapeHostIds.ProxyOf(library.Host);
        string? where = null;
        if (proxyId is { } p)
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            where = await db.Proxies.AsNoTracking().Where(x => x.Id == p).Select(x => x.Name).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) ?? "a proxy";
        }
        else if (library.Host != Data.TapeHostIds.Local)
        {
            where = "a tape agent";
        }

        var driveNode = DataPathNode.Drive(drive.Id, drive.Name, where is null ? null : $"on {where}", proxyId is { } onProxy ? $"proxy:{onProxy:N}" : where is null ? "server" : null);
        var route = new DataPathRoute();
        if (bucket is not null)
        {
            route.Data(bucket, repository, "s3", DataPathMeasure.Read);
        }

        if (writtenOnProxy && holder is not null)
        {
            route.Data(repository, holder, "local", DataPathMeasure.Read).Data(holder, driveNode, "tape", DataPathMeasure.Stored).Metadata(holder);
        }
        else
        {
            route.Data(repository, DataPathNode.Server, holder is null ? "local" : "repository lane", DataPathMeasure.Read)
                .Data(DataPathNode.Server, driveNode, proxyId is not null ? "tape on proxy" : where is not null ? "tape agent" : "tape", DataPathMeasure.Stored);
        }

        return route;
    }

    /// <summary>A restore of whole disks: from the repository through the server to the target hypervisor (or cluster, computer).</summary>
    public static async Task<DataPathRoute> RestoreAsync(IDbContextFactory<AppDbContext> dbFactory, Guid repositoryId, Guid targetConnectionId, CancellationToken cancellationToken)
    {
        var (repository, bucket, holder) = (await RepositoriesAsync(dbFactory, [repositoryId], cancellationToken).ConfigureAwait(false))[repositoryId];
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var connection = await db.Connections.AsNoTracking().Where(c => c.Id == targetConnectionId)
            .Select(c => new { c.DisplayName, c.Kind, c.Address }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var target = DataPathNode.Target($"{targetConnectionId:N}", connection?.DisplayName ?? "target", null, connection?.Address);
        var transport = connection?.Kind switch
        {
            Core.Hypervisor.HypervisorKind.XenServer => "http import",
            Core.Hypervisor.HypervisorKind.VSphere => "nbd",
            Core.Hypervisor.HypervisorKind.HyperV => Backdafuckup.HyperV.HyperVArtifactKinds.Transport,
            Core.Hypervisor.HypervisorKind.Kubernetes => "volume import",
            Core.Hypervisor.HypervisorKind.Computers => "agent",
            _ => "restore",
        };
        var route = new DataPathRoute();
        if (bucket is not null)
        {
            route.Data(bucket, repository, "s3", DataPathMeasure.Read);
        }

        return route.Data(repository, DataPathNode.Server, holder is null ? "local" : "repository lane", DataPathMeasure.Read)
            .Data(DataPathNode.Server, target, transport, DataPathMeasure.Stored);
    }

    /// <summary>Catalogued repositories as nodes, with their buckets and the proxies that hold them (null: this server).</summary>
    public static async Task<Dictionary<Guid, (DataPathNode Repository, DataPathNode? Bucket, DataPathNode? Holder)>> RepositoriesAsync(
        IDbContextFactory<AppDbContext> dbFactory, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var repositories = await db.Repositories.AsNoTracking().Where(r => ids.Contains(r.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var proxyIds = repositories.Where(r => r.HostProxyId is not null).Select(r => r.HostProxyId!.Value).Distinct().ToList();
        var names = await db.Proxies.AsNoTracking().Where(p => proxyIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.Name, cancellationToken).ConfigureAwait(false);
        var result = new Dictionary<Guid, (DataPathNode, DataPathNode?, DataPathNode?)>();
        foreach (var id in ids.Distinct())
        {
            if (repositories.FirstOrDefault(r => r.Id == id) is not { } entity)
            {
                result[id] = (DataPathNode.Repository(id, "repository", null, null), null, null);
                continue;
            }

            var holderName = entity.HostProxyId is { } h ? names.GetValueOrDefault(h) ?? "a proxy" : null;
            var (node, bucket) = DataPathNode.For(entity, holderName);
            result[id] = (node, bucket, entity.HostProxyId is { } holder ? DataPathNode.Proxy(holder, holderName!) : null);
        }

        return result;
    }
}

/// <summary>A session's path in one line, for the sessions list.</summary>
public static class DataPathSummary
{
    /// <summary>
    /// The main data route: from the first source along the data edges that carried the most, its names joined; Ø of its
    /// first hop (what the session takes from its source; later hops carry less after deduplication and compression); the
    /// bottleneck's reason.
    /// </summary>
    public static DataPathSummaryDto? Of(DataPathDto? path)
    {
        if (path is null || path.Nodes.Count == 0)
        {
            return null;
        }

        var data = path.Edges.Where(e => e.Kind == DataPathEdgeKinds.Data).ToList();
        var start = path.Nodes.FirstOrDefault(n => n.Kind == DataPathNodeKinds.Source)
                    ?? path.Nodes.FirstOrDefault(n => data.Any(e => e.From == n.Id) && data.All(e => e.To != n.Id))
                    ?? path.Nodes[0];
        var names = new List<string> { start.Name };
        var visited = new HashSet<string>(StringComparer.Ordinal) { start.Id };
        DataPathEdgeDto? first = null;
        var current = start.Id;
        while (data.Where(e => e.From == current && !visited.Contains(e.To)).OrderByDescending(e => e.Bytes).FirstOrDefault() is { } next && names.Count < 6)
        {
            first ??= next;
            current = next.To;
            visited.Add(current);
            names.Add(path.Nodes.FirstOrDefault(n => n.Id == current)?.Name ?? current);
        }

        return new DataPathSummaryDto(
            string.Join(" › ", names),
            path.Recording && first is { AverageBytesPerSecond: > 0 } from ? from.AverageBytesPerSecond : null,
            path.BottleneckReason);
    }
}

/// <summary>Whether sessions record their path's numbers (a server setting, on by default).</summary>
public sealed class DataPathSettings(IDbContextFactory<AppDbContext> dbFactory)
{
    public const string RecordingKey = "dataPath.recording";

    private volatile Holder? _cached;

    public async Task<bool> RecordingAsync(CancellationToken cancellationToken)
    {
        if (_cached is { } cached)
        {
            return cached.Value;
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var stored = await db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == RecordingKey, cancellationToken).ConfigureAwait(false);
        var value = stored is null || !string.Equals(stored.Value, "off", StringComparison.OrdinalIgnoreCase);
        _cached = new Holder(value);
        return value;
    }

    public async Task SetRecordingAsync(bool recording, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var stored = await db.Settings.FirstOrDefaultAsync(s => s.Key == RecordingKey, cancellationToken).ConfigureAwait(false);
        if (stored is null)
        {
            db.Settings.Add(new AppSetting { Key = RecordingKey, Value = recording ? "on" : "off" });
        }
        else
        {
            stored.Value = recording ? "on" : "off";
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        _cached = new Holder(recording);
    }

    private sealed record Holder(bool Value);
}

/// <summary>
/// The recorders of the running sessions (spec 2026-11-27-1346). One timer for all: every tick reads their flows, pushes a
/// changed path to the session's live group, and every second tick writes it to the session row; the end of a session
/// writes it once more. The recording's own cost is exported as metrics.
/// </summary>
public sealed class DataPaths : IDisposable
{
    private readonly ConcurrentDictionary<Guid, DataPathRecorder> _recorders = new();
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ILiveNotifier _notifier;
    private readonly DataPathSettings _settings;
    private readonly DataPathInterfaces _interfaces;
    private readonly TimeProvider _time;
    private readonly ILogger<DataPaths> _logger;
    private readonly TimeSpan _interval;
    private readonly SemaphoreSlim _tickGate = new(1, 1);
    private readonly Histogram<double> _tickSeconds;
    private readonly Counter<long> _pushes;
    private readonly object _timerLock = new();
    private ITimer? _timer;
    private long _ticks;

    public DataPaths(
        IDbContextFactory<AppDbContext> dbFactory, ILiveNotifier notifier, DataPathSettings settings, DataPathInterfaces interfaces, IOptions<EngineOptions> options,
        TimeProvider time, IMeterFactory meterFactory, ILogger<DataPaths> logger)
    {
        _dbFactory = dbFactory;
        _notifier = notifier;
        _settings = settings;
        _interfaces = interfaces;
        _time = time;
        _logger = logger;
        _interval = options.Value.DataPathTick > TimeSpan.Zero ? options.Value.DataPathTick : TimeSpan.FromSeconds(30);
        var meter = meterFactory.Create(Telemetry.BackupMetrics.MeterName);
        meter.CreateObservableGauge("bdfu_data_path_recorders", () => _recorders.Count, description: "Sessions whose data path is being recorded now.");
        _tickSeconds = meter.CreateHistogram(
            "bdfu_data_path_tick_seconds", "s", "Time one update of all recorded data paths took (read the flows, compute, push, write).", tags: null,
            advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.0005, 0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1] });
        _pushes = meter.CreateCounter<long>("bdfu_data_path_pushes_total", description: "Data path updates sent to the console.");
    }

    /// <summary>The recorder of a running session, or <see cref="DataPathRecorder.None"/>.</summary>
    public DataPathRecorder Get(Guid sessionId) => _recorders.TryGetValue(sessionId, out var recorder) ? recorder : DataPathRecorder.None;

    /// <summary>A session starts: its recorder, recording numbers unless the setting is off.</summary>
    public async Task<DataPathRecorder> StartAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        var recording = await _settings.RecordingAsync(cancellationToken).ConfigureAwait(false);
        var recorder = _recorders.GetOrAdd(sessionId, id => new DataPathRecorder(id, recording, _time) { Backing = _interfaces.BackingOf, Hosts = _interfaces.Remember });
        if (recording)
        {
            lock (_timerLock)
            {
                _timer ??= _time.CreateTimer(_ => _ = TickAsync(), null, _interval, _interval);
            }
        }

        return recorder;
    }

    /// <summary>A session ended: the last numbers are written with it and pushed, and its recorder goes.</summary>
    public async Task CompleteAsync(Guid sessionId)
    {
        if (!_recorders.TryRemove(sessionId, out var recorder) || !recorder.HasPath)
        {
            return;
        }

        try
        {
            await ResolveAsync(recorder).ConfigureAwait(false);
            var (path, _) = recorder.Tick(_time.GetUtcNow());
            await WriteAsync(sessionId, path).ConfigureAwait(false);
            await _notifier.DataPathUpdatedAsync(sessionId, path).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or Npgsql.NpgsqlException or TimeoutException)
        {
            _logger.LogWarning(ex, "Data path of session {Session} not written", sessionId);
        }
    }

    /// <summary>One update of all recorders (the timer's work; tests call it directly).</summary>
    public async Task TickAsync()
    {
        if (!await _tickGate.WaitAsync(0).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            var watch = Stopwatch.StartNew();
            var write = Interlocked.Increment(ref _ticks) % 2 == 0;
            var now = _time.GetUtcNow();
            foreach (var (sessionId, recorder) in _recorders)
            {
                if (!recorder.Recording && !recorder.HasPath)
                {
                    continue;
                }

                try
                {
                    await ResolveAsync(recorder).ConfigureAwait(false);
                    var (path, changed) = recorder.Tick(now);
                    if (!changed || path.Nodes.Count == 0)
                    {
                        continue;
                    }

                    await _notifier.DataPathUpdatedAsync(sessionId, path).ConfigureAwait(false);
                    _pushes.Add(1);
                    if (write)
                    {
                        await WriteAsync(sessionId, path).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or Npgsql.NpgsqlException or TimeoutException)
                {
                    _logger.LogDebug(ex, "Data path of session {Session} not updated", sessionId);
                }
            }

            _tickSeconds.Record(watch.Elapsed.TotalSeconds);
        }
        finally
        {
            _tickGate.Release();
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _tickGate.Dispose();
    }

    /// <summary>The interfaces of new hops (recording only: switched off, nothing is looked up).</summary>
    private async Task ResolveAsync(DataPathRecorder recorder)
    {
        if (!recorder.Recording)
        {
            return;
        }

        foreach (var leg in recorder.Unresolved())
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                var (from, to) = await _interfaces.ForAsync(leg, timeout.Token).ConfigureAwait(false);
                recorder.SetInterfaces(leg.Id, from, to);
            }
            catch (OperationCanceledException)
            {
                recorder.SetInterfaces(leg.Id, null, null);
            }
        }
    }

    private async Task WriteAsync(Guid sessionId, DataPathDto path)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
        await db.Sessions.Where(s => s.Id == sessionId).ExecuteUpdateAsync(s => s.SetProperty(x => x.DataPath, path), CancellationToken.None).ConfigureAwait(false);
    }
}
