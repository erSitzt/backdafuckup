using System.Globalization;

namespace Backdafuckup.Core.Hypervisor;

/// <summary>A disk of a VM its job leaves out, as the job stores it.</summary>
/// <param name="Key">Its slot: XCP-ng the VBD's device number, vSphere the controller and unit (scsi0:1).</param>
/// <param name="SourceDiskId">XCP-ng the VDI's uuid, vSphere the disk's UUID (of the first disk of its chain).</param>
public sealed record VmDiskRef(string Key, string SourceDiskId, string Name, long CapacityBytes);

/// <summary>A disk of a VM a backup could read, as the platform has it now.</summary>
/// <param name="Bootable">The platform marks it as the disk the VM boots from.</param>
public sealed record VmDiskCandidate(string Key, string SourceDiskId, string Name, long CapacityBytes, bool Bootable);

/// <summary>What a selection leaves out of one backup.</summary>
/// <param name="Excluded">The keys of the disks left out.</param>
/// <param name="SystemDiskKey">The disk "only the system disk" keeps (also when the selection keeps all disks); null without disks.</param>
/// <param name="Notes">What the session log says about the choice: which disk counts as the system disk, stale entries, entries found by their slot.</param>
/// <param name="Warnings">The notes that need the user's attention.</param>
public sealed record VmDiskChoice(IReadOnlySet<string> Excluded, string? SystemDiskKey, IReadOnlyList<string> Notes, IReadOnlyList<string> Warnings)
{
    /// <summary>Whether the selection leaves no disk to read.</summary>
    public bool NothingLeft { get; init; }
}

/// <summary>
/// Which disks of a VM its backup reads, as its job sets them: all but some, or only the system disk. Disks are found by
/// their id; by their slot only when name and size still match. A disk the list does not name, also one added later, is
/// read.
/// </summary>
public sealed record VmDiskSelection(bool SystemDiskOnly, IReadOnlyList<VmDiskRef> Excluded)
{
    /// <summary>Whether the selection leaves any disk out.</summary>
    public bool LeavesOut => SystemDiskOnly || Excluded.Count > 0;

    /// <summary>
    /// The system disk among the candidates: the one the platform marks bootable (the first, when several are), else the
    /// first candidate. The candidates come in the platform's order.
    /// </summary>
    public static string? SystemDisk(IReadOnlyList<VmDiskCandidate> disks)
    {
        ArgumentNullException.ThrowIfNull(disks);
        return (disks.FirstOrDefault(d => d.Bootable) ?? disks.FirstOrDefault())?.Key;
    }

    /// <summary>Applies the selection (null: all disks) to the VM's disks as they are now.</summary>
    public static VmDiskChoice Choose(VmDiskSelection? selection, IReadOnlyList<VmDiskCandidate> disks, string vmName)
    {
        ArgumentNullException.ThrowIfNull(disks);
        var system = SystemDisk(disks);
        var excluded = new HashSet<string>(StringComparer.Ordinal);
        var notes = new List<string>();
        var warnings = new List<string>();
        if (selection is null || !selection.LeavesOut)
        {
            return new VmDiskChoice(excluded, system, notes, warnings);
        }

        if (selection.SystemDiskOnly)
        {
            if (system is not null)
            {
                var disk = disks.First(d => d.Key == system);
                excluded.UnionWith(disks.Where(d => d.Key != system).Select(d => d.Key));
                notes.Add($"The job backs up only the system disk of {vmName}: {Describe(disk)}" +
                          (disk.Bootable ? "." : ", the first disk (the platform marks none as the one the VM boots from)."));
            }
        }
        else
        {
            foreach (var entry in selection.Excluded)
            {
                var byId = disks.FirstOrDefault(d => string.Equals(d.SourceDiskId, entry.SourceDiskId, StringComparison.OrdinalIgnoreCase));
                if (byId is not null)
                {
                    excluded.Add(byId.Key);
                    continue;
                }

                var bySlot = disks.FirstOrDefault(d => d.Key == entry.Key && d.Name == entry.Name && d.CapacityBytes == entry.CapacityBytes);
                if (bySlot is not null)
                {
                    excluded.Add(bySlot.Key);
                    warnings.Add($"{vmName}: the disk {Describe(bySlot)} that the job leaves out has a new id ({bySlot.SourceDiskId}, was {entry.SourceDiskId}); " +
                                 "it was found by its slot, name and size and is left out. Choose it again in the job's settings of the VM to store the new id.");
                    continue;
                }

                warnings.Add($"{vmName}: the job leaves out the disk {entry.Name} ({entry.Key}, {Size(entry.CapacityBytes)}, id {entry.SourceDiskId}), which the VM no longer has; " +
                             "the backup reads all its other disks. Check the job's settings of the VM.");
            }
        }

        return new VmDiskChoice(excluded, system, notes, warnings) { NothingLeft = disks.Count > 0 && disks.All(d => excluded.Contains(d.Key)) };
    }

    private static string Describe(VmDiskCandidate disk) => $"{disk.Name} ({disk.Key}, {Size(disk.CapacityBytes)})";

    private static string Size(long bytes) =>
        bytes >= 1L << 30
            ? (bytes / (double)(1L << 30)).ToString("0.#", CultureInfo.InvariantCulture) + " GiB"
            : (bytes / (double)(1L << 20)).ToString("0.#", CultureInfo.InvariantCulture) + " MiB";
}

/// <summary>Why a disk is not in a restore point (<see cref="SnapshotDisk.Exclusion"/>, the manifest's reason).</summary>
public static class DiskExclusions
{
    /// <summary>The job leaves it out.</summary>
    public const string Job = "Job";

    /// <summary>Its name carries the marker [NOBAK] (XCP-ng).</summary>
    public const string Marker = "Marker";

    /// <summary>The platform cannot back it up (independent disk, raw device mapping, multi-writer).</summary>
    public const string Unsupported = "Unsupported";
}
