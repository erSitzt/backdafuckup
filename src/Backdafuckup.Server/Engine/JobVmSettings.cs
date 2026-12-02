using System.Linq.Expressions;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Engine;

/// <summary>
/// A VM's settings in its job, from <see cref="EffectiveVmSettings"/>: every place that backs up a VM, takes its SQL
/// Server backups or shows them reads them from here instead of from the job.
/// </summary>
public static class JobVmSettings
{
    /// <summary>The job's own values that its VMs can differ from.</summary>
    public static JobVmDefaults VmDefaults(this BackupJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return new(
            job.GuestProcessing,
            job.GuestFailurePolicy.ToString(),
            job.GuestProcessingMode.ToString(),
            job.GuestCredentialId,
            job.SqlCredentialId,
            job.SqlSnapshotCopyOnly,
            job.SqlBackup.Enabled,
            job.SqlBackup.LogIntervalMinutes,
            job.SqlBackup.ExcludedDatabases);
    }

    /// <summary>What applies to <paramref name="vm"/> in <paramref name="job"/>.</summary>
    /// <param name="memoryKeepsGuest">A snapshot with memory still freezes the guest (<see cref="EngineOptions.CheckpointWithVss"/>).</param>
    public static EffectiveVmSettings SettingsFor(this BackupJob job, BackupJobObject vm, bool memoryKeepsGuest = false)
    {
        ArgumentNullException.ThrowIfNull(vm);
        return EffectiveVmSettings.For(job.VmDefaults(), vm.Settings.ToDto(), vm.WithMemory, memoryKeepsGuest);
    }

    /// <summary>The settings in which the VM differs from its job.</summary>
    public static IReadOnlyList<VmDeviation> DeviationsOf(this BackupJob job, BackupJobObject vm)
    {
        ArgumentNullException.ThrowIfNull(vm);
        return EffectiveVmSettings.Deviations(job.VmDefaults(), vm.Settings.ToDto());
    }

    /// <summary>The VM's own settings as the API shows them; null if it has none.</summary>
    public static JobObjectSettingsDto? ToDto(this JobObjectSettings? settings)
    {
        if (settings is null)
        {
            return null;
        }

        var dto = new JobObjectSettingsDto
        {
            GuestProcessing = settings.GuestProcessing,
            GuestFailurePolicy = settings.GuestFailurePolicy?.ToString(),
            GuestProcessingMode = settings.GuestProcessingMode?.ToString(),
            GuestCredentialId = settings.GuestCredentialId,
            SqlCredentialId = settings.SqlCredentialId,
            SqlSnapshotCopyOnly = settings.SqlSnapshotCopyOnly,
            SqlLogBackup = settings.SqlLogBackup,
            SqlLogIntervalMinutes = settings.SqlLogIntervalMinutes,
            SqlExcludedDatabases = settings.SqlExcludedDatabases,
            Disks = settings.Disks is { } disks and not DiskSelection.All ? disks.ToString() : null,
            ExcludedDisks = settings.Disks == DiskSelection.Exclude ? settings.ExcludedDisks?.Select(d => new JobExcludedDiskDto(d.Key, d.SourceDiskId, d.Name, d.CapacityBytes)).ToList() : null,
        };
        return dto.IsEmpty ? null : dto;
    }

    /// <summary>
    /// The settings to store from the API's (validated before): guest processing only when off, names of excluded
    /// databases trimmed and each once, unknown values dropped.
    /// </summary>
    public static JobObjectSettings ToEntity(this JobObjectSettingsDto? dto)
    {
        if (dto is null)
        {
            return new();
        }

        var excluded = (dto.SqlExcludedDatabases ?? []).Select(d => d.Trim()).Where(d => d.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var disks = ParseEnum<DiskSelection>(dto.Disks);
        var excludedDisks = disks == DiskSelection.Exclude
            ? (dto.ExcludedDisks ?? []).Where(d => !string.IsNullOrWhiteSpace(d.SourceDiskId)).DistinctBy(d => d.SourceDiskId, StringComparer.OrdinalIgnoreCase)
                .Select(d => new JobExcludedDisk(d.Key.Trim(), d.SourceDiskId.Trim(), d.Name, d.CapacityBytes)).ToList()
            : [];
        if (disks == DiskSelection.Exclude && excludedDisks.Count == 0)
        {
            disks = null;
        }

        return new()
        {
            GuestProcessing = dto.GuestProcessing == false ? false : null,
            GuestFailurePolicy = ParseEnum<GuestFailurePolicy>(dto.GuestFailurePolicy),
            GuestProcessingMode = ParseEnum<GuestProcessingMode>(dto.GuestProcessingMode),
            GuestCredentialId = dto.GuestCredentialId,
            SqlCredentialId = dto.SqlCredentialId,
            SqlSnapshotCopyOnly = dto.SqlSnapshotCopyOnly,
            SqlLogBackup = dto.SqlLogBackup,
            SqlLogIntervalMinutes = dto.SqlLogIntervalMinutes,
            SqlExcludedDatabases = excluded.Count > 0 ? excluded : null,
            Disks = disks is DiskSelection.All ? null : disks,
            ExcludedDisks = excludedDisks.Count > 0 ? excludedDisks : null,
        };
    }

    /// <summary>
    /// The disks the backup of a VM leaves out, for its request; null: none. The disks belong to the VM: the job has no
    /// setting of its own for them.
    /// </summary>
    public static Core.Hypervisor.VmDiskSelection? DisksToRead(this BackupJobObject vm)
    {
        ArgumentNullException.ThrowIfNull(vm);
        return vm.Settings.Disks switch
        {
            DiskSelection.SystemOnly => new(true, []),
            DiskSelection.Exclude when vm.Settings.ExcludedDisks is { Count: > 0 } disks =>
                new(false, [.. disks.Select(d => new Core.Hypervisor.VmDiskRef(d.Key, d.SourceDiskId, d.Name, d.CapacityBytes))]),
            _ => null,
        };
    }

    /// <summary>A value of <typeparamref name="T"/> by name (any case, not a number); null for none or an unknown one.</summary>
    public static T? ParseEnum<T>(string? value)
        where T : struct, Enum =>
        value is not null && !int.TryParse(value, out _) && Enum.TryParse<T>(value, true, out var parsed) ? parsed : null;

    /// <summary>What applies to the VM with this id in the job; the job's own values if the VM is no longer in it.</summary>
    public static EffectiveVmSettings SettingsFor(this BackupJob job, string vmNativeId)
    {
        ArgumentNullException.ThrowIfNull(job);
        return job.Objects.FirstOrDefault(o => o.NativeId == vmNativeId) is { } vm ? job.SettingsFor(vm) : EffectiveVmSettings.For(job.VmDefaults(), null);
    }

    /// <summary>
    /// Jobs in which a VM can have SQL Server log backups (the job's switch, or a VM that turns them on), for the query;
    /// <see cref="SqlLogBackupVms"/> then says which VMs.
    /// </summary>
    public static Expression<Func<BackupJob, bool>> MayHaveSqlLogBackups { get; } = j => j.SqlBackup.Enabled || j.Objects.Any(o => o.Settings.SqlLogBackup == true);

    /// <summary>Whether the VM with this id is in the job and has SQL Server log backups there.</summary>
    public static bool HasSqlLogBackup(this BackupJob job, string vmNativeId) => job.SqlLogBackupVms().Any(o => o.NativeId == vmNativeId);

    /// <summary>The VMs of the job that have SQL Server log backups, in the job's order.</summary>
    public static IEnumerable<BackupJobObject> SqlLogBackupVms(this BackupJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return job.Objects.OrderBy(o => o.Order).Where(o => job.SettingsFor(o).SqlLogBackup);
    }

    /// <summary>Whether any VM of the job has SQL Server log backups.</summary>
    public static bool AnySqlLogBackup(this BackupJob job) => job.SqlLogBackupVms().Any();

    public static bool FailsVm(this EffectiveVmSettings settings) =>
        string.Equals(settings.GuestFailurePolicy, nameof(GuestFailurePolicy.FailVm), StringComparison.OrdinalIgnoreCase);

    public static bool UsesSqlSnapshot(this EffectiveVmSettings settings) =>
        string.Equals(settings.GuestProcessingMode, nameof(GuestProcessingMode.SqlSnapshot), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The deviations in words for the session log, e.g. "on a guest processing failure: fail the VM, SQL Server account
    /// 'sql-backup'"; credentials by their user name.
    /// </summary>
    public static async Task<string> DescribeAsync(IReadOnlyList<VmDeviation> deviations, AppDbContext db, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(deviations);
        ArgumentNullException.ThrowIfNull(db);
        var ids = deviations.Where(d => d.Setting is EffectiveVmSettings.Settings.GuestCredential or EffectiveVmSettings.Settings.SqlCredential)
            .Select(d => Guid.TryParse(d.Value, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).ToList();
        var names = ids.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Credentials.AsNoTracking().Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Username, cancellationToken).ConfigureAwait(false);
        string Account(string value) => Guid.TryParse(value, out var id) && names.TryGetValue(id, out var name) ? $"'{name}'" : $"{value} (no longer stored)";

        return string.Join(", ", deviations.Select(d => d.Setting switch
        {
            EffectiveVmSettings.Settings.GuestProcessing => "guest processing off",
            EffectiveVmSettings.Settings.GuestFailurePolicy => "on a guest processing failure: " +
                (string.Equals(d.Value, nameof(GuestFailurePolicy.FailVm), StringComparison.OrdinalIgnoreCase) ? "fail the VM" : "crash-consistent with a warning"),
            EffectiveVmSettings.Settings.GuestProcessingMode => "guest processing with " +
                (string.Equals(d.Value, nameof(GuestProcessingMode.SqlSnapshot), StringComparison.OrdinalIgnoreCase) ? "the SQL Server snapshot" : "VSS"),
            EffectiveVmSettings.Settings.GuestCredential => $"agent installation with {Account(d.Value)}",
            EffectiveVmSettings.Settings.SqlCredential => $"SQL Server account {Account(d.Value)}",
            EffectiveVmSettings.Settings.SqlSnapshotCopyOnly => $"copy-only {d.Value}",
            EffectiveVmSettings.Settings.SqlLogBackup => $"SQL Server log backups {d.Value}",
            EffectiveVmSettings.Settings.SqlLogInterval => $"log backups every {d.Value} minutes",
            EffectiveVmSettings.Settings.SqlExcludedDatabases => $"log backups also leave out {d.Value}",
            EffectiveVmSettings.Settings.SystemDiskOnly => "only the system disk",
            EffectiveVmSettings.Settings.ExcludedDisks => $"leaves out the disks {d.Value}",
            _ => $"{d.Setting} {d.Value}",
        }));
    }
}
