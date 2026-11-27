namespace Backdafuckup.Contracts;

/// <summary>
/// The way a session's data and metadata take (spec 2026-11-27-1346): the machines and stores it involves and the hops
/// between them, each with the bytes it carried and its average throughput. Kept with the session; live while it runs.
/// </summary>
public sealed record DataPathDto
{
    public const int CurrentVersion = 1;

    public int Version { get; init; } = CurrentVersion;

    /// <summary>False when the recording is switched off: the path without numbers.</summary>
    public bool Recording { get; init; } = true;

    public DateTimeOffset? StartedUtc { get; init; }

    public DateTimeOffset UpdatedUtc { get; init; }

    /// <summary>Length of the buckets of <see cref="DataPathEdgeDto.Buckets"/> (15 minutes).</summary>
    public int BucketSeconds { get; init; } = 900;

    public List<DataPathNodeDto> Nodes { get; init; } = [];

    public List<DataPathEdgeDto> Edges { get; init; } = [];

    /// <summary>The id of the edge or node that limits the session, or null (balanced, or not known).</summary>
    public string? Bottleneck { get; init; }

    public string? BottleneckReason { get; init; }
}

public static class DataPathNodeKinds
{
    /// <summary>Where the data comes from: a hypervisor's storage, a Kubernetes cluster, a computer.</summary>
    public const string Source = "Source";

    public const string Proxy = "Proxy";

    public const string Server = "Server";

    public const string Repository = "Repository";

    /// <summary>The bucket of a repository on S3-compatible object storage.</summary>
    public const string Bucket = "Bucket";

    public const string Drive = "Drive";

    /// <summary>Where a restore writes: a hypervisor's host or storage.</summary>
    public const string Target = "Target";

    /// <summary>The iSCSI LUN under a proxy's repository disk (a NAS or array target).</summary>
    public const string Lun = "Lun";
}

/// <param name="Id">Stable within a session: <c>proxy:&lt;id&gt;</c>, <c>repository:&lt;id&gt;</c>, <c>server</c>, …</param>
/// <param name="Detail">A second line: the datastore, the volume, "holds lab1".</param>
public sealed record DataPathNodeDto(string Id, string Kind, string Name, string? Detail = null)
{
    /// <summary>Share of time the stage that runs here was busy (0..1), when measured.</summary>
    public double? Busy { get; init; }

    /// <summary>What happens here: "read", "process", "store", "upload", "write", "metadata".</summary>
    public List<string> Roles { get; init; } = [];
}

public static class DataPathEdgeKinds
{
    public const string Data = "Data";

    /// <summary>Indexes, manifests, plans and status: to and from the server, not measured.</summary>
    public const string Metadata = "Metadata";
}

/// <param name="Transport">How the bytes go: hotadd, nbd, http-export, agent, repository lane, data port, local, s3, tape, …</param>
public sealed record DataPathEdgeDto(string Id, string From, string To, string Kind, string Transport)
{
    public long Bytes { get; init; }

    /// <summary>Seconds during which data went over the edge (its flows ran).</summary>
    public double ActiveSeconds { get; init; }

    /// <summary><see cref="Bytes"/> / <see cref="ActiveSeconds"/>: Ø since the edge started to carry data.</summary>
    public double AverageBytesPerSecond { get; init; }

    /// <summary>Ø of the last 15 minutes (null before data or when not recorded).</summary>
    public double? RecentBytesPerSecond { get; init; }

    /// <summary>Bytes per <see cref="DataPathDto.BucketSeconds"/> since the session started.</summary>
    public List<long> Buckets { get; init; } = [];

    /// <summary>Bytes went over it in the last update (the console animates these).</summary>
    public bool Active { get; init; }

    /// <summary>
    /// Share of time the stage this hop serves was busy (0..1), as the pipeline measures it: the source for a read, the
    /// target for the hop into a repository, drive or restore target.
    /// </summary>
    public double? Busy { get; init; }

    public DataPathInterfaceDto? FromInterface { get; init; }

    public DataPathInterfaceDto? ToInterface { get; init; }

    /// <summary>Ø rate / the slower known link speed (0..1), when both are known.</summary>
    public double? LinkUse { get; init; }
}

/// <param name="Subnet">CIDR, e.g. 10.0.0.0/24: the network band the interface is in.</param>
/// <param name="Name">The interface's name; empty for a machine this server does not manage (an array's portal, a NAS, a
/// hypervisor host), whose address is known and whose subnet is one of the known interfaces'.</param>
public sealed record DataPathInterfaceDto(string Name, string? Address, string? Subnet, long? SpeedBitsPerSecond);

/// <summary>Whether sessions record the numbers of their data path (a server setting).</summary>
public sealed record DataPathSettingsDto(bool Recording);

/// <summary>A session's path in one line for the sessions list.</summary>
/// <param name="Chain">The nodes of the main data route: "esx-02 › proxy-a › lab1".</param>
/// <param name="BytesPerSecond">Ø of the first hop: what the session takes from its source.</param>
/// <param name="Bottleneck">"proxy-a → proxy-b, 92 % busy", or null.</param>
public sealed record DataPathSummaryDto(string Chain, double? BytesPerSecond, string? Bottleneck);
