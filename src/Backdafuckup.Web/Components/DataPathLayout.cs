using System.Globalization;
using Backdafuckup.Contracts;
using Backdafuckup.Web.Services;

namespace Backdafuckup.Web.Components;

/// <summary>
/// The data path of a session laid out for the console (spec 2026-11-27-1346): its routes as chains from the sources, the
/// column of each node (its stage), the network band of each node, and the texts of the tooltips.
/// </summary>
public sealed class DataPathLayout
{
    private readonly Dictionary<string, DataPathNodeDto> _nodes;
    private readonly List<DataPathEdgeDto> _data;

    public DataPathLayout(DataPathDto path)
    {
        ArgumentNullException.ThrowIfNull(path);
        Path = path;
        _nodes = path.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        _data = path.Edges.Where(e => e.Kind == DataPathEdgeKinds.Data && _nodes.ContainsKey(e.From) && _nodes.ContainsKey(e.To)).ToList();
        Metadata = path.Edges.Where(e => e.Kind == DataPathEdgeKinds.Metadata && _nodes.ContainsKey(e.From) && _nodes.ContainsKey(e.To)).ToList();
        Chains = BuildChains();
        Columns = BuildColumns();
    }

    public DataPathDto Path { get; }

    /// <summary>Each route from a source to its end: alternating nodes and the edges between them.</summary>
    public IReadOnlyList<Chain> Chains { get; }

    /// <summary>The stage column of each node: the longest route from a source to it.</summary>
    public IReadOnlyDictionary<string, int> Columns { get; }

    public IReadOnlyList<DataPathEdgeDto> Metadata { get; }

    public IReadOnlyList<DataPathEdgeDto> DataEdges => _data;

    public DataPathNodeDto Node(string id) => _nodes[id];

    public bool IsBottleneck(string id) => string.Equals(Path.Bottleneck, id, StringComparison.Ordinal);

    /// <summary>Nodes that only exchange metadata (the server when no data passes it).</summary>
    public IReadOnlyList<DataPathNodeDto> MetadataOnly =>
        [.. Path.Nodes.Where(n => !_data.Any(e => e.From == n.Id || e.To == n.Id) && Metadata.Any(e => e.From == n.Id || e.To == n.Id))];

    /// <summary>
    /// The network band of a node: the subnet of the interface its data leaves (or arrives) by, else that of its metadata (the
    /// server, reached by a proxy's control connection); null: not resolved, or a hop on one machine.
    /// </summary>
    public string? Band(string nodeId) =>
        _data.Where(e => e.From == nodeId).Select(e => e.FromInterface?.Subnet).FirstOrDefault(s => s is not null)
        ?? _data.Where(e => e.To == nodeId).Select(e => e.ToInterface?.Subnet).FirstOrDefault(s => s is not null)
        ?? Metadata.Where(e => e.To == nodeId).Select(e => e.ToInterface?.Subnet).FirstOrDefault(s => s is not null)
        ?? Metadata.Where(e => e.From == nodeId).Select(e => e.FromInterface?.Subnet).FirstOrDefault(s => s is not null);

    /// <summary>The column of a node: its stage, or for one that only exchanges metadata, that of the first machine it talks to.</summary>
    public int ColumnOf(string nodeId) =>
        Columns.TryGetValue(nodeId, out var column)
            ? column
            : Metadata.Where(e => e.To == nodeId || e.From == nodeId).Select(e => e.To == nodeId ? e.From : e.To).Where(Columns.ContainsKey).Select(id => Columns[id])
                .DefaultIfEmpty(0).Min();

    /// <summary>The bands in order of the routes, each with the interfaces in it and their fastest link speed.</summary>
    public IReadOnlyList<(string Subnet, IReadOnlyList<string> Interfaces, long? Speed)> Bands()
    {
        var bands = new List<(string, IReadOnlyList<string>, long?)>();
        var edges = _data.Concat(Metadata).ToList();
        foreach (var subnet in Chains.SelectMany(c => c.Nodes).Concat(MetadataOnly).Select(n => Band(n.Id)).OfType<string>().Distinct(StringComparer.Ordinal))
        {
            var interfaces = edges.SelectMany(e => new[] { e.FromInterface, e.ToInterface }).OfType<DataPathInterfaceDto>().Where(i => i.Subnet == subnet).ToList();
            bands.Add((subnet, interfaces.Select(i => i.Name).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).ToList(), interfaces.Max(i => i.SpeedBitsPerSecond)));
        }

        return bands;
    }

    /// <summary>"Ø 94 MB/s" (or the transport alone when not recorded).</summary>
    public string RateLabel(DataPathEdgeDto edge) => Path.Recording && edge.AverageBytesPerSecond > 0 ? $"Ø {Fmt.Rate(edge.AverageBytesPerSecond)}" : "–";

    /// <summary>The second line of an edge: transport and link speed.</summary>
    public static string TransportLabel(DataPathEdgeDto edge) =>
        Speed(edge) is { } speed ? $"{edge.Transport} · {LinkSpeed(speed)}" : edge.Transport;

    /// <summary>Seconds per animation cycle of an edge's dashes: faster for more throughput (0.4–1.6 s).</summary>
    public static string FlowSeconds(DataPathEdgeDto edge) =>
        Math.Clamp(1.6 - (0.45 * Math.Log10(Math.Max(1, edge.AverageBytesPerSecond / 1_000_000.0))), 0.4, 1.6).ToString("0.00", CultureInfo.InvariantCulture);

    public static long? Speed(DataPathEdgeDto edge) =>
        new[] { edge.FromInterface?.SpeedBitsPerSecond, edge.ToInterface?.SpeedBitsPerSecond }.Where(s => s is > 0).Min();

    public static string LinkSpeed(long bits) => bits switch
    {
        >= 1_000_000_000 when bits % 1_000_000_000 == 0 => $"{bits / 1_000_000_000} GbE",
        >= 1_000_000_000 => $"{bits / 1e9:0.#} Gbit/s",
        _ => $"{bits / 1_000_000} Mbit/s",
    };

    /// <summary>The rows of an edge's tooltip and table.</summary>
    public IReadOnlyList<(string Label, string Value)> Details(DataPathEdgeDto edge)
    {
        var rows = new List<(string, string)> { ("Transport", edge.Transport) };
        if (edge.FromInterface is { } from)
        {
            rows.Add(($"On {Node(edge.From).Name}", Interface(from)));
        }

        if (edge.ToInterface is { } to)
        {
            rows.Add(($"On {Node(edge.To).Name}", Interface(to)));
        }

        if (Path.Recording)
        {
            rows.Add(("Ø since start", edge.AverageBytesPerSecond > 0 ? Fmt.Rate(edge.AverageBytesPerSecond) : "–"));
            rows.Add(("Ø last 15 min", edge.RecentBytesPerSecond is { } recent ? Fmt.Rate(recent) : "–"));
            rows.Add(("Moved", Fmt.Bytes(edge.Bytes)));
            if (edge.Busy is { } busy)
            {
                rows.Add(("Busy", Fmt.Percent(busy)));
            }

            if (edge.LinkUse is { } use)
            {
                rows.Add(("Link use", Fmt.Percent(use)));
            }
        }

        return rows;
    }

    public IReadOnlyList<(string Label, string Value)> Details(DataPathNodeDto node)
    {
        var rows = new List<(string, string)>();
        if (node.Detail is { } detail)
        {
            rows.Add(("Where", detail));
        }

        if (node.Roles.Count > 0)
        {
            rows.Add(("Does", string.Join(", ", node.Roles)));
        }

        if (Path.Recording && node.Busy is { } busy)
        {
            rows.Add(("Busy", Fmt.Percent(busy)));
        }

        var edges = _data.Concat(Metadata).ToList();
        var interfaces = edges.Where(e => e.From == node.Id).Select(e => e.FromInterface).Concat(edges.Where(e => e.To == node.Id).Select(e => e.ToInterface))
            .OfType<DataPathInterfaceDto>().DistinctBy(i => (i.Name, i.Address)).ToList();
        foreach (var nic in interfaces)
        {
            rows.Add(("Interface", Interface(nic)));
        }

        return rows;
    }

    private static string Interface(DataPathInterfaceDto nic) =>
        string.Join(" · ", new[] { nic.Name, nic.Address, nic.SpeedBitsPerSecond is { } s ? LinkSpeed(s) : null }.Where(t => !string.IsNullOrEmpty(t)));

    private List<Chain> BuildChains()
    {
        var starts = Path.Nodes.Where(n => _data.Any(e => e.From == n.Id) && !_data.Any(e => e.To == n.Id)).ToList();
        var chains = new List<Chain>();
        void Walk(List<DataPathNodeDto> nodes, List<DataPathEdgeDto> edges)
        {
            var last = nodes[^1];
            var next = _data.Where(e => e.From == last.Id && nodes.All(n => n.Id != e.To)).ToList();
            if (next.Count == 0 || chains.Count >= 8)
            {
                if (chains.Count < 8)
                {
                    chains.Add(new Chain(nodes, edges));
                }

                return;
            }

            foreach (var edge in next)
            {
                Walk([.. nodes, _nodes[edge.To]], [.. edges, edge]);
            }
        }

        foreach (var start in starts)
        {
            Walk([start], []);
        }

        return chains;
    }

    private Dictionary<string, int> BuildColumns()
    {
        var columns = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var chain in Chains)
        {
            for (var i = 0; i < chain.Nodes.Count; i++)
            {
                columns[chain.Nodes[i].Id] = Math.Max(columns.GetValueOrDefault(chain.Nodes[i].Id), i);
            }
        }

        return columns;
    }

    /// <summary>A route: <see cref="Nodes"/> joined by <see cref="Edges"/> (one fewer).</summary>
    public sealed record Chain(IReadOnlyList<DataPathNodeDto> Nodes, IReadOnlyList<DataPathEdgeDto> Edges);
}
