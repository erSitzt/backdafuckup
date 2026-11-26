using Backdafuckup.Core.Proxies;
using Backdafuckup.Core.Repository;
using Backdafuckup.Server.Proxies;
using Backdafuckup.Storage.Remote;

namespace Backdafuckup.Server.Copy;

/// <summary>Where a copy between two repositories runs.</summary>
public enum CopyRoute
{
    /// <summary>The server reads from the source and writes into the target (each local, or through its proxy).</summary>
    Server,

    /// <summary>The proxy that holds both repositories copies on its machine.</summary>
    Proxy,
}

/// <summary>How an object is copied, and why that way (for the session log).</summary>
/// <param name="Reason">Completes "… go …": "on proxy proxy01, which holds both: …".</param>
public sealed record CopyPath(CopyRoute Route, string Reason)
{
    /// <summary>The <c>path</c> label of the copy metrics.</summary>
    public string Label => Route switch
    {
        CopyRoute.Proxy => "proxy",
        _ => "server",
    };
}

/// <summary>
/// Chooses the data path of a copy between two repositories (backup copy jobs, moves between extents; spec
/// 2026-11-26-1108) and runs it: on the proxy when it holds both and its agent can, otherwise through this server.
/// </summary>
public sealed class CopyPaths(ProxyAgents agents)
{
    public CopyPath Choose(IRepositoryTransfer source, IRepositoryTransfer target)
    {
        if (source is RemoteRepository { HostProxyId: { } from } && target is RemoteRepository { HostProxyId: { } to } remoteTarget && from == to)
        {
            var proxy = agents.Connected().FirstOrDefault(p => p.Id == from);
            if (proxy is null)
            {
                return new CopyPath(CopyRoute.Server, $"through this server: {remoteTarget.HostName}, which holds both, is not connected");
            }

            return proxy.Capabilities.Contains(ProxyCapabilities.CopyLocal, StringComparer.Ordinal)
                ? new CopyPath(CopyRoute.Proxy, $"on {remoteTarget.HostName}, which holds both: the data does not pass this server")
                : new CopyPath(CopyRoute.Server, $"through this server: the agent of {remoteTarget.HostName} cannot copy between its repositories yet (it can after its next update)");
        }

        return new CopyPath(CopyRoute.Server, "through this server");
    }

    /// <param name="mark">The copy job's mark for the manifest; null: it stays as it is (a move keeps the restore point).</param>
    public Task<CopyOutcome> CopyRestorePointAsync(
        CopyPath path, IRepositoryTransfer source, Guid sourceId, IRepositoryTransfer target, Guid targetId, CopyMark? mark, TransferThrottle? throttle, Action<long>? copied,
        string what, string sourceName, CancellationToken cancellationToken, Action<long>? planned = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.Route == CopyRoute.Proxy
            ? ((RemoteRepository)target).CopyHereAsync(
                (RemoteRepository)source, CopyObjectKind.RestorePoint, sourceId, targetId, mark, throttle?.MegabytesPerSecond, copied, planned, what, sourceName, cancellationToken)
            : RepositoryCopier.CopyRestorePointAsync(source, sourceId, target, targetId, mark is null ? null : mark.Apply, throttle, copied, what, sourceName, cancellationToken, planned);
    }

    /// <param name="mark">Non-null: a copy job's copy, which belongs to no backup job; null: a move.</param>
    public Task<CopyOutcome> CopySqlBackupAsync(
        CopyPath path, IRepositoryTransfer source, Guid sourceId, IRepositoryTransfer target, Guid targetId, CopyMark? mark, TransferThrottle? throttle, Action<long>? copied,
        string what, string sourceName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.Route == CopyRoute.Proxy
            ? ((RemoteRepository)target).CopyHereAsync(
                (RemoteRepository)source, CopyObjectKind.SqlBackup, sourceId, targetId, mark, throttle?.MegabytesPerSecond, copied, null, what, sourceName, cancellationToken)
            : RepositoryCopier.CopySqlBackupAsync(source, sourceId, target, targetId, mark is null ? null : CopyMark.ApplySql, throttle, copied, what, sourceName, cancellationToken);
    }
}
