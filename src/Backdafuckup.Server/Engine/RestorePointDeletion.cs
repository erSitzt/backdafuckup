using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Repository;
using Backdafuckup.Server.Data;

namespace Backdafuckup.Server.Engine;

/// <summary>
/// Deletes one restore point the user chose (one by one in the console, or many at once from a repository, spec
/// 2026-12-15-1848): marks it (compare-and-set, so a scale-out move cannot switch it), deletes it from its repository,
/// releases its change tokens on the hypervisor (best effort) and removes it from the catalog. The garbage collection
/// that frees its data is up to the caller. The checks that keep a point (instant recovery, Object Lock) come before.
/// </summary>
internal static class RestorePointDeletion
{
    public enum Result
    {
        /// <summary>Deleted from the repository and the catalog.</summary>
        Deleted,

        /// <summary>A scale-out move is switching it or another delete has it; it stays.</summary>
        Busy,

        /// <summary>The repository refused (pinned by a running session, immutable); it stays.</summary>
        Refused,

        /// <summary>The repository could not be reached; it stays.</summary>
        Unreachable,
    }

    /// <param name="RepositoryId">The repository it was in (for the garbage collection).</param>
    /// <param name="Reason">Why it stays (not for <see cref="Result.Deleted"/>).</param>
    public sealed record Outcome(Result Result, Guid RepositoryId, string? Reason = null);

    /// <param name="point">The restore point, tracked by <paramref name="db"/>, with its disks.</param>
    public static async Task<Outcome> DeleteAsync(AppDbContext db, RepositoryManager repositories, ConnectionManager connections, RestorePointEntity point, CancellationToken cancellationToken)
    {
        // An available point is marked first; one already marked (by the start of a deletion of many) is deleted as it is.
        var repositoryId = point.RepositoryId;
        if (point.State == RestorePointState.Available)
        {
            if (await CatalogDeletes.MarkRestorePointAsync(db, point.Id, cancellationToken).ConfigureAwait(false) is not { } marked)
            {
                return new Outcome(Result.Busy, repositoryId, "The restore point is being moved or deleted right now; try again in a moment.");
            }

            repositoryId = marked;
        }

        try
        {
            var repository = await repositories.GetAsync(repositoryId, cancellationToken).ConfigureAwait(false);
            await repository.DeleteRestorePointAsync(point.Id, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is RestorePointPinnedException or ImmutableObjectException)
        {
            await CatalogDeletes.UnmarkRestorePointAsync(db, point.Id, cancellationToken).ConfigureAwait(false);
            return new Outcome(Result.Refused, repositoryId, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await CatalogDeletes.UnmarkRestorePointAsync(db, point.Id, cancellationToken).ConfigureAwait(false);
            return new Outcome(Result.Unreachable, repositoryId, $"The restore point could not be deleted: {ex.Message}");
        }

        var tokens = point.Disks.Where(d => d.ChangeTokenValue is not null).Select(d => new ChangeToken(d.ChangeTokenKind!, d.ChangeTokenValue!)).ToList();
        if (tokens.Count > 0 && point.ConnectionId is { } connectionId)
        {
            try
            {
                await using var session = await connections.OpenAsync(connectionId, cancellationToken).ConfigureAwait(false);
                await session.ReleaseChangeTokensAsync(tokens, Core.Operations.NullOperationLog.Instance, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The next backup of this VM simply makes a full read.
            }
        }

        db.RestorePoints.Remove(point);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new Outcome(Result.Deleted, repositoryId);
    }
}
