using Backdafuckup.Core.Repository;
using Backdafuckup.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Demo;

/// <summary>
/// The SQL catalog of the two SQL Server VMs: their databases, the nightly snapshot fulls (in the VMs' restore points)
/// and log backups every 15 minutes, in one unbroken log chain per database, so every second of the fortnight can be
/// restored to. One database runs in the SIMPLE recovery model and has no log backups, as is common for reporting.
/// </summary>
internal static class DemoSql
{
    private static readonly IReadOnlyList<(string Vm, string Name, string Model, long SizeMiB, long LogMiBPerHour)> Databases =
    [
        ("sql-01", "ERP", "FULL", 182_000, 410),
        ("sql-01", "ERP_Archive", "FULL", 96_000, 12),
        ("sql-01", "Reporting", "SIMPLE", 54_000, 0),
        ("sql-02", "CRM", "FULL", 71_000, 160),
        ("sql-02", "Intranet", "FULL", 18_500, 35),
        ("sql-02", "Timesheets", "FULL", 6_200, 22),
    ];

    private const string Instance = "MSSQLSERVER";

    private const string Version = "16.0.4165.4";

    private static readonly TimeSpan LogInterval = TimeSpan.FromMinutes(15);

    public static async Task WriteAsync(DemoInstance demo, CancellationToken ct)
    {
        await using var db = await demo.CatalogAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var job = await db.Jobs.SingleAsync(j => j.Name == DemoCompany.Jobs.Sql, ct);
        var points = await db.RestorePoints.Where(p => p.JobId == job.Id).OrderBy(p => p.CreatedUtc).ToListAsync(ct);
        var random = new Random(1433);
        var offset = (int)TimeZoneInfo.FindSystemTimeZoneById(DemoCompany.TimeZone).GetUtcOffset(now).TotalMinutes;

        foreach (var vm in Databases.Select(d => d.Vm).Distinct())
        {
            var vmPoints = points.Where(p => p.VmName == vm).ToList();
            var first = vmPoints[0].CreatedUtc;

            // One log backup run per 15 minutes for all databases of the VM: one SQL backup object each.
            var runs = new List<SqlBackupEntity>();
            for (var at = Align(first.AddMinutes(10)); at < now.AddMinutes(-2); at += LogInterval)
            {
                runs.Add(new SqlBackupEntity
                {
                    Id = Guid.CreateVersion7(at),
                    RepositoryId = job.RepositoryId,
                    JobId = job.Id,
                    PlatformId = vmPoints[0].PlatformId,
                    VmNativeId = vmPoints[0].VmNativeId,
                    VmName = vm,
                    Instance = Instance,
                    Kind = SqlBackupKind.Log,
                    State = SqlBackupState.Available,
                    CreatedUtc = at.AddSeconds(4),
                });
            }

            foreach (var (_, name, model, sizeMiB, logMiB) in Databases.Where(d => d.Vm == vm))
            {
                var database = new SqlDatabaseEntity
                {
                    PlatformId = vmPoints[0].PlatformId,
                    VmNativeId = vmPoints[0].VmNativeId,
                    VmName = vm,
                    Instance = Instance,
                    Name = name,
                    FamilyGuid = Guid.NewGuid(),
                    DatabaseGuid = Guid.NewGuid(),
                    RecoveryForkGuid = Guid.NewGuid(),
                    RecoveryModel = model,
                    ProductVersion = Version,
                    JobId = job.Id,
                    ChainState = model == "SIMPLE" ? SqlChainState.Simple : SqlChainState.Ok,
                    ChainReason = model == "SIMPLE" ? "The database uses the SIMPLE recovery model: it is restored to its full backups only." : null,
                    FirstSeenUtc = first,
                    LastSeenUtc = now.AddMinutes(-3),
                };
                db.SqlDatabases.Add(database);

                // The log sequence numbers grow with the log written; each log backup starts where the previous one ended.
                var lsn = 41_000_000_012_300_001m + random.Next(1000, 9000) * 1_000_000_000m;
                var logs = new List<(DateTimeOffset Start, DateTimeOffset End, decimal First, decimal Last)>();
                var previous = first.AddMinutes(-15);
                if (model != "SIMPLE")
                {
                    foreach (var run in runs)
                    {
                        var start = run.CreatedUtc.AddSeconds(-3);
                        var grown = 1_000_000_000m + (decimal)(logMiB * (0.4 + random.NextDouble()) * 1_000_000);
                        logs.Add((previous, start, lsn, lsn + grown));
                        var bytes = (long)(logMiB / 4.0 * (0.4 + random.NextDouble()) * (1 << 20)) + (64 << 10);
                        db.SqlBackupSets.Add(new SqlBackupSetEntity
                        {
                            SqlDatabaseId = database.Id,
                            Kind = SqlBackupSetKind.Log,
                            RepositoryId = job.RepositoryId,
                            SqlBackupId = run.Id,
                            FileKey = $"{Instance}/{name}/{start.UtcDateTime:yyyyMMddTHHmmssZ}.trn",
                            FileName = $"{name}_{start.UtcDateTime:yyyyMMdd_HHmmss}.trn",
                            BackupSetUuid = Guid.NewGuid(),
                            FirstLsn = lsn,
                            LastLsn = lsn + grown,
                            CheckpointLsn = lsn,
                            DatabaseGuid = database.DatabaseGuid,
                            FirstRecoveryForkGuid = database.RecoveryForkGuid,
                            LastRecoveryForkGuid = database.RecoveryForkGuid,
                            StartUtc = start.AddSeconds(-1),
                            FinishUtc = start,
                            UtcOffsetMinutes = offset,
                            Size = bytes,
                            ProductVersion = Version,
                            JobId = job.Id,
                            CreatedUtc = run.CreatedUtc,
                        });
                        run.FileCount++;
                        run.Bytes += bytes;
                        run.NewStoredBytes += bytes / 3;
                        lsn += grown;
                        previous = start;
                    }

                    database.LastLogUtc = logs[^1].End;
                }

                // The nightly snapshot full: its last LSN lies inside the log backup that follows it.
                foreach (var point in vmPoints)
                {
                    var during = logs.FirstOrDefault(l => l.Start < point.CreatedUtc && point.CreatedUtc <= l.End);
                    var last = during == default ? lsn + 5_000_000m : during.First + (during.Last - during.First) / 2;
                    db.SqlBackupSets.Add(new SqlBackupSetEntity
                    {
                        SqlDatabaseId = database.Id,
                        Kind = SqlBackupSetKind.SnapshotFull,
                        RepositoryId = job.RepositoryId,
                        RestorePointId = point.Id,
                        BackupSetUuid = Guid.NewGuid(),
                        FirstLsn = last - 2_000_000m,
                        LastLsn = last,
                        CheckpointLsn = last - 2_000_000m,
                        DatabaseBackupLsn = last - 2_000_000m,
                        DatabaseGuid = database.DatabaseGuid,
                        FirstRecoveryForkGuid = database.RecoveryForkGuid,
                        LastRecoveryForkGuid = database.RecoveryForkGuid,
                        StartUtc = point.CreatedUtc.AddSeconds(-2),
                        FinishUtc = point.CreatedUtc,
                        UtcOffsetMinutes = offset,
                        Size = sizeMiB << 20,
                        Files =
                        [
                            new(1, name, $@"D:\SQLData\{name}.mdf", "ROWS", (sizeMiB << 20) * 9 / 10),
                            new(2, name + "_log", $@"L:\SQLLogs\{name}_log.ldf", "LOG", (sizeMiB << 20) / 10),
                        ],
                        ProductVersion = Version,
                        JobId = job.Id,
                        SessionId = point.SessionId,
                        CreatedUtc = point.CreatedUtc,
                    });
                    database.LastFullUtc = point.CreatedUtc;
                }
            }

            db.SqlBackups.AddRange(runs);
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>The next quarter hour.</summary>
    private static DateTimeOffset Align(DateTimeOffset time)
    {
        var quarter = TimeSpan.FromMinutes(15).Ticks;
        return new DateTimeOffset((time.UtcTicks + quarter - 1) / quarter * quarter, TimeSpan.Zero);
    }
}
