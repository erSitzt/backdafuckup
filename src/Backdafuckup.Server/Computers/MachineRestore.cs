using System.Text.Json;
using Backdafuckup.Agent.Protocol;
using Backdafuckup.Contracts;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;
using Backdafuckup.Core.Repository;
using Backdafuckup.FileLevel;
using Backdafuckup.FileLevel.Machines;
using Backdafuckup.Server.Agents;

namespace Backdafuckup.Server.Computers;

/// <summary>
/// A computer's restore point restored as a new VM (P2V): the VM from the computer's facts (<c>machine-v1</c>) and the
/// restore's choices, and the boot fixup of its Windows (patches over the restored disk; the backup is not changed).
/// </summary>
internal static class MachineRestore
{
    public static MachineDescriptor Descriptor(VmMetadataBlob metadata)
    {
        if (metadata.Format != MachineProtocol.DescriptorFormat)
        {
            throw new InvalidDataException($"The restore point holds VM metadata in format {metadata.Format}, not the computer's facts ({MachineProtocol.DescriptorFormat}).");
        }

        return JsonSerializer.Deserialize<MachineDescriptor>(metadata.Content, AgentJson.Options)
            ?? throw new InvalidDataException("The restore point's computer facts are empty.");
    }

    private const string EspType = "c12a7328-f81f-11d2-ba4b-00a0c93ec93b";

    /// <summary>
    /// Warns about FAT and exFAT volumes that an agent before 2026-12-15 read from their shadow copy with the bitmap of
    /// clusters in use laid over the volume from its start (FAT counts it from its data area): part of their data is
    /// zeros in the restore point. On an EFI system partition these are boot files, and the restored computer stops at
    /// the firmware's boot menu.
    /// </summary>
    public static void WarnIncompleteFatVolumes(MachineDescriptor descriptor, IOperationLog log)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(log);
        foreach (var disk in descriptor.Disks.Where(d => d.Skipped is null))
        {
            foreach (var partition in disk.Partitions)
            {
                if (partition.Volume is not { } volume || volume.Read != MachineProtocol.VolumeReads.Snapshot || volume.Note is not null || volume.DataAreaOffset is not null
                    || volume.FileSystem is not { } fileSystem
                    || !(fileSystem.StartsWith("FAT", StringComparison.OrdinalIgnoreCase) || string.Equals(fileSystem, "exFAT", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var name = string.Join(", ", volume.MountPoints.DefaultIfEmpty(volume.Label ?? $"partition {partition.Number}"));
                if (string.Equals(partition.Type, EspType, StringComparison.OrdinalIgnoreCase))
                {
                    log.Warning($"The EFI system partition ({name}, {fileSystem}, disk #{disk.Number}) was backed up by an agent that stored part of FAT volumes as zeros " +
                                "(fixed in agents from 2026-12-15): its boot files can be damaged, and the restored computer may stop at the firmware's boot menu. " +
                                "Repair them from Windows installation media (Shift+F10: mountvol S: /s, then bcdboot <Windows drive>:\\Windows /s S: /f UEFI), " +
                                "or restore a restore point taken by a newer agent.");
                }
                else
                {
                    log.Warning($"Volume {name} ({fileSystem}, disk #{disk.Number}) was backed up by an agent that stored part of FAT volumes as zeros " +
                                "(fixed in agents from 2026-12-15): files on it can be zeros. Restore them from a restore point taken by a newer agent.");
                }
            }
        }
    }

    public static MachineVmSpec Spec(RestorePointManifest manifest, MachineDescriptor descriptor, MachineRestoreDto? request)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(descriptor);
        // The firmware boots from the disk with the ESP (or the active partition), else from the one with Windows.
        var bootDisk = descriptor.Disks.FirstOrDefault(d => d.Skipped is null && d.IsBoot) ?? descriptor.Disks.FirstOrDefault(d => d.Skipped is null && d.IsSystem);
        var disks = manifest.Disks.Select(d => (d.Key, d.SourceDiskId, d.Name, d.CapacityBytes))
            .Concat(manifest.ExcludedDisks.Select(d => (d.Key, d.SourceDiskId, d.Name, d.CapacityBytes)))
            .Select(d => new MachineVmDisk(d.Key, d.SourceDiskId, d.Name, d.CapacityBytes, d.SourceDiskId == bootDisk?.Key))
            .ToList();
        return new MachineVmSpec
        {
            Firmware = string.Equals(descriptor.Firmware, "uefi", StringComparison.OrdinalIgnoreCase) || string.Equals(descriptor.Firmware, "efi", StringComparison.OrdinalIgnoreCase) ? "efi" : "bios",
            SecureBoot = descriptor.SecureBoot,
            Cpus = request?.Cpus ?? Math.Clamp(descriptor.LogicalProcessors, 1, 768),
            // Restore points of agents that reported no memory (before 2026-11-22): 4 GiB.
            // Windows reports the memory it can use (8 GiB less what firmware reserves): up to the next 256 MiB.
            MemoryBytes = request?.MemoryBytes ?? (descriptor.MemoryBytes > 0 ? Math.Max((descriptor.MemoryBytes + (256L << 20) - 1) / (256L << 20) * (256L << 20), 1L << 30) : 4L << 30),
            Os = new MachineVmOs(descriptor.Os.Family, descriptor.Os.Name, descriptor.Os.Version, descriptor.Os.ProductType, descriptor.Os.Architecture),
            Disks = disks,
            Nics = [.. descriptor.Nics.Select((n, i) => new MachineVmNic(i.ToString(System.Globalization.CultureInfo.InvariantCulture), n.Name ?? $"NIC {i + 1}", n.Mac))],
            Controller = request?.Controller ?? MachineDiskControllers.Auto,
            NicModel = request?.NicModel ?? MachineNicModels.Auto,
        };
    }

    /// <summary>
    /// The patches that make the restored Windows boot on the VM's controller, for the disk that holds Windows; null when
    /// there is nothing to change (or nothing that can be changed, with a warning in the log).
    /// </summary>
    /// <param name="targetIsXen">The VM runs on XCP-ng: Xen PV drivers in the computer stay (elsewhere they are switched off).</param>
    public static async Task<(string DiskKey, IReadOnlyList<(long Offset, byte[] Data)> Patches)?> BootFixupAsync(
        IRestorePointReader reader, ChunkCache cache, MachineDescriptor descriptor, bool targetIsXen, IOperationLog log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(log);
        if (!string.Equals(descriptor.Os.Family, "windows", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // The volume Windows runs from first, then the other NTFS volumes.
        var candidates = (
            from disk in descriptor.Disks
            where disk.Skipped is null
            let stored = reader.Manifest.Disks.FirstOrDefault(d => d.SourceDiskId == disk.Key)
            where stored is not null
            from partition in disk.Partitions
            where partition.Volume is { } volume && string.Equals(volume.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase)
            orderby partition.Volume!.IsSystem ? 0 : 1
            select (stored.Key, Disk: disk, Partition: partition)).ToList();
        foreach (var (key, disk, partition) in candidates)
        {
            var index = await reader.ReadDiskIndexAsync(key, cancellationToken).ConfigureAwait(false);
            var where = $"{string.Join(", ", partition.Volume!.MountPoints.DefaultIfEmpty(partition.Volume.Label ?? $"partition {partition.Number}"))} on disk #{disk.Number}";
            var result = await Task.Run(() =>
            {
                using var stream = new RestorePointDiskStream(index, reader.Chunks, cache);
                return WindowsBootFixup.Plan(stream, partition.Offset, partition.Length, domainController: descriptor.Os.ProductType == 2, keepXenDrivers: targetIsXen);
            }, cancellationToken).ConfigureAwait(false);
            if (result.NoWindows)
            {
                continue;
            }

            if (result.Skipped is { } skipped)
            {
                log.Warning($"Windows on {where} is restored as it was backed up, without the boot fixup: {skipped}. If it does not find its disk at the first start, " +
                            "restore it again with the controller it had (SATA for most PCs) or install the driver.");
                return null;
            }

            if (result.Changes.Count == 0)
            {
                log.Info($"Windows on {where} already starts the storage drivers of virtual controllers at boot; nothing to adapt.");
                return null;
            }

            log.Info($"Windows on {where} is adapted to boot as a VM ({string.Join("; ", result.Changes)}): {result.Patches.Sum(p => p.Data.Length) / 1024} KiB of its SYSTEM hive " +
                     "change in the restored disk; the backup stays as it is.");
            return (key, [.. result.Patches.Select(p => (p.Offset, p.Data))]);
        }

        log.Warning("No Windows was found on the computer's NTFS volumes, so the restored VM is not adapted to its disk controller.");
        return null;
    }
}
