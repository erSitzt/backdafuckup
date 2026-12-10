using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;
using Backdafuckup.Core.Repository;
using Backdafuckup.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Engine;

/// <summary>
/// Deletes the restore points a <see cref="RetentionPolicy"/> no longer keeps, object by object (for backup jobs and copy
/// jobs). A point that runs an instant recovery or is in use stays and is removed by a later run, as is one that is
/// immutable (S3 Object Lock) until its time has come; a point a scale-out move is switching is left to the next run.
/// Returns the repositories that lost points, for garbage collection.
/// </summary>
internal static class RestorePointRetention
{
    /// <param name="points">Available restore points of the job, with their disks.</param>
    /// <param name="objectKey">Which points form one object's history (e.g. the VM).</param>
    /// <param name="releaseTokens">Releases a deleted point's change tokens on the hypervisor; null when the points carry none (copies).</param>
    public static async Task<HashSet<Guid>> ApplyAsync(
        AppDbContext db,
        RepositoryManager repositories,
        IReadOnlyList<RestorePointEntity> points,
        Func<RestorePointEntity, string> objectKey,
        RetentionPolicy policy,
        TimeZoneInfo zone,
        Func<IReadOnlyList<ChangeToken>, CancellationToken, Task>? releaseTokens,
        IOperationLog log,
        CancellationToken cancellationToken)
    {
        var touched = new HashSet<Guid>();
        var instantRecoveries = await InstantRecovery.InstantRecoveryCatalog.RestorePointsInUseAsync(db, cancellationToken).ConfigureAwait(false);
        var longTerm = 0;
        foreach (var group in points.GroupBy(objectKey))
        {
            var keep = RetentionPlanner.Keep(group, p => p.CreatedUtc, policy, zone);
            longTerm += keep.Values.Count(r => !r.HasFlag(RetentionReason.Recent));
            foreach (var old in group.Where(p => !keep.ContainsKey(p)).OrderBy(p => p.CreatedUtc))
            {
                if (instantRecoveries.Contains(old.Id))
                {
                    log.Info($"Retention: restore point of {old.VmName} from {old.CreatedUtc.ToLocalTime():g} runs an instant recovery and is removed after it ends.");
                    continue;
                }

                if (old.ImmutableUntilUtc is { } until && until > DateTimeOffset.UtcNow)
                {
                    log.Info($"Retention: restore point of {old.VmName} from {old.CreatedUtc.ToLocalTime():g} is immutable until {until.ToLocalTime():g} (S3 Object Lock) and is removed after that.");
                    continue;
                }

                // Marked first (compare-and-set): a scale-out move cannot switch it meanwhile, and its repository is fixed.
                if (await CatalogDeletes.MarkRestorePointAsync(db, old.Id, cancellationToken).ConfigureAwait(false) is not { } repositoryId)
                {
                    continue; // moved or deleted meanwhile: the next run decides again
                }

                try
                {
                    var holder = await repositories.GetAsync(repositoryId, cancellationToken).ConfigureAwait(false);
                    await holder.DeleteRestorePointAsync(old.Id, cancellationToken).ConfigureAwait(false);
                    var tokens = old.Disks.Where(d => d.ChangeTokenValue is not null).Select(d => new ChangeToken(d.ChangeTokenKind!, d.ChangeTokenValue!)).ToList();
                    if (tokens.Count > 0 && releaseTokens is not null)
                    {
                        await releaseTokens(tokens, cancellationToken).ConfigureAwait(false);
                    }

                    db.RestorePoints.Remove(old);
                    await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                    touched.Add(repositoryId);
                    log.Info($"Retention: removed restore point of {old.VmName} from {old.CreatedUtc.ToLocalTime():g}.");
                }
                catch (RestorePointPinnedException)
                {
                    await CatalogDeletes.UnmarkRestorePointAsync(db, old.Id, cancellationToken).ConfigureAwait(false);
                    log.Info($"Retention: restore point of {old.VmName} from {old.CreatedUtc.ToLocalTime():g} is in use and will be removed later.");
                }
                catch (ImmutableObjectException ex)
                {
                    await CatalogDeletes.UnmarkRestorePointAsync(db, old.Id, cancellationToken).ConfigureAwait(false);
                    log.Info($"Retention: restore point of {old.VmName} from {old.CreatedUtc.ToLocalTime():g} is immutable until {ex.Until.ToLocalTime():g} (S3 Object Lock) and is removed after that.");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    await CatalogDeletes.UnmarkRestorePointAsync(db, old.Id, cancellationToken).ConfigureAwait(false);
                    log.Info($"Retention: restore point of {old.VmName} from {old.CreatedUtc.ToLocalTime():g} cannot be removed now ({ex.Message}); it is removed later.");
                }
            }
        }

        if (longTerm > 0)
        {
            log.Info($"Retention ({RetentionPlanner.Describe(policy)}): {longTerm} older restore point(s) kept as weekly, monthly or yearly points.");
        }

        return touched;
    }
}
