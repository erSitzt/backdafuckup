using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Backdafuckup.Agent.Protocol;
using Backdafuckup.Core.Repository;
using Backdafuckup.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Sql;

/// <summary>
/// Writes backup sets into the SQL catalog (<c>sql_databases</c>, <c>sql_backup_sets</c>): the snapshot fulls of a
/// restore point, the databases a VSS freeze made consistent in one, and the files of a SQL backup object. Recording is idempotent (<c>backup_set_uuid</c> is unique), so
/// a commit, an import and the backfill may meet the same set.
/// </summary>
/// <summary>A SQL Server backup object recorded as a copy: the copy job, the object it copied, the copy session.</summary>
public sealed record SqlBackupCopy(Guid CopyJobId, Guid SourceId, Guid SessionId);

public static class SqlBackupCatalog
{
    /// <summary>Records the databases a restore point's SQL Server snapshot recorded in msdb as snapshot fulls.</summary>
    /// <param name="repositoryId">Where the point is now, when it may differ from its (tracked) row's value: pinned after a scale-out move.</param>
    public static async Task RecordSnapshotAsync(AppDbContext db, RestorePointEntity point, IReadOnlyList<SqlSnapshotInstance> instances, DateTimeOffset now, CancellationToken cancellationToken, Guid? repositoryId = null)
    {
        foreach (var instance in instances)
        {
            foreach (var database in instance.Databases.Where(d => d.State == SqlSnapshotStates.Recorded))
            {
                var facts = database.BackupSet;
                if (facts is null && (database.LastLsn is null || database.FirstLsn is null))
                {
                    continue;
                }

                var family = facts is not null && Guid.TryParse(facts.FamilyGuid, out var parsedFamily) ? parsedFamily : Guid.Empty;
                // A copy's snapshot fulls are the original's (same uuid), recorded for its copy job.
                var uuid = facts is not null && Guid.TryParse(facts.BackupSetUuid, out var parsedUuid) ? parsedUuid : Derived(point.CopiedFromId ?? point.Id, instance.Name, database.Name);
                var times = facts is not null ? Times(facts) : (Start: point.CreatedUtc, Finish: point.CreatedUtc, Offset: (int?)null);
                var row = await DatabaseAsync(db, point.PlatformId, point.VmNativeId, point.VmName, instance.Name, database.Name, family, point.JobId, now, cancellationToken).ConfigureAwait(false);
                row.RecoveryModel = database.RecoveryModel ?? row.RecoveryModel;
                row.ProductVersion = instance.ProductVersion ?? row.ProductVersion;
                if (await ExistsAsync(db, uuid, point.CopyJobId, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }

                var set = new SqlBackupSetEntity
                {
                    SqlDatabaseId = row.Id,
                    Kind = SqlBackupSetKind.SnapshotFull,
                    RepositoryId = repositoryId ?? point.RepositoryId,
                    RestorePointId = point.Id,
                    BackupSetUuid = uuid,
                    FirstLsn = Lsn(facts?.FirstLsn ?? database.FirstLsn!),
                    LastLsn = Lsn(facts?.LastLsn ?? database.LastLsn!),
                    CheckpointLsn = Lsn(facts?.CheckpointLsn ?? database.CheckpointLsn ?? database.FirstLsn!),
                    DatabaseBackupLsn = OptionalLsn(facts?.DatabaseBackupLsn ?? database.DatabaseBackupLsn),
                    DatabaseGuid = Optional(facts?.DatabaseGuid),
                    FirstRecoveryForkGuid = Optional(facts?.FirstRecoveryForkGuid),
                    LastRecoveryForkGuid = Optional(facts?.LastRecoveryForkGuid),
                    ForkPointLsn = OptionalLsn(facts?.ForkPointLsn),
                    StartUtc = times.Start,
                    FinishUtc = times.Finish,
                    UtcOffsetMinutes = times.Offset,
                    IsCopyOnly = facts?.IsCopyOnly ?? database.CopyOnly ?? true,
                    Position = facts?.Position ?? database.Position ?? 1,
                    Size = facts?.BackupSize ?? 0,
                    ProductVersion = instance.ProductVersion,
                    JobId = point.JobId,
                    CopyJobId = point.CopyJobId,
                    SessionId = point.SessionId,
                    CreatedUtc = now,
                };
                db.SqlBackupSets.Add(set);
                Seen(row, set, now);
            }
        }

        point.SqlBackupSetsRecorded = true;
    }

    /// <summary>
    /// Records the user databases a VSS freeze made application-consistent in a restore point, restorable and publishable
    /// at <paramref name="snapshotUtc"/> (the restore point's files are attached; no log backup continues them).
    /// Crash-consistent databases and the system databases stay out.
    /// </summary>
    /// <param name="repositoryId">Where the point is now, when it may differ from its (tracked) row's value: pinned after a scale-out move.</param>
    public static async Task RecordVssAsync(
        AppDbContext db, RestorePointEntity point, StoredGuestMetadata guest, DateTimeOffset snapshotUtc, DateTimeOffset now, CancellationToken cancellationToken, Guid? repositoryId = null)
    {
        foreach (var database in guest.SqlDatabases.Where(d => d.Consistency == "application" && d.InBackup != false && !SqlSystemDatabases.Contains(d.Database)))
        {
            // A copy's sets are the original's (same uuid), recorded for its copy job.
            var uuid = Derived(point.CopiedFromId ?? point.Id, database.Instance, database.Database, "vss");
            var row = await DatabaseAsync(db, point.PlatformId, point.VmNativeId, point.VmName, database.Instance, database.Database, Guid.Empty, point.JobId, now, cancellationToken)
                .ConfigureAwait(false);
            if (await ExistsAsync(db, uuid, point.CopyJobId, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            var set = new SqlBackupSetEntity
            {
                SqlDatabaseId = row.Id,
                Kind = SqlBackupSetKind.VssFull,
                RepositoryId = repositoryId ?? point.RepositoryId,
                RestorePointId = point.Id,
                BackupSetUuid = uuid,
                StartUtc = snapshotUtc,
                FinishUtc = snapshotUtc,
                IsCopyOnly = true,
                JobId = point.JobId,
                CopyJobId = point.CopyJobId,
                SessionId = point.SessionId,
                CreatedUtc = now,
            };
            db.SqlBackupSets.Add(set);
            Seen(row, set, now);
        }

        point.SqlBackupSetsRecorded = true;
    }

    /// <summary>
    /// Records what a restore point holds of SQL Server databases: the snapshot fulls of its SQL Server snapshot, or the
    /// databases a VSS freeze made consistent. For a VSS restore point of an older version without the snapshot's time,
    /// the start of the VM's backup task stands in (the freeze followed within moments), else the restore point's time.
    /// </summary>
    public static async Task RecordRestorePointAsync(
        AppDbContext db, RestorePointEntity point, IRestorePointReader reader, DateTimeOffset now, CancellationToken cancellationToken, Guid? repositoryId = null)
    {
        var snapshot = await StoredSqlSnapshot.ReadAsync(reader, cancellationToken).ConfigureAwait(false);
        if (snapshot is { Instances.Count: > 0 } || reader.Manifest.Guest is null)
        {
            await RecordSnapshotAsync(db, point, snapshot?.Instances ?? [], now, cancellationToken, repositoryId).ConfigureAwait(false);
            return;
        }

        var guest = await StoredGuestMetadata.ReadAsync(reader, cancellationToken).ConfigureAwait(false) ?? new StoredGuestMetadata();
        var at = guest.SnapshotUtc;
        if (at is null && guest.SqlDatabases.Count > 0)
        {
            var backedUp = point.CopiedFromId ?? point.Id;
            at = await db.SessionTasks.Where(t => t.RestorePointId == backedUp && t.StartedUtc != null)
                .OrderByDescending(t => t.StartedUtc).Select(t => t.StartedUtc).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        }

        await RecordVssAsync(db, point, guest, at ?? point.CreatedUtc, now, cancellationToken, repositoryId).ConfigureAwait(false);
    }

    /// <summary>Records the object and every file of a SQL backup object (after its commit or when importing a repository).</summary>
    /// <param name="copy">For a copy a copy job made: the copy job, the object copied and the copy session; the copy belongs to no backup job.</param>
    public static async Task<SqlBackupEntity> RecordSqlBackupAsync(
        AppDbContext db, Guid repositoryId, SqlBackupInfo info, DateTimeOffset now, CancellationToken cancellationToken, long newStoredBytes = 0, SqlBackupCopy? copy = null)
    {
        var manifest = info.Manifest;
        var entity = await db.SqlBackups.FindAsync([manifest.SqlBackupId], cancellationToken).ConfigureAwait(false);
        if (entity is null)
        {
            entity = new SqlBackupEntity
            {
                Id = manifest.SqlBackupId,
                RepositoryId = repositoryId,
                JobId = copy is null && manifest.Job is { } job && await db.Jobs.AnyAsync(j => j.Id == job.Id, cancellationToken).ConfigureAwait(false) ? job.Id : null,
                CopyJobId = copy?.CopyJobId,
                CopiedFromId = copy?.SourceId,
                SessionId = copy?.SessionId ?? manifest.SessionId,
                PlatformId = manifest.Source.PlatformId,
                VmNativeId = manifest.Source.VmId,
                VmName = manifest.Source.VmName,
                Instance = manifest.Instance,
                Kind = manifest.Kind,
                State = SqlBackupState.Available,
                CreatedUtc = manifest.CreatedUtc,
                ManifestPath = info.Path,
                FileCount = manifest.Files.Count,
                Bytes = manifest.Files.Sum(f => f.Length),
                NewStoredBytes = newStoredBytes,
            };
            db.SqlBackups.Add(entity);
        }

        entity.ImmutableUntilUtc = manifest.ImmutableUntilUtc;

        var kind = manifest.Kind switch
        {
            SqlBackupKind.Log => SqlBackupSetKind.Log,
            SqlBackupKind.Full => SqlBackupSetKind.NativeFull,
            _ => SqlBackupSetKind.SystemFull,
        };
        foreach (var file in manifest.Files)
        {
            var set = file.BackupSet;
            var row = await DatabaseAsync(db, manifest.Source.PlatformId, manifest.Source.VmId, manifest.Source.VmName, manifest.Instance, file.Database, set.FamilyGuid, entity.JobId, now, cancellationToken)
                .ConfigureAwait(false);
            row.RecoveryModel = set.RecoveryModel ?? row.RecoveryModel;
            row.ProductVersion = manifest.ProductVersion ?? row.ProductVersion;
            if (await ExistsAsync(db, set.BackupSetUuid, copy?.CopyJobId, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            var entry = new SqlBackupSetEntity
            {
                SqlDatabaseId = row.Id,
                Kind = kind,
                RepositoryId = repositoryId,
                SqlBackupId = manifest.SqlBackupId,
                FileKey = file.Key,
                FileName = file.FileName,
                BackupSetUuid = set.BackupSetUuid,
                FirstLsn = set.FirstLsn,
                LastLsn = set.LastLsn,
                CheckpointLsn = set.CheckpointLsn,
                DatabaseBackupLsn = set.DatabaseBackupLsn,
                DatabaseGuid = set.DatabaseGuid,
                FirstRecoveryForkGuid = set.FirstRecoveryForkGuid,
                LastRecoveryForkGuid = set.LastRecoveryForkGuid,
                ForkPointLsn = set.ForkPointLsn,
                StartUtc = set.StartUtc,
                FinishUtc = set.FinishUtc,
                UtcOffsetMinutes = set.UtcOffsetMinutes,
                IsCopyOnly = set.IsCopyOnly,
                Position = set.Position,
                Files = set.Files is { } files ? [.. files] : null,
                Size = file.Length,
                Sha256 = file.Sha256,
                ProductVersion = manifest.ProductVersion,
                JobId = entity.JobId,
                CopyJobId = copy?.CopyJobId,
                SessionId = copy?.SessionId ?? manifest.SessionId,
                CreatedUtc = now,
            };
            db.SqlBackupSets.Add(entry);
            Seen(row, entry, now);
        }

        return entity;
    }

    /// <summary>The catalog form of an agent's backup set (UTC times from SQL Server's local time and offset).</summary>
    public static SqlBackupSet ToBackupSet(SqlBackupSetFacts facts)
    {
        var (start, finish, offset) = Times(facts);
        return new SqlBackupSet
        {
            BackupSetUuid = Guid.Parse(facts.BackupSetUuid),
            Type = facts.Type,
            FirstLsn = Lsn(facts.FirstLsn),
            LastLsn = Lsn(facts.LastLsn),
            CheckpointLsn = Lsn(facts.CheckpointLsn),
            DatabaseBackupLsn = OptionalLsn(facts.DatabaseBackupLsn),
            FamilyGuid = Guid.Parse(facts.FamilyGuid),
            DatabaseGuid = Guid.Parse(facts.DatabaseGuid),
            FirstRecoveryForkGuid = Optional(facts.FirstRecoveryForkGuid),
            LastRecoveryForkGuid = Optional(facts.LastRecoveryForkGuid),
            ForkPointLsn = OptionalLsn(facts.ForkPointLsn),
            StartUtc = start,
            FinishUtc = finish,
            UtcOffsetMinutes = offset,
            IsCopyOnly = facts.IsCopyOnly,
            Position = facts.Position,
            RecoveryModel = facts.RecoveryModel,
            BackupSize = facts.BackupSize,
            CompressedBackupSize = facts.CompressedBackupSize,
            Files = facts.Files?.Select(f => new SqlBackupSetFile(f.FileId, f.LogicalName, f.PhysicalName, f.Type, f.SizeBytes)).ToList(),
        };
    }

    /// <summary>
    /// Start and finish in UTC: SQL Server records local time with its offset in 15-minute steps (spike 2e). Without an
    /// offset the times are taken as UTC and the offset stays unknown, so no STOPAT is computed from them.
    /// </summary>
    internal static (DateTimeOffset Start, DateTimeOffset Finish, int? Offset) Times(SqlBackupSetFacts facts)
    {
        int? offset = facts.TimeZone is { } quarters ? quarters * 15 : null;
        var span = TimeSpan.FromMinutes(offset ?? 0);
        DateTimeOffset Parse(string local) =>
            new DateTimeOffset(DateTime.SpecifyKind(DateTime.Parse(local, CultureInfo.InvariantCulture, DateTimeStyles.None), DateTimeKind.Unspecified), span).ToUniversalTime();
        return (Parse(facts.Start), Parse(facts.Finish), offset);
    }

    internal static decimal Lsn(string text) => decimal.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);

    private static decimal? OptionalLsn(string? text) => string.IsNullOrEmpty(text) ? null : Lsn(text);

    private static Guid? Optional(string? text) => Guid.TryParse(text, out var value) ? value : null;

    /// <summary>
    /// A stable id for a database's set in a restore point without a backup set uuid: snapshot fulls recorded before the
    /// uuid was read, and databases frozen by VSS (<paramref name="kind"/> "vss").
    /// </summary>
    private static Guid Derived(Guid restorePointId, string instance, string database, string? kind = null) =>
        new(MD5.HashData(Encoding.UTF8.GetBytes($"{restorePointId:N}/{instance}/{database}{(kind is null ? string.Empty : "/" + kind)}".ToUpperInvariant())));

    /// <summary>Whether the set is recorded already: among the originals, or among one copy job's copies.</summary>
    private static async Task<bool> ExistsAsync(AppDbContext db, Guid uuid, Guid? copyJobId, CancellationToken cancellationToken) =>
        db.SqlBackupSets.Local.Any(s => s.BackupSetUuid == uuid && s.CopyJobId == copyJobId)
        || await db.SqlBackupSets.AnyAsync(s => s.BackupSetUuid == uuid && s.CopyJobId == copyJobId, cancellationToken).ConfigureAwait(false);

    private static void Seen(SqlDatabaseEntity row, SqlBackupSetEntity set, DateTimeOffset now)
    {
        row.LastSeenUtc = now;
        row.DatabaseGuid = set.DatabaseGuid ?? row.DatabaseGuid;
        row.RecoveryForkGuid = set.LastRecoveryForkGuid ?? row.RecoveryForkGuid;
        if (set.Kind == SqlBackupSetKind.Log)
        {
            row.LastLogUtc = Max(row.LastLogUtc, set.FinishUtc);
        }
        else if (set.Kind != SqlBackupSetKind.SystemFull)
        {
            row.LastFullUtc = Max(row.LastFullUtc, set.FinishUtc);
        }
    }

    private static DateTimeOffset Max(DateTimeOffset? a, DateTimeOffset b) => a is { } value && value > b ? value : b;

    /// <summary>
    /// The catalog row of a database. A known <paramref name="family"/> adopts a row that only older restore points
    /// knew (empty family); an unknown one uses the row seen last under that name.
    /// </summary>
    internal static async Task<SqlDatabaseEntity> DatabaseAsync(
        AppDbContext db, string platformId, string vmNativeId, string vmName, string instance, string name, Guid family, Guid? jobId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        bool Matches(SqlDatabaseEntity d) =>
            d.PlatformId == platformId && d.VmNativeId == vmNativeId
            && string.Equals(d.Instance, instance, StringComparison.OrdinalIgnoreCase) && string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase);

        var candidates = db.SqlDatabases.Local.Where(Matches).ToList();
        candidates.AddRange((await db.SqlDatabases
                .Where(d => d.PlatformId == platformId && d.VmNativeId == vmNativeId && d.Instance == instance && d.Name == name)
                .ToListAsync(cancellationToken).ConfigureAwait(false))
            .Where(d => !candidates.Contains(d)));

        var row = family != Guid.Empty
            ? candidates.FirstOrDefault(d => d.FamilyGuid == family) ?? candidates.FirstOrDefault(d => d.FamilyGuid == Guid.Empty)
            : candidates.OrderByDescending(d => d.LastSeenUtc).FirstOrDefault();
        if (row is null)
        {
            row = new SqlDatabaseEntity
            {
                PlatformId = platformId,
                VmNativeId = vmNativeId,
                VmName = vmName,
                Instance = instance,
                Name = name,
                FamilyGuid = family,
                JobId = jobId,
                FirstSeenUtc = now,
                LastSeenUtc = now,
            };
            db.SqlDatabases.Add(row);
        }

        if (row.FamilyGuid == Guid.Empty && family != Guid.Empty)
        {
            row.FamilyGuid = family;
        }

        row.VmName = vmName;
        row.JobId = jobId ?? row.JobId;
        return row;
    }
}
