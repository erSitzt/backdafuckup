using System.Text.Json.Serialization;

namespace Backdafuckup.Contracts;

/// <summary>
/// The settings of one VM in a backup job that differ from the job's. Every field left null follows the job, so a VM
/// without settings of its own is backed up exactly as the job says.
/// </summary>
public sealed record JobObjectSettingsDto
{
    /// <summary>
    /// False: no guest processing for this VM. The job's switch turns guest processing on for the job; a VM can only turn
    /// it off, so true means the same as null.
    /// </summary>
    public bool? GuestProcessing { get; init; }

    /// <summary><see cref="GuestFailurePolicies"/>.</summary>
    public string? GuestFailurePolicy { get; init; }

    /// <summary><see cref="GuestProcessingModes"/>.</summary>
    public string? GuestProcessingMode { get; init; }

    /// <summary>Windows credentials to install the agent in this VM where it is missing.</summary>
    public Guid? GuestCredentialId { get; init; }

    /// <summary>The account the agent uses for SQL Server in this VM (snapshot and log backups).</summary>
    public Guid? SqlCredentialId { get; init; }

    /// <summary>SQL Server snapshot: copy-only backups for this VM.</summary>
    public bool? SqlSnapshotCopyOnly { get; init; }

    /// <summary>SQL Server log backups in this VM; true also when the job has them off (on the job's full and system schedules).</summary>
    public bool? SqlLogBackup { get; init; }

    /// <summary>Minutes between this VM's log backups.</summary>
    public int? SqlLogIntervalMinutes { get; init; }

    /// <summary>Databases of this VM that the log backups leave out, in addition to the job's.</summary>
    public IReadOnlyList<string>? SqlExcludedDatabases { get; init; }

    /// <summary>
    /// Which disks of the VM the backup reads (<see cref="DiskSelections"/>); null: all. A job has no setting of its own for
    /// this: the disks belong to the VM.
    /// </summary>
    public string? Disks { get; init; }

    /// <summary>With <see cref="DiskSelections.Exclude"/>: the disks the backup leaves out. A disk added to the VM later is backed up.</summary>
    public IReadOnlyList<JobExcludedDiskDto>? ExcludedDisks { get; init; }

    /// <summary>Whether nothing here differs from the job.</summary>
    [JsonIgnore]
    public bool IsEmpty =>
        GuestProcessing is null or true && GuestFailurePolicy is null && GuestProcessingMode is null && GuestCredentialId is null &&
        SqlCredentialId is null && SqlSnapshotCopyOnly is null && SqlLogBackup is null && SqlLogIntervalMinutes is null &&
        SqlExcludedDatabases is null or { Count: 0 } && !DiskSelections.LeavesOut(Disks, ExcludedDisks);
}

/// <summary>Which disks of a VM its backup reads.</summary>
public static class DiskSelections
{
    /// <summary>Every disk the platform can back up.</summary>
    public const string All = "All";

    /// <summary>Only the disk the VM boots from.</summary>
    public const string SystemOnly = "SystemOnly";

    /// <summary>All but the disks in the list.</summary>
    public const string Exclude = "Exclude";

    public static bool IsKnown(string? value) => value is null or All or SystemOnly or Exclude;

    /// <summary>Whether the selection leaves any disk out.</summary>
    public static bool LeavesOut(string? mode, IReadOnlyList<JobExcludedDiskDto>? excluded) =>
        mode == SystemOnly || (mode == Exclude && excluded is { Count: > 0 });
}

/// <summary>
/// A disk of a VM that its job leaves out, as <c>GET /api/connections/{id}/vms/{vm}/disks</c> named it. The backup finds it
/// by <paramref name="SourceDiskId"/>; by <paramref name="Key"/> only when its name and size still match.
/// </summary>
/// <param name="Key">Its slot: XCP-ng the VBD's device number, vSphere the controller and unit (scsi0:1).</param>
/// <param name="SourceDiskId">XCP-ng the VDI's uuid, vSphere the disk's UUID (of the first disk of its chain).</param>
public sealed record JobExcludedDiskDto(string Key, string SourceDiskId, string Name, long CapacityBytes);

/// <summary>A disk of a VM as the platform has it now, for the choice of the disks a job leaves out.</summary>
/// <param name="System">The disk "only the system disk" keeps.</param>
/// <param name="NotBackedUp">Why no backup reads the disk whatever the job says (marked [NOBAK], an independent disk, …); null if it is read.</param>
public sealed record VmDiskDto(string Key, string SourceDiskId, string Name, long CapacityBytes, bool System, string? StorageName, string? NotBackedUp);

/// <summary>The job's own values that one of its VMs can differ from.</summary>
public sealed record JobVmDefaults(
    bool GuestProcessing,
    string GuestFailurePolicy,
    string GuestProcessingMode,
    Guid? GuestCredentialId,
    Guid? SqlCredentialId,
    bool SqlSnapshotCopyOnly,
    bool SqlLogBackup,
    int SqlLogIntervalMinutes,
    IReadOnlyList<string> SqlExcludedDatabases);

/// <summary>One setting in which a VM differs from its job, with the VM's value (credentials as their id).</summary>
public sealed record VmDeviation(string Setting, string Value);

/// <summary>
/// What applies to one VM of a job: the job's values with the VM's own on top. The server, the session log and the
/// console all take a VM's settings from here, so they cannot drift apart.
/// </summary>
/// <param name="GuestProcessing">Whether the VM is processed in the guest at its backups.</param>
/// <param name="GuestOff">
/// Why guest processing is off although the job has it on: <see cref="OffForVm"/> (turned off for the VM) or
/// <see cref="OffForMemory"/> (backed up with memory); null otherwise.
/// </param>
/// <param name="SqlExcludedDatabases">The job's and the VM's together.</param>
public sealed record EffectiveVmSettings(
    bool GuestProcessing,
    string? GuestOff,
    string GuestFailurePolicy,
    string GuestProcessingMode,
    Guid? GuestCredentialId,
    Guid? SqlCredentialId,
    bool SqlSnapshotCopyOnly,
    bool SqlLogBackup,
    int SqlLogIntervalMinutes,
    IReadOnlyList<string> SqlExcludedDatabases)
{
    /// <summary>Which disks the backup reads (<see cref="DiskSelections"/>).</summary>
    public string Disks { get; init; } = DiskSelections.All;

    /// <summary>With <see cref="DiskSelections.Exclude"/>: the disks left out.</summary>
    public IReadOnlyList<JobExcludedDiskDto> ExcludedDisks { get; init; } = [];

    public const string OffForVm = "vm";

    public const string OffForMemory = "memory";

    /// <summary>Setting names of <see cref="VmDeviation"/>.</summary>
    public static class Settings
    {
        public const string GuestProcessing = "guestProcessing";
        public const string GuestFailurePolicy = "guestFailurePolicy";
        public const string GuestProcessingMode = "guestProcessingMode";
        public const string GuestCredential = "guestCredential";
        public const string SqlCredential = "sqlCredential";
        public const string SqlSnapshotCopyOnly = "sqlSnapshotCopyOnly";
        public const string SqlLogBackup = "sqlLogBackup";
        public const string SqlLogInterval = "sqlLogInterval";
        public const string SqlExcludedDatabases = "sqlExcludedDatabases";
        public const string SystemDiskOnly = "systemDiskOnly";
        public const string ExcludedDisks = "excludedDisks";
    }

    /// <summary>Whether the VM's image backup is the base of its SQL Server 2022+ databases (the SQL Server snapshot).</summary>
    [JsonIgnore]
    public bool SqlSnapshotBase => GuestProcessing && GuestProcessingMode == GuestProcessingModes.SqlSnapshot;

    /// <param name="job">The job's values.</param>
    /// <param name="vm">The VM's own values; null: none.</param>
    /// <param name="withMemory">The VM is backed up with a snapshot with memory.</param>
    /// <param name="memoryKeepsGuest">A snapshot with memory still freezes the guest (the server's setting for it).</param>
    public static EffectiveVmSettings For(JobVmDefaults job, JobObjectSettingsDto? vm, bool withMemory = false, bool memoryKeepsGuest = false)
    {
        ArgumentNullException.ThrowIfNull(job);
        string? off = null;
        if (job.GuestProcessing)
        {
            if (vm?.GuestProcessing == false)
            {
                off = OffForVm;
            }
            else if (withMemory && !memoryKeepsGuest)
            {
                off = OffForMemory;
            }
        }

        IReadOnlyList<string> excluded = vm?.SqlExcludedDatabases is { Count: > 0 } own
            ? [.. job.SqlExcludedDatabases.Concat(own).Distinct(StringComparer.OrdinalIgnoreCase)]
            : job.SqlExcludedDatabases;
        return new(
            job.GuestProcessing && off is null,
            off,
            vm?.GuestFailurePolicy ?? job.GuestFailurePolicy,
            vm?.GuestProcessingMode ?? job.GuestProcessingMode,
            vm?.GuestCredentialId ?? job.GuestCredentialId,
            vm?.SqlCredentialId ?? job.SqlCredentialId,
            vm?.SqlSnapshotCopyOnly ?? job.SqlSnapshotCopyOnly,
            vm?.SqlLogBackup ?? job.SqlLogBackup,
            vm?.SqlLogIntervalMinutes ?? job.SqlLogIntervalMinutes,
            excluded)
        {
            Disks = DiskSelections.LeavesOut(vm?.Disks, vm?.ExcludedDisks) ? vm!.Disks! : DiskSelections.All,
            ExcludedDisks = vm?.Disks == DiskSelections.Exclude ? vm.ExcludedDisks ?? [] : [],
        };
    }

    /// <summary>The settings set for the VM whose value differs from the job's, in a fixed order.</summary>
    public static IReadOnlyList<VmDeviation> Deviations(JobVmDefaults job, JobObjectSettingsDto? vm)
    {
        ArgumentNullException.ThrowIfNull(job);
        var list = new List<VmDeviation>();
        if (vm is null)
        {
            return list;
        }

        if (vm.GuestProcessing == false && job.GuestProcessing)
        {
            list.Add(new(Settings.GuestProcessing, "off"));
        }

        Add(list, Settings.GuestFailurePolicy, vm.GuestFailurePolicy, job.GuestFailurePolicy);
        Add(list, Settings.GuestProcessingMode, vm.GuestProcessingMode, job.GuestProcessingMode);
        Add(list, Settings.GuestCredential, vm.GuestCredentialId?.ToString(), job.GuestCredentialId?.ToString());
        Add(list, Settings.SqlCredential, vm.SqlCredentialId?.ToString(), job.SqlCredentialId?.ToString());
        Add(list, Settings.SqlSnapshotCopyOnly, OnOff(vm.SqlSnapshotCopyOnly), OnOff(job.SqlSnapshotCopyOnly));
        Add(list, Settings.SqlLogBackup, OnOff(vm.SqlLogBackup), OnOff(job.SqlLogBackup));
        Add(list, Settings.SqlLogInterval, vm.SqlLogIntervalMinutes?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            job.SqlLogIntervalMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var added = (vm.SqlExcludedDatabases ?? []).Where(d => !job.SqlExcludedDatabases.Contains(d, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (added.Count > 0)
        {
            list.Add(new(Settings.SqlExcludedDatabases, string.Join(", ", added)));
        }

        if (vm.Disks == DiskSelections.SystemOnly)
        {
            list.Add(new(Settings.SystemDiskOnly, "on"));
        }
        else if (vm.Disks == DiskSelections.Exclude && vm.ExcludedDisks is { Count: > 0 } disks)
        {
            list.Add(new(Settings.ExcludedDisks, string.Join(", ", disks.Select(d => d.Name))));
        }

        return list;
    }

    private static string? OnOff(bool? value) => value switch { true => "on", false => "off", null => null };

    private static void Add(List<VmDeviation> list, string setting, string? vm, string? job)
    {
        if (vm is not null && !string.Equals(vm, job, StringComparison.OrdinalIgnoreCase))
        {
            list.Add(new(setting, vm));
        }
    }
}
