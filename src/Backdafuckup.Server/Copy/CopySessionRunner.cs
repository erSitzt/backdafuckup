using System.Text.Json;
using Backdafuckup.Core.Operations;
using Backdafuckup.Core.Repository;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;
using Backdafuckup.Server.ScaleOut;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Copy;

/// <summary>A queued run of a backup copy job (the session's parameters).</summary>
public sealed record CopyRunRequest(Guid JobId);

/// <summary>
/// Runs a backup copy job: copies the restore points its selection names into the target repository, oldest first, each
/// under a new id with only the chunks the target lacks, then applies the copy job's retention to its copies. In a time
/// window the copy pauses at the window's end (the object being copied is interrupted; what arrived of it is reused next
/// time) and continues at the next start. The source is pinned while it is copied and never changed.
/// </summary>
public sealed class CopySessionRunner(
    IDbContextFactory<AppDbContext> dbFactory,
    RepositoryManager repositories,
    RestorePointAccess access,
    RepositoryPlacement placement,
    SessionEventWriter events,
    SessionTracker tracker,
    SessionQueue queue,
    TimeProvider time,
    Telemetry.BackupMetrics metrics)
{
    /// <summary>Attempts at one restore point before it is left out for good.</summary>
    public const int MaxAttempts = 3;

    private static readonly TimeSpan DeleteWait = TimeSpan.FromSeconds(5);

    private enum Outcome
    {
        Copied,
        Interrupted,
        Failed,
        Skipped,
    }

    public async Task<(SessionState State, string Summary)> RunAsync(SessionEntity session, CancellationToken cancellationToken)
    {
        var log = new WarningTrackingLog(events.CreateLog(session.Id, null));
        var request = JsonSerializer.Deserialize<CopyRunRequest>(session.Parameters ?? "null") ?? throw new InvalidOperationException("The copy session has no parameters.");
        CopyJobEntity job;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            job = await db.CopyJobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == request.JobId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Copy job {request.JobId} does not exist any more.");
        }

        var started = time.GetUtcNow();
        var scope = await placement.ScopeAsync(job.TargetRepositoryId, cancellationToken).ConfigureAwait(false);

        // Outside its window: nothing now, the next start of the window continues.
        DateTimeOffset? windowEnd = null;
        if (job.Window is { } window)
        {
            windowEnd = ScaleOutWindows.EndIfInside(window, started);
            if (windowEnd is null)
            {
                var next = ScaleOutWindows.CurrentOrNext(window, started);
                await FinishJobAsync(job.Id, started, resumePending: true).ConfigureAwait(false);
                var at = next is { } n ? $" at {n.Start.ToLocalTime():g}" : string.Empty;
                log.Info($"Outside its copy window ({window.Start}–{window.End}); it starts{at}.");
                return (SessionState.Succeeded, $"Outside its copy window; it starts{at}.");
            }
        }

        using var windowEnds = windowEnd is { } end ? new CancellationTokenSource(end - started, time) : new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, windowEnds.Token);
        var token = linked.Token;

        CopySelectionResult selection;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            // Items a crash or restart left "copying" are interrupted: the next attempt reuses what arrived.
            await db.CopyJobItems.Where(i => i.CopyJobId == job.Id && i.State == CopyItemState.Copying && i.SessionId != session.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(i => i.State, CopyItemState.Interrupted), cancellationToken).ConfigureAwait(false);
            selection = await CopySelection.SelectAsync(db, job, scope.RepositoryIds, cancellationToken).ConfigureAwait(false);
            foreach (var point in selection.NotKept)
            {
                await UpsertItemAsync(db, job.Id, point.Id, item =>
                {
                    item.State = CopyItemState.Skipped;
                    item.Error = "Not kept by the copy job's retention.";
                    item.SessionId = session.Id;
                }, cancellationToken).ConfigureAwait(false);
            }
        }

        if (selection.NotKept.Count > 0)
        {
            log.Info($"{selection.NotKept.Count} older restore point(s) are not copied: the copy job keeps {RetentionPlanner.Describe(job.Retention())} per VM, and they are older than those.");
        }

        var copied = 0;
        var failed = 0;
        var skipped = 0;
        var interrupted = false;
        long bytes = 0;
        long reusedChunks = 0;
        var written = new HashSet<Guid>();
        if (selection.ToCopy.Count > 0)
        {
            var limit = job.MaxMBps is { } mbps ? $", at most {mbps} MB/s" : string.Empty;
            var until = windowEnd is { } e ? $", until {e.ToLocalTime():t} (end of its window)" : string.Empty;
            log.Info($"{selection.ToCopy.Count} restore point(s) to copy into {scope.Repository.Name}{limit}{until}: {string.Join(", ", selection.ToCopy.Select(p => p.VmName).Distinct())}.");
            var throttle = new TransferThrottle(job.MaxMBps, time);
            foreach (var point in selection.ToCopy)
            {
                if (token.IsCancellationRequested)
                {
                    interrupted = true;
                    break;
                }

                var (outcome, sent, reused, extent) = await CopyPointAsync(job, scope, point, session, throttle, log, token).ConfigureAwait(false);
                bytes += sent;
                reusedChunks += reused;
                switch (outcome)
                {
                    case Outcome.Copied:
                        copied++;
                        written.Add(extent!.Value);
                        break;
                    case Outcome.Failed:
                        failed++;
                        break;
                    case Outcome.Skipped:
                        skipped++;
                        break;
                    case Outcome.Interrupted:
                        interrupted = true;
                        break;
                }

                if (interrupted)
                {
                    break;
                }
            }
        }

        metrics.RecordCopy(job.Name, "server", bytes);
        cancellationToken.ThrowIfCancellationRequested();

        // The copy job's retention, also after a pause: copies it no longer keeps go.
        await ApplyRetentionAsync(job, log, cancellationToken).ConfigureAwait(false);
        await ReleaseHeldCollectionAsync(written, cancellationToken).ConfigureAwait(false);

        var left = selection.ToCopy.Count - copied - failed - skipped;
        var paused = interrupted && windowEnds.IsCancellationRequested;
        await FinishJobAsync(job.Id, started, resumePending: paused).ConfigureAwait(false);
        var summary = selection.ToCopy.Count == 0
            ? "Nothing to copy: every restore point the job asks for is copied."
            : $"{copied} restore point(s) copied into {scope.Repository.Name}: {VmBackupTask.Format(bytes)} sent, {reusedChunks} chunk(s) the target had already."
              + (failed > 0 ? $" {failed} failed (tried again with the next run)." : string.Empty)
              + (skipped > 0 ? $" {skipped} left out." : string.Empty);
        if (paused)
        {
            var next = job.Window is { } w ? ScaleOutWindows.CurrentOrNext(w, time.GetUtcNow()) : null;
            summary += $" Paused at the end of its window with {left} restore point(s) left" + (next is { } n ? $"; it continues at {n.Start.ToLocalTime():g}." : ".");
        }

        log.Info(summary);
        return (log.Warned || failed > 0 || skipped > 0 ? SessionState.Warning : SessionState.Succeeded, summary);
    }

    private async Task<(Outcome Outcome, long Bytes, int Reused, Guid? Extent)> CopyPointAsync(
        CopyJobEntity job, RepositoryScope scope, RestorePointEntity point, SessionEntity session, TransferThrottle throttle, WarningTrackingLog log, CancellationToken token)
    {
        var what = $"the restore point of {point.VmName} from {point.CreatedUtc.ToLocalTime():g}";
        var task = await TaskProgress.BeginAsync(tracker, session.Id, point.VmNativeId, point.VmName, time, CancellationToken.None).ConfigureAwait(false);
        PinnedObject pinned;
        try
        {
            pinned = await access.PinRestorePointAsync(point, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException)
        {
            // Deleted (source retention, by hand) before it was copied: it never will be.
            await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
            await UpsertItemAsync(db, job.Id, point.Id, item => { item.State = CopyItemState.Skipped; item.Error = ex.Message; item.SessionId = session.Id; }, CancellationToken.None).ConfigureAwait(false);
            log.Warning($"{Capitalize(what)} is not copied: {ex.Message} It waited since {point.CreatedUtc.ToLocalTime():g}; the backup job's retention removed it before it could be copied (target offline, or a window too short).");
            await task.FinishAsync(SessionState.Warning, ex.Message).ConfigureAwait(false);
            return (Outcome.Skipped, 0, 0, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Warning($"{Capitalize(what)}: its repository cannot be read ({ex.Message}); it is copied with the next run.");
            await task.FinishAsync(SessionState.Failed, ex.Message).ConfigureAwait(false);
            return (Outcome.Failed, 0, 0, null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            await task.FinishAsync(SessionState.Stopped, "Not started: the window ended or the session was stopped.").ConfigureAwait(false);
            return (Outcome.Interrupted, 0, 0, null);
        }

        using (pinned)
        {
            Guid targetId;
            Guid extentId;
            string extentName;
            string sourceName;
            await using (var db = await dbFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false))
            {
                sourceName = await db.Repositories.Where(r => r.Id == pinned.RepositoryId).Select(r => r.Name).FirstOrDefaultAsync(CancellationToken.None).ConfigureAwait(false) ?? "the source repository";
                try
                {
                    (extentId, extentName) = await TargetAsync(db, job, scope, point, token).ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    log.Warning($"{Capitalize(what)} is not copied now: {ex.Message}");
                    await task.FinishAsync(SessionState.Failed, ex.Message).ConfigureAwait(false);
                    return (Outcome.Failed, 0, 0, null);
                }

                // The same copy id across attempts into the same extent: a copy committed before a crash is found again.
                var earlier = await db.CopyJobItems.AsNoTracking()
                    .FirstOrDefaultAsync(i => i.CopyJobId == job.Id && i.Kind == CopyItemKind.RestorePoint && i.SourceId == point.Id, CancellationToken.None).ConfigureAwait(false);
                targetId = earlier is { TargetId: { } id } && earlier.TargetRepositoryId == extentId ? id : Guid.CreateVersion7();
                var existing = await db.RestorePoints.FirstOrDefaultAsync(r => r.Id == targetId, CancellationToken.None).ConfigureAwait(false);
                if (existing is null)
                {
                    db.RestorePoints.Add(new RestorePointEntity
                    {
                        Id = targetId,
                        RepositoryId = extentId,
                        JobId = null,
                        CopyJobId = job.Id,
                        CopiedFromId = point.Id,
                        JobName = job.Name,
                        SessionId = session.Id,
                        ConnectionId = point.ConnectionId,
                        PlatformId = point.PlatformId,
                        VmNativeId = point.VmNativeId,
                        VmName = point.VmName,
                        ObjectKind = point.ObjectKind,
                        CreatedUtc = point.CreatedUtc,
                        Kind = point.Kind,
                        State = RestorePointState.Creating,
                    });
                }

                await UpsertItemAsync(db, job.Id, point.Id, item =>
                {
                    item.State = CopyItemState.Copying;
                    item.TargetId = targetId;
                    item.TargetRepositoryId = extentId;
                    item.SessionId = session.Id;
                    item.Attempts++;
                }, CancellationToken.None).ConfigureAwait(false);
            }

            var target = (IRepositoryTransfer)await repositories.GetAsync(extentId, CancellationToken.None).ConfigureAwait(false);
            long total = 0;
            long sent = 0;
            try
            {
                var outcome = await RepositoryCopier.CopyRestorePointAsync(
                    (IRepositoryTransfer)pinned.Repository,
                    point.Id,
                    target,
                    targetId,
                    m => CopyManifests.ForCopy(m, job.Id, job.Name, point.Id),
                    throttle,
                    b => task.Report(sent += b, Math.Max(total, sent)),
                    what,
                    $"repository {sourceName}",
                    token,
                    planned: b => total = b).ConfigureAwait(false);

                await using (var db = await dbFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    var row = await db.RestorePoints.Include(r => r.Disks).FirstAsync(r => r.Id == targetId, CancellationToken.None).ConfigureAwait(false);
                    db.RemoveRange(row.Disks);
                    VmBackupTask.ApplyManifest(row, outcome.RestorePoint!, outcome.Path ?? row.ManifestPath);
                    row.NewStoredBytes = outcome.AlreadyThere ? row.NewStoredBytes : outcome.Bytes;
                    await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
                    await UpsertItemAsync(db, job.Id, point.Id, item =>
                    {
                        item.State = CopyItemState.Copied;
                        item.Bytes += outcome.Bytes;
                        item.Error = null;
                    }, CancellationToken.None).ConfigureAwait(false);
                }

                log.Info(outcome.AlreadyThere
                    ? $"{Capitalize(what)} was in {extentName} already (copied before a restart)."
                    : $"{Capitalize(what)} copied into {extentName}: {VmBackupTask.Format(outcome.Bytes)} sent, {outcome.ReusedChunks} of {outcome.Chunks} chunk(s) were there already.");
                await task.FinishAsync(SessionState.Succeeded, null).ConfigureAwait(false);
                return (Outcome.Copied, outcome.Bytes, outcome.ReusedChunks, extentId);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                await AbandonAsync(job, point, targetId, CopyItemState.Interrupted, "Interrupted; continues with the next run.", target, deleteCopy: false).ConfigureAwait(false);
                log.Info($"{Capitalize(what)}: interrupted after {VmBackupTask.Format(sent)}; the next run continues and reuses what arrived.");
                await task.FinishAsync(SessionState.Stopped, "Interrupted; the next run continues.").ConfigureAwait(false);
                return (Outcome.Interrupted, sent, 0, extentId);
            }
            catch (Exception ex)
            {
                var attempts = await AbandonAsync(job, point, targetId, CopyItemState.Failed, ex.Message, target, deleteCopy: true).ConfigureAwait(false);
                if (attempts >= MaxAttempts)
                {
                    await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
                    await UpsertItemAsync(db, job.Id, point.Id, item => item.State = CopyItemState.Skipped, CancellationToken.None).ConfigureAwait(false);
                    log.Warning($"{Capitalize(what)} could not be copied into {extentName} ({ex.Message}); after {attempts} attempts it is left out.");
                    await task.FinishAsync(SessionState.Failed, ex.Message).ConfigureAwait(false);
                    return (Outcome.Skipped, sent, 0, extentId);
                }

                log.Warning($"{Capitalize(what)} could not be copied into {extentName} ({ex.Message}); it is tried again with the next run (attempt {attempts} of {MaxAttempts}).");
                await task.FinishAsync(SessionState.Failed, ex.Message).ConfigureAwait(false);
                return (Outcome.Failed, sent, 0, extentId);
            }
        }
    }

    /// <summary>Where the copy of <paramref name="point"/> goes: the repository, or in a scale-out the extent of the VM's newest copy while it can be written there.</summary>
    private async Task<(Guid ExtentId, string Name)> TargetAsync(AppDbContext db, CopyJobEntity job, RepositoryScope scope, RestorePointEntity point, CancellationToken cancellationToken)
    {
        if (!scope.IsScaleOut)
        {
            return (scope.Repository.Id, scope.Repository.Name);
        }

        var newest = await db.RestorePoints.AsNoTracking()
            .Where(r => r.CopyJobId == job.Id && r.VmNativeId == point.VmNativeId && r.PlatformId == point.PlatformId && r.State == RestorePointState.Available)
            .OrderByDescending(r => r.CreatedUtc).Select(r => (Guid?)r.RepositoryId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (newest is { } extentId && scope.Extent(extentId) is { } extent && placement.UnusableForExisting(extent) is null)
        {
            return (extent.Id, extent.Name);
        }

        return await placement.ForImportAsync(scope.Repository.Id, Math.Max(point.NewStoredBytes, 1), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The copy did not complete: its catalog row goes (and a committed copy that failed afterwards); returns the attempts so far.</summary>
    private async Task<int> AbandonAsync(CopyJobEntity job, RestorePointEntity point, Guid targetId, CopyItemState state, string error, IRepositoryTransfer target, bool deleteCopy)
    {
        if (deleteCopy)
        {
            try
            {
                await target.TryDeleteRestorePointAsync(targetId, DeleteWait, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                // The target is unreachable: nothing was committed there, or startup recovery finds it.
            }
        }

        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
        await db.RestorePoints.Where(r => r.Id == targetId && r.State == RestorePointState.Creating).ExecuteDeleteAsync(CancellationToken.None).ConfigureAwait(false);
        var attempts = 0;
        await UpsertItemAsync(db, job.Id, point.Id, item =>
        {
            item.State = state;
            item.Error = error;
            attempts = item.Attempts;
        }, CancellationToken.None).ConfigureAwait(false);
        return attempts;
    }

    /// <summary>The copy job's retention over its copies; queues garbage collection where copies went.</summary>
    private async Task ApplyRetentionAsync(CopyJobEntity job, IOperationLog log, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var copies = await db.RestorePoints.Include(r => r.Disks)
            .Where(r => r.CopyJobId == job.Id && r.State == RestorePointState.Available)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var touched = await RestorePointRetention.ApplyAsync(
            db, repositories, copies, r => CopySelection.ObjectKey(r.PlatformId, r.VmNativeId), job.Retention(), ScheduleCalculator.FindZone(job.Schedule.TimeZoneId),
            null, log, cancellationToken).ConfigureAwait(false);
        foreach (var repositoryId in touched)
        {
            var name = await db.Repositories.Where(r => r.Id == repositoryId).Select(r => r.Name).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) ?? "the target";
            try
            {
                await queue.EnqueueMaintenanceAsync(repositoryId, name, "Copy retention", cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                // Queued already.
            }
        }
    }

    /// <summary>
    /// Garbage collection that waited for interrupted copies into an extent runs once none are left there (see the
    /// maintenance runner's hold).
    /// </summary>
    private async Task ReleaseHeldCollectionAsync(IReadOnlyCollection<Guid> extents, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        foreach (var extentId in extents)
        {
            if (await db.CopyJobItems.AnyAsync(i => i.TargetRepositoryId == extentId && i.State == CopyItemState.Interrupted, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            var last = await db.Sessions.AsNoTracking().Where(s => s.Kind == SessionKind.RepositoryMaintenance && s.RepositoryId == extentId && s.EndedUtc != null)
                .OrderByDescending(s => s.EndedUtc).Select(s => s.Summary).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (last?.StartsWith(MaintenanceSessionRunner.HeldForCopies, StringComparison.Ordinal) == true)
            {
                var name = await db.Repositories.Where(r => r.Id == extentId).Select(r => r.Name).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) ?? "the target";
                try
                {
                    await queue.EnqueueMaintenanceAsync(extentId, name, "Copies done", cancellationToken).ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                    // Queued already.
                }
            }
        }
    }

    /// <summary>Records the run on the job: a trigger that came during the run starts the next one.</summary>
    private async Task FinishJobAsync(Guid jobId, DateTimeOffset started, bool resumePending)
    {
        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
        await db.CopyJobs.Where(j => j.Id == jobId).ExecuteUpdateAsync(u => u.SetProperty(j => j.ResumePending, resumePending), CancellationToken.None).ConfigureAwait(false);
        await db.CopyJobs.Where(j => j.Id == jobId && j.TriggeredUtc != null && j.TriggeredUtc <= started)
            .ExecuteUpdateAsync(u => u.SetProperty(j => j.TriggeredUtc, (DateTimeOffset?)null), CancellationToken.None).ConfigureAwait(false);
    }

    private async Task UpsertItemAsync(AppDbContext db, Guid jobId, Guid sourceId, Action<CopyJobItemEntity> change, CancellationToken cancellationToken)
    {
        var item = await db.CopyJobItems.FirstOrDefaultAsync(i => i.CopyJobId == jobId && i.Kind == CopyItemKind.RestorePoint && i.SourceId == sourceId, cancellationToken).ConfigureAwait(false);
        if (item is null)
        {
            item = new CopyJobItemEntity { CopyJobId = jobId, Kind = CopyItemKind.RestorePoint, SourceId = sourceId };
            db.CopyJobItems.Add(item);
        }

        change(item);
        item.UpdatedUtc = time.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string Capitalize(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
}
