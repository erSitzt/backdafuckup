using Backdafuckup.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Engine;

/// <summary>
/// What stage 1 of repositories on proxies does not do yet (spec 2026-11-24-1246): restores from them are full VM
/// restores (and Kubernetes restores, which read the same way); browsing files, instant recovery and the restores built
/// on them (files, SQL Server, Active Directory) read single chunks synchronously, which waits on the network: refused
/// with this reason until the proxy serves them itself.
/// </summary>
public static class ProxyRepositoryLimits
{
    /// <summary>Why <paramref name="what"/> (e.g. "Browsing files") is refused for a restore point in the repository, or null.</summary>
    public static async Task<string?> RefusalAsync(AppDbContext db, Guid repositoryId, string what, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        var row = await db.Repositories.AsNoTracking().Where(r => r.Id == repositoryId && r.HostProxyId != null)
            .Select(r => new { r.Name, r.HostProxyId }).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        var proxy = await db.Proxies.AsNoTracking().Where(p => p.Id == row.HostProxyId).Select(p => p.Name).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return $"{what} is not possible yet from {row.Name}, a repository on proxy {proxy ?? "?"}: restores from repositories on proxies are whole VMs for now. " +
               "Browsing files, instant recovery and SQL Server and Active Directory restores from them come with a later version.";
    }

    /// <summary>The same for a restore point (by its catalog row).</summary>
    public static async Task<string?> RefusalForPointAsync(AppDbContext db, Guid restorePointId, string what, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        var repositoryId = await db.RestorePoints.AsNoTracking().Where(r => r.Id == restorePointId).Select(r => (Guid?)r.RepositoryId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return repositoryId is { } id ? await RefusalAsync(db, id, what, cancellationToken).ConfigureAwait(false) : null;
    }
}
