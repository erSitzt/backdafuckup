using Backdafuckup.Server.Data;
using Backdafuckup.Server.Proxies;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Engine;

/// <summary>
/// Makes the catalog and the repositories on a proxy agree each time the proxy's repository connection comes up (spec
/// 2026-11-24-1246): restore points left "creating" or "deleting" by a session that ended (a connection lost while it
/// committed, or the server's restart while the proxy was away) are completed or removed, as the server does for its own
/// repositories at startup. Without this, a commit whose answer was lost would leave a restore point retention never sees.
/// </summary>
public sealed class ProxyRepositoryReconciler(
    ProxyRepositoryChannels channels, RepositoryManager repositories, IDbContextFactory<AppDbContext> dbFactory, ILogger<ProxyRepositoryReconciler> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        channels.Connected += OnConnectedAsync;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        channels.Connected -= OnConnectedAsync;
        return Task.CompletedTask;
    }

    private Task OnConnectedAsync(Guid proxyId, Storage.Remote.RepositoryCaller caller) => ReconcileAsync(proxyId, CancellationToken.None);

    public async Task ReconcileAsync(Guid proxyId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var held = await db.Repositories.Where(r => r.HostProxyId == proxyId).Select(r => r.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (held.Count == 0)
        {
            return;
        }

        var active = new[] { SessionState.Queued, SessionState.Running, SessionState.Stopping };
        var points = await db.RestorePoints
            .Where(r => held.Contains(r.RepositoryId) && (r.State == RestorePointState.Creating || r.State == RestorePointState.Deleting))
            .Where(r => !db.Sessions.Any(s => s.Id == r.SessionId && active.Contains(s.State)))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var point in points)
        {
            try
            {
                var repository = await repositories.GetAsync(point.RepositoryId, cancellationToken).ConfigureAwait(false);
                var manifest = await repository.TryGetManifestAsync(point.Id, cancellationToken).ConfigureAwait(false);
                if (point.State == RestorePointState.Creating && manifest is not null)
                {
                    VmBackupTask.ApplyManifest(point, manifest.Manifest, manifest.Path);
                    logger.LogInformation("Recovered the committed restore point {RestorePoint} of {Vm} in a repository on a proxy.", point.Id, point.VmName);
                }
                else
                {
                    if (manifest is not null)
                    {
                        await repository.DeleteRestorePointAsync(point.Id, cancellationToken).ConfigureAwait(false);
                    }

                    db.RestorePoints.Remove(point);
                    logger.LogInformation("Removed the unfinished restore point {RestorePoint} of {Vm} from a repository on a proxy.", point.Id, point.VmName);
                }
            }
            catch (Core.Repository.ImmutableObjectException ex)
            {
                // A delete of an immutable point (S3 Object Lock) that was cut off: it stays until its time.
                point.State = RestorePointState.Available;
                point.ImmutableUntilUtc = ex.Until;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or KeyNotFoundException)
            {
                logger.LogWarning(ex, "Could not reconcile restore point {RestorePoint} in a repository on a proxy.", point.Id);
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
