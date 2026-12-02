using Backdafuckup.Contracts;

namespace Backdafuckup.Web.Services;

/// <summary>
/// A VM's own settings in a job in the console's words: the chips in the job editor's VM list and the lines of its
/// summary. They come from <see cref="EffectiveVmSettings.Deviations"/>, as the session log's line does.
/// </summary>
public static class VmSettingsText
{
    /// <summary>One deviation as a short chip text.</summary>
    /// <param name="account">The user name of a stored credential; null if it is not known (any more).</param>
    public static string Chip(VmDeviation deviation, Func<Guid, string?> account)
    {
        ArgumentNullException.ThrowIfNull(deviation);
        ArgumentNullException.ThrowIfNull(account);
        return deviation.Setting switch
        {
            EffectiveVmSettings.Settings.GuestProcessing => "No guest processing",
            EffectiveVmSettings.Settings.GuestFailurePolicy => deviation.Value == GuestFailurePolicies.FailVm ? "Fails if not frozen" : "Crash-consistent if not frozen",
            EffectiveVmSettings.Settings.GuestProcessingMode => deviation.Value == GuestProcessingModes.SqlSnapshot ? "SQL Server snapshot" : "VSS",
            EffectiveVmSettings.Settings.GuestCredential => $"Installs with {Account(deviation.Value, account)}",
            EffectiveVmSettings.Settings.SqlCredential => $"SQL Server as {Account(deviation.Value, account)}",
            EffectiveVmSettings.Settings.SqlSnapshotCopyOnly => deviation.Value == "on" ? "Copy-only" : "Full SQL Server backup",
            EffectiveVmSettings.Settings.SqlLogBackup => deviation.Value == "on" ? "Log backups" : "No log backups",
            EffectiveVmSettings.Settings.SqlLogInterval => $"Logs every {deviation.Value} min",
            EffectiveVmSettings.Settings.SqlExcludedDatabases => $"Leaves out {deviation.Value}",
            EffectiveVmSettings.Settings.SystemDiskOnly => "Only the system disk",
            EffectiveVmSettings.Settings.ExcludedDisks => deviation.Value.Contains(", ", StringComparison.Ordinal) ? $"Without the disks {deviation.Value}" : $"Without the disk {deviation.Value}",
            _ => $"{deviation.Setting}: {deviation.Value}",
        };
    }

    /// <summary>All deviations of a VM as one line of the summary, e.g. "Fails if not frozen, logs every 15 min".</summary>
    public static string Line(IReadOnlyList<VmDeviation> deviations, Func<Guid, string?> account)
    {
        ArgumentNullException.ThrowIfNull(deviations);
        var chips = deviations.Select(d => Chip(d, account)).ToList();
        return chips.Count == 0 ? string.Empty : string.Join(", ", chips.Select((c, i) => i == 0 ? c : char.ToLowerInvariant(c[0]) + c[1..]));
    }

    /// <summary>Whether a deviation belongs to guest processing (the SQL Server account belongs to both).</summary>
    public static bool IsGuest(VmDeviation deviation) => deviation?.Setting is EffectiveVmSettings.Settings.GuestProcessing
        or EffectiveVmSettings.Settings.GuestFailurePolicy or EffectiveVmSettings.Settings.GuestProcessingMode
        or EffectiveVmSettings.Settings.GuestCredential or EffectiveVmSettings.Settings.SqlCredential or EffectiveVmSettings.Settings.SqlSnapshotCopyOnly;

    /// <summary>Whether a deviation belongs to the choice of disks.</summary>
    public static bool IsDisks(VmDeviation deviation) => deviation?.Setting is EffectiveVmSettings.Settings.SystemDiskOnly or EffectiveVmSettings.Settings.ExcludedDisks;

    /// <summary>Whether a deviation belongs to the SQL Server log backups.</summary>
    public static bool IsSqlLog(VmDeviation deviation) => deviation?.Setting is EffectiveVmSettings.Settings.SqlLogBackup
        or EffectiveVmSettings.Settings.SqlLogInterval or EffectiveVmSettings.Settings.SqlExcludedDatabases or EffectiveVmSettings.Settings.SqlCredential;

    private static string Account(string value, Func<Guid, string?> account) =>
        Guid.TryParse(value, out var id) && account(id) is { } name ? name : "an account that no longer exists";
}
