using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;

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
        return EffectiveVmSettings.For(job.VmDefaults(), null, vm.WithMemory, memoryKeepsGuest);
    }

    /// <summary>What applies to the VM with this id in the job; the job's own values if the VM is no longer in it.</summary>
    public static EffectiveVmSettings SettingsFor(this BackupJob job, string vmNativeId)
    {
        ArgumentNullException.ThrowIfNull(job);
        return job.Objects.FirstOrDefault(o => o.NativeId == vmNativeId) is { } vm ? job.SettingsFor(vm) : EffectiveVmSettings.For(job.VmDefaults(), null);
    }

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
}
