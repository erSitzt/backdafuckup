using DiscUtils.Ntfs;
using DiscUtils.Registry;
using DiscUtils.Streams;

namespace Backdafuckup.FileLevel.Machines;

/// <summary>A change to a disk image: <see cref="Data"/> replaces the bytes at <see cref="Offset"/> (from the disk's start).</summary>
public sealed record DiskPatch(long Offset, byte[] Data);

/// <param name="Patches">The bytes to change in the disk image (inside the SYSTEM hive's own clusters).</param>
/// <param name="Changes">What was changed, for the log.</param>
/// <param name="Skipped">Why nothing is changed (no Windows, a hive that is not clean, …); null when patched.</param>
/// <param name="NoWindows">The volume holds no Windows (no NTFS, or no SYSTEM hive): try another one.</param>
public sealed record BootFixupResult(IReadOnlyList<DiskPatch> Patches, IReadOnlyList<string> Changes, string? Skipped, bool NoWindows = false);

/// <summary>
/// Makes a Windows restored onto other hardware (a physical computer as a VM) find its boot disk: the generic storage
/// drivers start at boot and no per-boot override switches them off. The SYSTEM hive is read from the restored image's
/// NTFS volume, edited in memory (its length must not change) and written back as byte patches into the hive's own
/// clusters, so no NTFS metadata changes. The source computer is never touched. A hive that is not clean (its two
/// sequence numbers differ: changes still in its log) is left alone, with the reason.
/// </summary>
public static class WindowsBootFixup
{
    public const string HivePath = @"Windows\System32\config\SYSTEM";

    /// <summary>
    /// The inbox storage drivers of the virtual disk controllers (IDE on XCP-ng and Hyper-V generation 1, SATA/AHCI, LSI SAS,
    /// NVMe on vSphere, the synthetic SCSI controller of Hyper-V with its VMBus). Plug and Play drivers: one without its
    /// device does not load, so starting them all at boot is harmless.
    /// </summary>
    public static readonly IReadOnlyList<string> StorageServices = ["pciide", "intelide", "atapi", "storahci", "LSI_SAS", "stornvme", "vmbus", "storvsc"];

    /// <summary>
    /// The boot drivers of the Xen PV drivers (XCP-ng, XenServer): on another hypervisor <c>xen.sys</c>, which they load,
    /// stops Windows at boot (bug check 0xDEAD), and <c>xenfilt</c> is a class filter of the PCI bus and the disk controllers.
    /// </summary>
    public static readonly IReadOnlyList<string> XenBootServices = ["xenbus", "xenfilt", "xenvbd", "xendisk"];

    /// <summary>Plans the patches for the NTFS volume at <paramref name="volumeOffset"/> of <paramref name="disk"/> (seekable, read only).</summary>
    /// <param name="domainController">Also mark the directory as restored from backup (non-authoritative restore at the next start).</param>
    /// <param name="keepXenDrivers">The target is Xen (XCP-ng): its PV drivers stay; otherwise their boot drivers and class filters are switched off.</param>
    public static BootFixupResult Plan(Stream disk, long volumeOffset, long volumeLength, bool domainController, bool keepXenDrivers = true)
    {
        ArgumentNullException.ThrowIfNull(disk);
        using var volume = new SubStream(disk, volumeOffset, volumeLength);
        NtfsFileSystem ntfs;
        try
        {
            ntfs = new NtfsFileSystem(volume);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or ArgumentException)
        {
            return new BootFixupResult([], [], $"the volume has no readable NTFS ({ex.Message})", NoWindows: true);
        }

        using (ntfs)
        {
            if (!ntfs.FileExists(HivePath))
            {
                return new BootFixupResult([], [], $"{HivePath} is not on the volume", NoWindows: true);
            }

            byte[] original;
            using (var file = ntfs.OpenFile(HivePath, FileMode.Open, FileAccess.Read))
            {
                original = new byte[file.Length];
                file.ReadExactly(original);
            }

            if (original.Length < 4096 || BitConverter.ToUInt32(original, 4) != BitConverter.ToUInt32(original, 8))
            {
                return Skip("the SYSTEM hive in the backup is not clean (changes still in its log); Windows replays them at its first start");
            }

            var patched = (byte[])original.Clone();
            var changes = new List<string>();
            try
            {
                using var stream = new MemoryStream(patched, writable: true); // a fixed length: a hive that would grow throws
                using var hive = new RegistryHive(stream, Ownership.None);
                var current = hive.Root.OpenSubKey("Select")?.GetValue("Current") is int set ? set : 1;
                var controlSet = $"ControlSet{current:000}";
                var services = hive.Root.OpenSubKey($@"{controlSet}\Services") ?? throw new InvalidDataException($"{controlSet}\\Services is missing.");
                foreach (var name in StorageServices)
                {
                    if (services.OpenSubKey(name) is not { } service)
                    {
                        continue;
                    }

                    if (service.GetValue("Start") is not int start || start != 0)
                    {
                        service.SetValue("Start", 0, RegistryValueType.Dword);
                        changes.Add($"{name}: start at boot");
                    }

                    if (service.OpenSubKey("StartOverride") is not null)
                    {
                        service.DeleteSubKeyTree("StartOverride");
                        changes.Add($"{name}: StartOverride removed");
                    }
                }

                if (!keepXenDrivers)
                {
                    DisableXen(hive.Root, controlSet, services, changes);
                }

                if (domainController && services.OpenSubKey(@"NTDS\Parameters") is { } ntds && ntds.GetValue("Database restored from backup") is not 1)
                {
                    ntds.SetValue("Database restored from backup", 1, RegistryValueType.Dword);
                    changes.Add("NTDS: database restored from backup (non-authoritative restore at the next start)");
                }
            }
            catch (NotSupportedException)
            {
                return Skip("the changes do not fit into the SYSTEM hive as it is");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
            {
                return Skip($"the SYSTEM hive cannot be read ({ex.Message})");
            }

            if (changes.Count == 0)
            {
                return new BootFixupResult([], [], null);
            }

            return new BootFixupResult(Map(ntfs, original, patched, volumeOffset), changes, null);
        }
    }

    /// <summary>Switches the Xen PV boot drivers off and takes them out of every device class's filters.</summary>
    private static void DisableXen(RegistryKey root, string controlSet, RegistryKey services, List<string> changes)
    {
        foreach (var name in XenBootServices)
        {
            if (services.OpenSubKey(name) is { } service && service.GetValue("Start") is not 4)
            {
                service.SetValue("Start", 4, RegistryValueType.Dword);
                changes.Add($"{name}: off (Xen PV driver)");
            }
        }

        if (root.OpenSubKey($@"{controlSet}\Control\Class") is not { } classes)
        {
            return;
        }

        foreach (var name in classes.GetSubKeyNames())
        {
            if (classes.OpenSubKey(name) is not { } deviceClass)
            {
                continue;
            }

            foreach (var filters in new[] { "UpperFilters", "LowerFilters" })
            {
                if (deviceClass.GetValue(filters) is not string[] list || !list.Any(IsXen))
                {
                    continue;
                }

                var kept = list.Where(f => !IsXen(f)).ToArray();
                if (kept.Length == 0)
                {
                    deviceClass.DeleteValue(filters);
                }
                else
                {
                    deviceClass.SetValue(filters, kept, RegistryValueType.MultiString);
                }

                var className = deviceClass.GetValue("Class") as string ?? name;
                changes.Add($"class {className}: {string.Join(", ", list.Where(IsXen))} removed from {filters}");
            }
        }

        static bool IsXen(string filter) => XenBootServices.Contains(filter, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The changed bytes of the hive file, as patches at their places on the disk (4 KiB pieces).</summary>
    private static List<DiskPatch> Map(NtfsFileSystem ntfs, byte[] original, byte[] patched, long volumeOffset)
    {
        const int Piece = 4096;
        var extents = ntfs.PathToExtents(HivePath).ToList();
        var patches = new List<DiskPatch>();
        for (var offset = 0; offset < patched.Length; offset += Piece)
        {
            var length = Math.Min(Piece, patched.Length - offset);
            if (original.AsSpan(offset, length).SequenceEqual(patched.AsSpan(offset, length)))
            {
                continue;
            }

            // The piece's place in the file → its place in the volume (the extents in file order) → on the disk.
            long fileOffset = 0;
            var placed = 0;
            foreach (var extent in extents)
            {
                var from = Math.Max(offset, fileOffset);
                var to = Math.Min(offset + length, fileOffset + extent.Length);
                if (from < to)
                {
                    var data = patched.AsSpan((int)from, (int)(to - from)).ToArray();
                    patches.Add(new DiskPatch(volumeOffset + extent.Start + (from - fileOffset), data));
                    placed += data.Length;
                }

                fileOffset += extent.Length;
            }

            if (placed != length)
            {
                throw new InvalidDataException($"The SYSTEM hive's clusters do not cover its bytes at {offset}.");
            }
        }

        return patches;
    }

    private static BootFixupResult Skip(string reason) => new([], [], reason);
}
