using System.Collections.Concurrent;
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

    /// <summary>The source's proxy pushes the chunks straight into the target's proxy, through its data port; the server commits.</summary>
    ProxyToProxy,
}

/// <summary>How an object is copied, and why that way (for the session log).</summary>
/// <param name="Reason">Completes "… go …": "on proxy proxy01, which holds both: …".</param>
/// <param name="From">The source's proxy (proxy to proxy).</param>
/// <param name="To">The target's proxy (proxy to proxy).</param>
public sealed record CopyPath(CopyRoute Route, string Reason, Guid? From = null, Guid? To = null)
{
    /// <summary>The <c>path</c> label of the copy metrics.</summary>
    public string Label => Route switch
    {
        CopyRoute.Proxy => "proxy",
        CopyRoute.ProxyToProxy => "proxy-to-proxy",
        _ => "server",
    };
}

/// <summary>
/// Chooses the data path of a copy between two repositories (backup copy jobs, moves between extents; spec
/// 2026-11-26-1108) and runs it: on the proxy when it holds both and its agent can; from proxy to proxy when each holds
/// one and the target's data port is open; otherwise through this server. A pair of proxies whose push failed is
/// remembered for an hour, and its copies go through this server meanwhile.
/// </summary>
public sealed class CopyPaths(ProxyAgents agents, ProxyMovers movers, TimeProvider time)
{
    /// <summary>How long a failed push between two proxies is remembered.</summary>
    public static readonly TimeSpan Remember = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<(Guid From, Guid To), DateTimeOffset> _failed = new();

    public CopyPath Choose(IRepositoryTransfer source, IRepositoryTransfer target)
    {
        if (source is not RemoteRepository { HostProxyId: { } from } remoteSource || target is not RemoteRepository { HostProxyId: { } to } remoteTarget)
        {
            return new CopyPath(CopyRoute.Server, "through this server");
        }

        var connected = agents.Connected();
        var holder = connected.FirstOrDefault(p => p.Id == to);
        if (from == to)
        {
            if (holder is null)
            {
                return new CopyPath(CopyRoute.Server, $"through this server: {remoteTarget.HostName}, which holds both, is not connected");
            }

            return Can(holder, ProxyCapabilities.CopyLocal)
                ? new CopyPath(CopyRoute.Proxy, $"on {remoteTarget.HostName}, which holds both: the data does not pass this server")
                : new CopyPath(CopyRoute.Server, $"through this server: the agent of {remoteTarget.HostName} cannot copy between its repositories yet (it can after its next update)");
        }

        var sender = connected.FirstOrDefault(p => p.Id == from);
        if (sender is null || holder is null)
        {
            return new CopyPath(CopyRoute.Server, "through this server");
        }

        if (!Can(sender, ProxyCapabilities.CopyPush))
        {
            return new CopyPath(CopyRoute.Server, $"through this server: the agent of {remoteSource.HostName} cannot send copies to another proxy yet (it can after its next update)");
        }

        if (!Can(holder, ProxyCapabilities.CopyPush))
        {
            return new CopyPath(CopyRoute.Server, $"through this server: the agent of {remoteTarget.HostName} cannot take copies from another proxy yet (it can after its next update)");
        }

        if (FailedUntil(from, to) is { } until)
        {
            return new CopyPath(
                CopyRoute.Server, $"through this server: {remoteSource.HostName} could not reach {remoteTarget.HostName} directly at its last try (tried again after {until.ToLocalTime():t})");
        }

        if (movers.Refusal(from, to) is { } why)
        {
            return new CopyPath(CopyRoute.Server, $"through this server: {why}");
        }

        return new CopyPath(
            CopyRoute.ProxyToProxy, $"from {remoteSource.HostName} straight to {remoteTarget.HostName}, through its data port: the data does not pass this server", from, to);
    }

    /// <param name="mark">The copy job's mark for the manifest; null: it stays as it is (a move keeps the restore point).</param>
    /// <param name="warn">Where a failed push is reported (the session log).</param>
    public Task<CopyOutcome> CopyRestorePointAsync(
        CopyPath path, IRepositoryTransfer source, Guid sourceId, IRepositoryTransfer target, Guid targetId, CopyMark? mark, TransferThrottle? throttle, Action<long>? copied,
        string what, string sourceName, CancellationToken cancellationToken, Action<long>? planned = null, Action<string>? warn = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.Route switch
        {
            CopyRoute.Proxy => ((RemoteRepository)target).CopyHereAsync(
                (RemoteRepository)source, CopyObjectKind.RestorePoint, sourceId, targetId, mark, throttle?.MegabytesPerSecond, copied, planned, what, sourceName, cancellationToken),
            _ => RepositoryCopier.CopyRestorePointAsync(
                source, sourceId, target, targetId, mark is null ? null : mark.Apply, throttle, copied, what, sourceName, cancellationToken, planned,
                Push(path, source, target, throttle, copied, planned, what, sourceName, warn)),
        };
    }

    /// <param name="mark">Non-null: a copy job's copy, which belongs to no backup job; null: a move.</param>
    public Task<CopyOutcome> CopySqlBackupAsync(
        CopyPath path, IRepositoryTransfer source, Guid sourceId, IRepositoryTransfer target, Guid targetId, CopyMark? mark, TransferThrottle? throttle, Action<long>? copied,
        string what, string sourceName, CancellationToken cancellationToken, Action<string>? warn = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.Route switch
        {
            CopyRoute.Proxy => ((RemoteRepository)target).CopyHereAsync(
                (RemoteRepository)source, CopyObjectKind.SqlBackup, sourceId, targetId, mark, throttle?.MegabytesPerSecond, copied, null, what, sourceName, cancellationToken),
            _ => RepositoryCopier.CopySqlBackupAsync(
                source, sourceId, target, targetId, mark is null ? null : CopyMark.ApplySql, throttle, copied, what, sourceName, cancellationToken, null,
                Push(path, source, target, throttle, copied, null, what, sourceName, warn)),
        };
    }

    private static bool Can(ProxyInfo proxy, string capability) => proxy.Capabilities.Contains(capability, StringComparer.Ordinal);

    private DateTimeOffset? FailedUntil(Guid from, Guid to)
    {
        if (_failed.TryGetValue((from, to), out var until))
        {
            if (until > time.GetUtcNow())
            {
                return until;
            }

            _failed.TryRemove(KeyValuePair.Create((from, to), until));
        }

        return null;
    }

    /// <summary>
    /// Proxy to proxy: the source's proxy attaches to the import on the target's proxy and pushes the missing chunks.
    /// When it cannot reach it, or the push breaks, the chunks still missing go through this server, and the pair is
    /// remembered. Null for the other paths.
    /// </summary>
    private RepositoryCopier.ChunkPush? Push(
        CopyPath path, IRepositoryTransfer source, IRepositoryTransfer target, TransferThrottle? throttle, Action<long>? copied, Action<long>? planned, string what, string sourceName,
        Action<string>? warn)
    {
        if (path is not { Route: CopyRoute.ProxyToProxy, From: { } from, To: { } to })
        {
            return null;
        }

        var remoteSource = (RemoteRepository)source;
        var remoteTarget = (RemoteRepository)target;
        return async (import, missing, fallback, cancellationToken) =>
        {
            var writer = (IProxyHostedWriter)import;
            var objectId = import switch
            {
                IRestorePointImport point => point.RestorePointId,
                ISqlBackupImport sql => sql.SqlBackupId,
                _ => throw new InvalidOperationException("Not an import."),
            };
            long pushed = 0;
            try
            {
                var lease = await movers.AttachAsync(from, writer, remoteTarget.RepositoryId, objectId, null, cancellationToken).ConfigureAwait(false);
                await using (lease.ConfigureAwait(false))
                {
                    return await lease.PushAsync(remoteSource.RepositoryId, missing, throttle?.MegabytesPerSecond, what, sourceName, b =>
                    {
                        pushed += b;
                        copied?.Invoke(b);
                    }, planned, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is IOException or UnauthorizedAccessException or KeyNotFoundException or NotSupportedException or TimeoutException)
            {
                var until = time.GetUtcNow() + Remember;
                _failed[(from, to)] = until;
                warn?.Invoke(
                    $"{Capitalize(what)}: {remoteSource.HostName} cannot send it to {remoteTarget.HostName} directly: {ex.Message.TrimEnd('.')}. " +
                    $"It is sent through this server instead; until {until.ToLocalTime():t}, so are the copies between these two proxies.");
                return pushed + await fallback(cancellationToken).ConfigureAwait(false);
            }
        };
    }

    private static string Capitalize(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
}
