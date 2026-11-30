using Backdafuckup.Core.Operations;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Demo;

/// <summary>
/// The second fire compartment: an S3 bucket at a provider, and a copy job that copies every new restore point there
/// right after its backup, keeping 30 points and 12 monthly ones. Written into the catalog (the bucket is not reached).
/// </summary>
internal static class DemoOffsite
{
    public const string RepositoryName = "Offsite S3";

    public static async Task WriteAsync(DemoInstance demo, CancellationToken ct)
    {
        await using var db = await demo.CatalogAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var primary = await db.Repositories.SingleAsync(r => r.Name == "Primary", ct);
        var jobs = await db.Jobs.OrderBy(j => j.Name).ToListAsync(ct);
        var offsite = new BackupRepositoryEntity
        {
            Name = RepositoryName,
            Kind = RepositoryKind.ObjectStore,
            Path = "s3://corp-backup-offsite/backdafuckup",
            RepositoryUuid = Guid.NewGuid(),
            ChunkSize = primary.ChunkSize,
            CompressionLevel = primary.CompressionLevel,
            State = RepositoryState.Online,
            ObjectStore = new ObjectStoreSettings
            {
                Endpoint = "https://s3.eu-central-1.example.com",
                Region = "eu-central-1",
                Bucket = "corp-backup-offsite",
                Prefix = "backdafuckup",
                PathStyle = false,
                QuotaBytes = 10 * DemoCompany.TiB,
                PackTargetSize = 64L << 20,
            },
        };
        db.Repositories.Add(offsite);
        var copy = new CopyJobEntity
        {
            Name = "Offsite copy",
            Description = "Every new restore point to the S3 bucket at the provider, right after its backup.",
            SourceJobIds = [.. jobs.Select(j => j.Id)],
            TargetRepositoryId = offsite.Id,
            Mode = CopyJobMode.Immediate,
            RetentionPoints = 30,
            RetentionMonthly = 12,
            CreatedUtc = now.AddDays(-15),
            MaxMBps = 400,
        };
        db.CopyJobs.Add(copy);

        // Each backup session's restore points follow a few minutes after it ends.
        var sessions = await db.Sessions.Where(s => s.Kind == SessionKind.Backup).OrderBy(s => s.StartedUtc).ToListAsync(ct);
        var points = await db.RestorePoints.Include(p => p.Disks).Where(p => p.RepositoryId == primary.Id).ToListAsync(ct);
        long used = 0;
        foreach (var backup in sessions)
        {
            var copied = points.Where(p => p.SessionId == backup.Id).ToList();
            if (copied.Count == 0)
            {
                continue;
            }

            var start = backup.EndedUtc!.Value.AddMinutes(2);
            var bytes = copied.Sum(p => p.NewStoredBytes);
            var seconds = Math.Max(20, bytes / 92e6);
            var session = new SessionEntity
            {
                Id = Guid.CreateVersion7(start),
                Kind = SessionKind.Copy,
                CopyJobId = copy.Id,
                RepositoryId = offsite.Id,
                Name = $"{copy.Name}: {backup.Name}",
                TriggeredBy = "Schedule",
                CreatedUtc = start,
                StartedUtc = start,
                EndedUtc = start.AddSeconds(seconds),
                State = SessionState.Succeeded,
                Progress = 100,
                TransferredBytes = bytes,
                Summary = $"{copied.Count} restore point(s) copied into {RepositoryName}: {VmBackupTask.Format(bytes)} sent.",
            };
            db.Sessions.Add(session);
            db.SessionLog.Add(new SessionLogEntry { SessionId = session.Id, TimestampUtc = start, Severity = LogSeverity.Info, Message = $"Copying {copied.Count} new restore point(s) of {backup.Name} from Primary into {RepositoryName}." });
            db.SessionLog.Add(new SessionLogEntry { SessionId = session.Id, TimestampUtc = session.EndedUtc.Value, Severity = LogSeverity.Info, Message = $"Session finished: Succeeded. {session.Summary}" });
            foreach (var point in copied)
            {
                var target = new RestorePointEntity
                {
                    Id = Guid.CreateVersion7(session.EndedUtc.Value),
                    RepositoryId = offsite.Id,
                    CopyJobId = copy.Id,
                    CopiedFromId = point.Id,
                    JobId = point.JobId,
                    JobName = point.JobName,
                    SessionId = session.Id,
                    ConnectionId = point.ConnectionId,
                    PlatformId = point.PlatformId,
                    VmNativeId = point.VmNativeId,
                    VmName = point.VmName,
                    ObjectKind = point.ObjectKind,
                    CreatedUtc = point.CreatedUtc,
                    Kind = point.Kind,
                    State = RestorePointState.Available,
                    LogicalBytes = point.LogicalBytes,
                    NewStoredBytes = point.NewStoredBytes,
                    Consistency = point.Consistency,
                    ConsistencyReason = point.ConsistencyReason,
                    ConsistencyWarning = point.ConsistencyWarning,
                    SqlDatabaseCount = point.SqlDatabaseCount,
                    SqlUserDatabaseCount = point.SqlUserDatabaseCount,
                    SqlConsistentCount = point.SqlConsistentCount,
                    DomainController = point.DomainController,
                    AdDomain = point.AdDomain,
                    Vm = point.Vm,
                    Disks = [.. point.Disks.Select(d => new RestorePointDisk
                    {
                        DiskKey = d.DiskKey, SourceDiskId = d.SourceDiskId, Name = d.Name, CapacityBytes = d.CapacityBytes, StorageName = d.StorageName,
                        Mode = d.Mode, FullReason = d.FullReason, ReadBytes = d.ReadBytes, NewStoredBytes = d.NewStoredBytes,
                    })],
                };
                db.RestorePoints.Add(target);
                db.CopyJobItems.Add(new CopyJobItemEntity
                {
                    CopyJobId = copy.Id,
                    Kind = CopyItemKind.RestorePoint,
                    SourceId = point.Id,
                    TargetId = target.Id,
                    TargetRepositoryId = offsite.Id,
                    State = CopyItemState.Copied,
                    Attempts = 1,
                    Bytes = point.NewStoredBytes,
                    SessionId = session.Id,
                    UpdatedUtc = session.EndedUtc.Value,
                });
                used += point.NewStoredBytes;
            }

            copy.LastRunUtc = start;
            copy.LastResult = SessionResult.Success;
        }

        offsite.TotalBytes = 10 * DemoCompany.TiB;
        offsite.FreeBytes = 10 * DemoCompany.TiB - used;

        // The quota's daily samples, for the growth on Home.
        var zone = TimeZoneInfo.FindSystemTimeZoneById(DemoCompany.TimeZone);
        var copies = db.RestorePoints.Local.Where(p => p.RepositoryId == offsite.Id).ToList();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        for (var day = today.AddDays(-14); day <= today; day = day.AddDays(1))
        {
            var until = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(day.AddDays(1).ToDateTime(TimeOnly.MinValue), zone), TimeSpan.Zero);
            var stored = copies.Where(p => p.CreatedUtc < until).Sum(p => p.NewStoredBytes);
            db.RepositorySpaceSamples.Add(new RepositorySpaceSampleEntity
            {
                RepositoryId = offsite.Id,
                Day = day,
                TotalBytes = offsite.TotalBytes.Value,
                FreeBytes = offsite.TotalBytes.Value - stored,
                SampledUtc = until.AddMinutes(-1),
            });
        }
        await db.SaveChangesAsync(ct);
    }
}
