using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;

namespace Backdafuckup.Server.ScaleOut;

/// <summary>
/// The size and free space of an extent, and which volume it is on: a directory of this server is asked through its
/// drive; an extent on a backup proxy (spec 2026-11-24-1246) as the proxy reports it, and it is offline while the proxy
/// is not connected or its repository disk has a problem.
/// </summary>
public sealed class ExtentSpace(IVolumeSpace volumes, RepositoryManager repositories, Proxies.ProxyAgents? proxies = null)
{
    /// <summary>Total and free bytes now (for a proxy's extent as it last reported them); null when it cannot be reached.</summary>
    public (long Total, long Free)? Probe(BackupRepositoryEntity extent)
    {
        ArgumentNullException.ThrowIfNull(extent);
        if (extent.HostProxyId is not { } proxyId)
        {
            return volumes.Probe(extent.Path);
        }

        if (!repositories.ProxyConnected(proxyId) || repositories.ProxyDiskProblem(proxyId, extent.Path) is not null)
        {
            return null;
        }

        return repositories.TryGetOpen(extent.Id)?.GetStorageStats() is { TotalBytes: > 0 } open ? (open.TotalBytes, open.FreeBytes)
            : extent.TotalBytes is > 0 ? (extent.TotalBytes.Value, extent.FreeBytes ?? 0)
            : null;
    }

    /// <summary>Like <see cref="Probe"/>, asking a proxy's repository now (the balancer keeps the catalog's figures current with it).</summary>
    public async Task<(long Total, long Free)?> ProbeNowAsync(BackupRepositoryEntity extent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(extent);
        // In maintenance it is not opened (its last figures stand); a proxy that is away has none.
        if (extent.HostProxyId is null || extent.Maintenance || !repositories.ProxyConnected(extent.HostProxyId.Value))
        {
            return Probe(extent);
        }

        try
        {
            var stats = await (await repositories.GetAsync(extent.Id, cancellationToken).ConfigureAwait(false)).GetStorageStatsAsync(cancellationToken).ConfigureAwait(false);
            return stats.TotalBytes > 0 && repositories.ProxyDiskProblem(extent.HostProxyId.Value, extent.Path) is null ? (stats.TotalBytes, stats.FreeBytes) : null;
        }
        catch (Exception ex) when (ex is IOException or RepositoryUnavailableException or InvalidOperationException or KeyNotFoundException)
        {
            return null;
        }
    }

    /// <summary>The volume an extent at <paramref name="path"/> is on (on a proxy: its repository disk, or its drive or root), to refuse two on one.</summary>
    public string? VolumeOf(Guid? hostProxyId, string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (hostProxyId is not { } proxyId)
        {
            return volumes.VolumeOf(path);
        }

        var disk = proxies?.RepositoryDiskOf(proxyId, path);
        var root = disk ?? (path.Length >= 2 && path[1] == ':' ? path[..2].ToUpperInvariant() + "\\" : "/");
        return $"proxy {proxyId}: {root}";
    }

    /// <summary>Whether two paths on one proxy are the same or one lies in the other (a Windows path ignores case).</summary>
    public static bool ProxyPathsOverlap(string a, string b)
    {
        static string Normal(string p) => p.Replace('\\', '/').TrimEnd('/') + "/";
        var windows = a.Length >= 2 && a[1] == ':' || b.Length >= 2 && b[1] == ':';
        var comparison = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var (x, y) = (Normal(a), Normal(b));
        return x.StartsWith(y, comparison) || y.StartsWith(x, comparison);
    }
}
