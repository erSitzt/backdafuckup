using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using Backdafuckup.Agent.Core;
using Backdafuckup.Agent.Core.Machine;
using Backdafuckup.Agent.Protocol;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Backdafuckup.Agent.Machine;

/// <summary>
/// A computer backup on Windows: shadow copies with the Microsoft software provider (bdfu-vss.dll), the disks' layout from
/// the disk IOCTLs, one read plan per disk (partition table and partitions without a shadow copy live from the disk; volumes
/// from their shadow copy, only the clusters in use per <c>FSCTL_GET_VOLUME_BITMAP</c>; page, swap and hibernation files
/// left out), and the description of the computer for restores.
/// </summary>
internal sealed class WindowsMachinePlatform : IMachinePlatform
{
    private const string Dll = AgentProtocol.VssDllName;
    private static readonly string[] SkippedFiles = { "pagefile.sys", "swapfile.sys", "hiberfil.sys" };
    private static readonly HashSet<string> DynamicGptTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "5808c8aa-7e8f-42e0-85d2-e1e90434cfb3", "af9b60a0-1431-4f62-bc68-3311714a69ad",
    };

    private const string EspType = "c12a7328-f81f-11d2-ba4b-00a0c93ec93b";

    private readonly AgentLog _log;
    private readonly object _lock = new object();
    private readonly Dictionary<string, string> _treeRoots = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>The volume each tree's shadow copy is of (for its change journal).</summary>
    private readonly Dictionary<string, string> _treeVolumes = new Dictionary<string, string>(StringComparer.Ordinal);
    private bool _holding;

    public WindowsMachinePlatform(AgentLog log) => _log = log;

    public MachineSnapshot TakeSnapshot(MachineBackupRequest request)
    {
        if (request.Folders.Count > 0 || request.KnownFolders.Count > 0)
        {
            return TakeFolderSnapshot(request);
        }

        var disks = WindowsDisks.List();
        var volumes = WindowsDisks.Volumes();
        var warnings = new List<string>();
        var descriptor = Describe();

        // Which disks are backed up.
        var included = new List<WindowsDisks.Disk>();
        foreach (var disk in disks)
        {
            // A drive without a medium (an empty card reader slot) opens with a size of 0 and answers no storage query.
            var skip = disk.Size <= 0 ? "it has no medium (a size of 0, for example an empty card reader slot)"
                : disk.BusType == 7 && request.ExcludeUsbDisks ? "a USB disk (the job leaves USB disks out)"
                : disk.Removable ? "removable media"
                : disk.BusType == 16 ? "a Storage Spaces disk (not supported yet)"
                : disk.BusType is 14 or 15 ? "a mounted virtual disk"
                : disk.Serial?.StartsWith("BDFU", StringComparison.OrdinalIgnoreCase) == true ? "a restore point published by backdafuckup"
                : disk.Partitions.Any(p => p.MbrType == 0x42 || (p.GptType is not null && DynamicGptTypes.Contains(p.GptType))) ? "a dynamic disk (not supported yet)"
                : null;
            descriptor.Disks.Add(Describe(disk, volumes, skip));
            if (skip is null)
            {
                included.Add(disk);
            }
        }

        // Shadow copies of the volumes with a file system on those disks.
        var wanted = volumes.Where(v => v.Extents.Count == 1 && included.Any(d => d.Number == v.Extents[0].Disk) && v.FileSystem is not null).ToList();
        string json;
        lock (_lock)
        {
            if (_holding)
            {
                throw new InvalidOperationException("Shadow copies of an earlier computer backup are still held.");
            }

            var hr = bdfu_vss_snapshot_create(request.CopyOnly ? 1 : 0, string.Join("\n", wanted.Select(v => v.Path)), out var output);
            json = Take(output) ?? "{}";
            if (hr != 0)
            {
                throw new InvalidOperationException(VssErrorText.DescribeFailure(hr, Error(json), Space(wanted)));
            }

            _holding = true;
        }

        try
        {
            var created = JsonSerializer.Deserialize<NativeSnapshot>(json, AgentJson.Options) ?? new NativeSnapshot();
            foreach (var skipped in created.Skipped)
            {
                warnings.Add($"volume {Label(volumes, skipped.Volume)} has no shadow copy ({skipped.Error}); it is read as it lies on the disk.");
            }

            var shadows = created.Volumes.ToDictionary(v => Normalize(v.Volume), v => v.Device, StringComparer.OrdinalIgnoreCase);
            var plans = new Dictionary<string, DiskPlan>(StringComparer.Ordinal);
            foreach (var disk in included)
            {
                var key = WindowsDisks.KeyOf(disk);
                plans[key] = Plan(disk, key, volumes, shadows, descriptor, warnings);
            }

            return new MachineSnapshot(
                new MachineSnapshotReport
                {
                    Descriptor = descriptor,
                    SnapshotSetId = created.SetId,
                    Writers = created.Writers.Select(w => new MachineVssWriter { Name = w.Name, WriterId = w.WriterId, State = w.State ?? "Stable" }).ToList(),
                    Warnings = warnings,
                },
                plans);
        }
        catch
        {
            Abort();
            throw;
        }
    }

    /// <summary>The read plan of a disk: live from the disk where no shadow copy is, else from the volume's shadow copy.</summary>
    private DiskPlan Plan(WindowsDisks.Disk disk, string key, List<WindowsDisks.Volume> volumes, Dictionary<string, string> shadows, MachineDescriptor descriptor, List<string> warnings)
    {
        var physical = $@"\\.\PhysicalDrive{disk.Number}";
        var regions = new List<DiskRegion>();
        long position = 0;
        foreach (var partition in disk.Partitions.Where(p => p.Length > 0).OrderBy(p => p.Offset))
        {
            if (partition.Offset > position)
            {
                regions.Add(new DiskRegion(position, partition.Offset - position, DiskRegionKind.Live, physical, position));
            }

            var volume = volumes.FirstOrDefault(v => v.Extents.Count == 1 && v.Extents[0].Disk == disk.Number && v.Extents[0].Offset == partition.Offset);
            if (volume is not null && shadows.TryGetValue(Normalize(volume.Path), out var device))
            {
                // The shadow copy ends with the volume, which can be a few sectors shorter than its partition: the rest is read live.
                var (bitmap, clusters, clusterSize, _) = UsedClusters(device, volume, warnings);
                var inShadow = ReadableLength(device, partition.Length);

                // FAT and exFAT count the bitmap's clusters from their data area, not from the volume's start.
                long? dataArea = null;
                if (bitmap is not null && VolumeBitmapLayout.CountsFromDataArea(volume.FileSystem))
                {
                    dataArea = DataAreaOffset(device, volume, warnings);
                    if (dataArea is null)
                    {
                        bitmap = null;
                    }
                }

                regions.AddRange(VolumeBitmapLayout.SnapshotRegions(partition.Offset, inShadow, device, clusterSize, bitmap, clusters, dataArea ?? 0));
                if (inShadow < partition.Length)
                {
                    regions.Add(new DiskRegion(partition.Offset + inShadow, partition.Length - inShadow, DiskRegionKind.Live, physical, partition.Offset + inShadow));
                }

                Mark(descriptor, key, partition.Offset, MachineProtocol.VolumeReads.Snapshot, bitmap is null ? "read in full (no volume bitmap)" : null, dataArea);
            }
            else
            {
                regions.Add(new DiskRegion(partition.Offset, partition.Length, DiskRegionKind.Live, physical, partition.Offset));
                Mark(descriptor, key, partition.Offset, MachineProtocol.VolumeReads.Live, null);
            }

            position = Math.Max(position, partition.Offset + partition.Length);
        }

        if (position < disk.Size)
        {
            regions.Add(new DiskRegion(position, disk.Size - position, DiskRegionKind.Live, physical, position));
        }

        return new DiskPlan(key, disk.Size, regions);
    }

    private static void Mark(MachineDescriptor descriptor, string key, long offset, string read, string? note, long? dataAreaOffset = null)
    {
        var volume = descriptor.Disks.FirstOrDefault(d => d.Key == key)?.Partitions.FirstOrDefault(p => p.Offset == offset)?.Volume;
        if (volume is not null)
        {
            volume.Read = read;
            volume.Note = note;
            volume.DataAreaOffset = dataAreaOffset;
        }
    }

    /// <summary>Where the data area of a FAT or exFAT shadow copy starts, from its boot sector; null (with a warning) when unknown.</summary>
    private static long? DataAreaOffset(string device, WindowsDisks.Volume volume, List<string> warnings)
    {
        try
        {
            var sector = new byte[4096];
            using (var raw = new WindowsRawDevice(device))
            {
                raw.Read(0, sector, 0, sector.Length);
            }

            if (VolumeBitmapLayout.DataAreaOffset(sector) is { } offset)
            {
                return offset;
            }

            warnings.Add($"volume {volume.Label ?? volume.Path} ({volume.FileSystem}): its boot sector does not show where the data area starts; it is read in full.");
        }
        catch (Exception ex) when (ex is IOException or Win32Exception)
        {
            warnings.Add($"volume {volume.Label ?? volume.Path} ({volume.FileSystem}): its boot sector cannot be read ({ex.Message}); it is read in full.");
        }

        return null;
    }

    /// <summary>
    /// How much of a partition its shadow copy holds: up to the end of the file system, which can stop a few sectors before
    /// the partition does (reads behind it fail). Tried in this order: the whole partition, the NTFS size, then the last
    /// readable 4 KiB found by halving within the partition's last 64 MiB.
    /// </summary>
    private static long ReadableLength(string device, long partitionLength)
    {
        const int Block = 4096;
        using var raw = new WindowsRawDevice(device);
        var buffer = new byte[Block];
        bool Readable(long end) => end >= Block && Try(() => raw.Read(end - Block, buffer, 0, Block));
        if (Readable(partitionLength))
        {
            return partitionLength;
        }

        using (var handle = WindowsDisks.OpenUnbuffered(device))
        {
            if (WindowsDisks.NtfsSize(handle) is { } ntfs && ntfs <= partitionLength && Readable(ntfs - (ntfs % Block)))
            {
                return ntfs - (ntfs % Block);
            }
        }

        long good = Math.Max(Block, (partitionLength - (64L << 20)) / Block * Block);
        long bad = partitionLength / Block * Block;
        if (!Readable(good))
        {
            return partitionLength; // nothing sensible found: the read fails and says where
        }

        while (bad - good > Block)
        {
            var middle = (good + ((bad - good) / 2)) / Block * Block;
            if (Readable(middle))
            {
                good = middle;
            }
            else
            {
                bad = middle;
            }
        }

        return good;
    }

    /// <summary>The card's link speed; null when it reports none (or throws, as some virtual cards do).</summary>
    private static long? Speed(NetworkInterface nic)
    {
        try
        {
            return nic.Speed > 0 ? nic.Speed : null;
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool Try(Action read)
    {
        try
        {
            read();
            return true;
        }
        catch (System.IO.IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// The clusters in use of a shadow copy, without those of the page, swap and hibernation files, and the shadow copy's
    /// length (0: unknown).
    /// </summary>
    private (byte[]? Bitmap, long Clusters, int ClusterSize, long Length) UsedClusters(string device, WindowsDisks.Volume volume, List<string> warnings)
    {
        var clusterSize = volume.ClusterSize;
        long length = 0;
        try
        {
            using var handle = WindowsDisks.OpenUnbuffered(device);
            length = WindowsDisks.LengthOf(handle);
            var (bitmap, clusters) = WindowsDisks.VolumeBitmap(handle);
            if (clusterSize <= 0)
            {
                return (null, 0, 0, length);
            }

            // Page, swap and hibernation files, and the shadow storage of VSS (its own copy-on-write data).
            foreach (var name in SkippedFiles.Concat(ShadowStorageFiles(device)))
            {
                foreach (var (lcn, count) in WindowsDisks.FileClusters($@"{device}\{name}"))
                {
                    for (var c = lcn; c < lcn + count && c < clusters; c++)
                    {
                        bitmap[c >> 3] &= (byte)~(1 << (int)(c & 7));
                    }
                }
            }

            return (bitmap, clusters, clusterSize, length);
        }
        catch (Win32Exception ex)
        {
            warnings.Add($"volume {volume.Label ?? volume.Path}: its bitmap of clusters in use cannot be read ({ex.Message}); it is read in full.");
            return (null, 0, clusterSize, length);
        }
    }

    /// <summary>The shadow storage files of a volume (<c>System Volume Information\*{3808876b-c176-4e48-b7ae-04046e6cc752}</c>).</summary>
    private static IEnumerable<string> ShadowStorageFiles(string device)
    {
        try
        {
            return System.IO.Directory.GetFiles($@"{device}\System Volume Information", "*{3808876b-c176-4e48-b7ae-04046e6cc752}")
                .Select(path => @"System Volume Information\" + System.IO.Path.GetFileName(path)).ToList();
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Array.Empty<string>();
        }
    }

    public MachineFinish Finish(bool succeeded)
    {
        lock (_lock)
        {
            if (!_holding)
            {
                return new MachineFinish { Succeeded = false, Error = "No shadow copies are held." };
            }

            var hr = bdfu_vss_snapshot_finish(succeeded ? 1 : 0, out var output);
            _holding = false;
            _treeRoots.Clear();
            _treeVolumes.Clear();
            var json = Take(output) ?? "{}";
            if (hr != 0)
            {
                return new MachineFinish { Succeeded = false, Error = $"{Error(json)} (0x{hr:X8})" };
            }

            var finished = JsonSerializer.Deserialize<NativeFinish>(json, AgentJson.Options) ?? new NativeFinish();
            return new MachineFinish
            {
                Succeeded = succeeded && finished.VssResult == 0,
                Writers = finished.Writers.Select(w => new MachineVssWriter { Name = w.Name, WriterId = w.WriterId, State = w.State ?? string.Empty, Failure = w.Failure }).ToList(),
                BackupComponentsXml = finished.BackupComponentsXml,
            };
        }
    }

    public void Abort()
    {
        lock (_lock)
        {
            if (_holding)
            {
                bdfu_vss_snapshot_abort();
                _holding = false;
                _treeRoots.Clear();
                _treeVolumes.Clear();
                _log.Write("Computer backup: shadow copies dropped.");
            }
        }
    }

    public IRawDevice OpenDevice(string path) => new WindowsRawDevice(path);

    public IFolderSource OpenFolders(string treeKey)
    {
        lock (_lock)
        {
            return _treeRoots.TryGetValue(treeKey, out var root)
                ? new WindowsFolderSource(root, _treeVolumes.TryGetValue(treeKey, out var volume) ? volume : null)
                : throw new InvalidOperationException($"No shadow copy of volume {treeKey} is held.");
        }
    }

    /// <summary>
    /// A folder backup: shadow copies of only the volumes that hold the chosen folders; per volume a tree of its folders,
    /// read later in the shadow copy. A folder that does not exist is left out with a warning. The known folders of every
    /// profile join the job's folders where each profile keeps them (spec 2026-12-08-1222).
    /// </summary>
    private MachineSnapshot TakeFolderSnapshot(MachineBackupRequest request)
    {
        var volumes = WindowsDisks.Volumes();
        var warnings = new List<string>();
        var descriptor = Describe();
        var folders = request.Folders.Where(f => !string.IsNullOrWhiteSpace(f)).ToList();
        var known = new List<MachineProfileFolders>();
        if (request.KnownFolders.Count > 0)
        {
            var found = KnownFolders.Resolve(new WindowsKnownFolderRegistry(), request.KnownFolders, Environment.ExpandEnvironmentVariables, Directory.Exists);
            known = found.Profiles;
            folders = KnownFolders.Outermost(folders.Select(f => f.Trim()).Concat(found.Folders));
        }

        var trees = new Dictionary<string, (WindowsDisks.Volume Volume, string Mount, List<string> Absolute, List<string> Relative)>(StringComparer.Ordinal);
        foreach (var asked in folders)
        {
            var folder = asked.Trim().TrimEnd('\\');
            if (folder.Length == 2 && folder[1] == ':')
            {
                folder += "\\";
            }

            var mount = volumes.SelectMany(v => v.MountPoints.Select(m => (Volume: v, Mount: m)))
                .Where(m => (folder + "\\").StartsWith(m.Mount, StringComparison.OrdinalIgnoreCase) || string.Equals(folder, m.Mount, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(m => m.Mount.Length)
                .FirstOrDefault();
            if (mount.Volume is null || mount.Volume.FileSystem is null)
            {
                warnings.Add($"folder {asked} is on no local volume with a file system; it is left out.");
                continue;
            }

            if (!Directory.Exists(folder))
            {
                warnings.Add($"folder {asked} does not exist; it is left out.");
                continue;
            }

            var key = mount.Mount.Length == 3 && mount.Mount[1] == ':' ? mount.Mount.Substring(0, 1).ToUpperInvariant() : VolumeKey(mount.Volume.Path);
            if (!trees.TryGetValue(key, out var tree))
            {
                tree = (mount.Volume, mount.Mount, new List<string>(), new List<string>());
                trees[key] = tree;
            }

            tree.Absolute.Add(asked.Trim());
            tree.Relative.Add(folder.Length > mount.Mount.Length ? folder.Substring(mount.Mount.Length).Trim('\\') : string.Empty);
        }

        if (trees.Count == 0)
        {
            throw new InvalidOperationException(
                $"None of the job's folders is on this computer: {(warnings.Count > 0 ? string.Join(", ", warnings) : "no profile has any of the known folders")}");
        }

        string json;
        lock (_lock)
        {
            if (_holding)
            {
                throw new InvalidOperationException("Shadow copies of an earlier computer backup are still held.");
            }

            var hr = bdfu_vss_snapshot_create(request.CopyOnly ? 1 : 0, string.Join("\n", trees.Values.Select(t => t.Volume.Path).Distinct(StringComparer.OrdinalIgnoreCase)), out var output);
            json = Take(output) ?? "{}";
            if (hr != 0)
            {
                throw new InvalidOperationException(VssErrorText.DescribeFailure(hr, Error(json), Space(trees.Values.Select(t => t.Volume).Distinct())));
            }

            _holding = true;
        }

        try
        {
            var created = JsonSerializer.Deserialize<NativeSnapshot>(json, AgentJson.Options) ?? new NativeSnapshot();
            var shadows = created.Volumes.ToDictionary(v => Normalize(v.Volume), v => v.Device, StringComparer.OrdinalIgnoreCase);
            var report = new MachineSnapshotReport
            {
                Descriptor = descriptor,
                SnapshotSetId = created.SetId,
                Writers = created.Writers.Select(w => new MachineVssWriter { Name = w.Name, WriterId = w.WriterId, State = w.State ?? "Stable" }).ToList(),
                Warnings = warnings,
                KnownFolders = known,
            };
            var plans = new Dictionary<string, TreePlan>(StringComparer.Ordinal);
            lock (_lock)
            {
                _treeRoots.Clear();
                _treeVolumes.Clear();
                foreach (var pair in trees)
                {
                    if (!shadows.TryGetValue(Normalize(pair.Value.Volume.Path), out var device))
                    {
                        // Files are read only from a shadow copy: a volume without one cannot be backed up file by file.
                        var why = created.Skipped.FirstOrDefault(s => string.Equals(Normalize(s.Volume), Normalize(pair.Value.Volume.Path), StringComparison.OrdinalIgnoreCase))?.Error;
                        throw new InvalidOperationException($"Volume {pair.Value.Mount} has no shadow copy{(why is null ? string.Empty : $" ({why})")}; its folders cannot be read.");
                    }

                    _treeRoots[pair.Key] = device.TrimEnd('\\') + "\\";
                    _treeVolumes[pair.Key] = pair.Value.Volume.Path;
                    plans[pair.Key] = new TreePlan(pair.Key, pair.Value.Relative);
                    report.Trees.Add(new MachineTree
                    {
                        Key = pair.Key,
                        Name = pair.Value.Mount.TrimEnd('\\'),
                        Folders = pair.Value.Absolute,
                        UsedBytes = pair.Value.Volume.UsedBytes,
                    });
                }
            }

            return new MachineSnapshot(report, new Dictionary<string, DiskPlan>(StringComparer.Ordinal), plans);
        }
        catch
        {
            Abort();
            throw;
        }
    }

    /// <summary>The tree key of a volume without a drive letter: its GUID.</summary>
    private static string VolumeKey(string path)
    {
        var start = path.IndexOf('{');
        var end = path.IndexOf('}');
        return start >= 0 && end > start ? path.Substring(start + 1, end - start - 1).ToLowerInvariant() : path.Trim('\\', '?', '.');
    }

#if NET48
    public HashAlgorithm CreateSha256() => new SHA256Cng();
#else
    public HashAlgorithm CreateSha256() => SHA256.Create();
#endif

    public IDisposable Background() => new BackgroundMode();

    public IDisposable KeepAwake() => new Awake();

    // ------------------------------------------------------------------------------------------------- the description

    private static MachineDescriptor Describe()
    {
        var descriptor = new MachineDescriptor
        {
            HostName = Environment.MachineName,
            Domain = WindowsHostInfo.WmiText("SELECT Domain FROM Win32_ComputerSystem", "Domain"),
            Hardware = new MachineHardware
            {
                Manufacturer = WindowsHostInfo.WmiText("SELECT Manufacturer FROM Win32_ComputerSystem", "Manufacturer"),
                Model = WindowsHostInfo.WmiText("SELECT Model FROM Win32_ComputerSystem", "Model"),
                SerialNumber = WindowsHostInfo.WmiText("SELECT SerialNumber FROM Win32_BIOS", "SerialNumber"),
                SmbiosUuid = WindowsHostInfo.WmiText("SELECT UUID FROM Win32_ComputerSystemProduct", "UUID"),
            },
            Firmware = GetFirmwareType(out var firmware) && firmware == 2 ? "uefi" : "bios",
            SecureBoot = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\SecureBoot\State", "UEFISecureBootEnabled", 0) is int secure && secure == 1,
            Os = new MachineOs
            {
                Name = WindowsHostInfo.WmiText("SELECT Caption FROM Win32_OperatingSystem", "Caption"),
                Version = WindowsHostInfo.WmiText("SELECT Version FROM Win32_OperatingSystem", "Version"),
                Build = WindowsHostInfo.WmiText("SELECT BuildNumber FROM Win32_OperatingSystem", "BuildNumber"),
                ProductType = WindowsHostInfo.WmiInt("SELECT ProductType FROM Win32_OperatingSystem", "ProductType") ?? 0,
                Architecture = WindowsHostInfo.WmiText("SELECT OSArchitecture FROM Win32_OperatingSystem", "OSArchitecture"),
                SystemRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            },
            LogicalProcessors = Environment.ProcessorCount,
            MemoryBytes = InstalledMemory(),
        };
        var model = $"{descriptor.Hardware.Manufacturer} {descriptor.Hardware.Model}";
        descriptor.Hardware.IsVirtual = new[] { "Virtual", "VMware", "Xen", "QEMU", "KVM", "HVM domU", "Parallels" }.Any(v => model.IndexOf(v, StringComparison.OrdinalIgnoreCase) >= 0);
        // The interface list also has the hidden filter instances of each adapter (WFP, QoS) and the kernel debugger's NIC:
        // only adapters Windows counts as physical become NICs of the restored VM.
        var physical = WindowsHostInfo.PhysicalAdapterGuids();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.GigabitEthernet))
        {
            if (physical is { Count: > 0 } ? !physical.Contains(nic.Id) : nic.Description.IndexOf("Filter", StringComparison.OrdinalIgnoreCase) >= 0
                || nic.Description.IndexOf("Scheduler", StringComparison.OrdinalIgnoreCase) >= 0 || nic.Description.IndexOf("Kernel Debug", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                continue;
            }

            var properties = nic.GetIPProperties();
            var mac = nic.GetPhysicalAddress().GetAddressBytes();
            descriptor.Nics.Add(new MachineNic
            {
                Name = nic.Name,
                Mac = mac.Length == 6 ? string.Join(":", mac.Select(b => b.ToString("x2", CultureInfo.InvariantCulture))) : null,
                Addresses = properties.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork).Select(a => $"{a.Address}/{a.PrefixLength}").ToList(),
                Dhcp = Try(() => properties.GetIPv4Properties()?.IsDhcpEnabled ?? false),
                Gateways = properties.GatewayAddresses.Select(g => g.Address.ToString()).ToList(),
                DnsServers = properties.DnsAddresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork).Select(a => a.ToString()).ToList(),
                Driver = nic.Description,
                SpeedBitsPerSecond = Speed(nic),
            });
        }

        return descriptor;
    }

    /// <summary>The memory installed (SMBIOS), else what Windows can use; 0 when neither is known.</summary>
    private static long InstalledMemory()
    {
        if (GetPhysicallyInstalledSystemMemory(out var kilobytes) && kilobytes > 0)
        {
            return (long)kilobytes * 1024;
        }

        return WindowsHostInfo.WmiLong("SELECT TotalPhysicalMemory FROM Win32_ComputerSystem", "TotalPhysicalMemory") ?? 0;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPhysicallyInstalledSystemMemory(out ulong totalMemoryInKilobytes);

    private static MachineDisk Describe(WindowsDisks.Disk disk, List<WindowsDisks.Volume> volumes, string? skip)
    {
        var systemRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows).Substring(0, 3);
        return new MachineDisk
        {
            Key = WindowsDisks.KeyOf(disk),
            Number = disk.Number,
            Model = disk.Model,
            Serial = disk.Serial,
            BusType = WindowsDisks.BusName(disk.BusType),
            SizeBytes = disk.Size,
            LogicalSectorSize = disk.SectorSize,
            PartitionStyle = disk.Style,
            DiskId = disk.DiskId,
            Skipped = skip,
            IsSystem = volumes.Any(v => v.Extents.Count == 1 && v.Extents[0].Disk == disk.Number && v.MountPoints.Contains(systemRoot, StringComparer.OrdinalIgnoreCase)),
            IsBoot = disk.Partitions.Any(p => p.Active || string.Equals(p.GptType, EspType, StringComparison.OrdinalIgnoreCase)),
            Partitions = disk.Partitions.Where(p => p.Length > 0).OrderBy(p => p.Offset).Select(p =>
            {
                var volume = volumes.FirstOrDefault(v => v.Extents.Count == 1 && v.Extents[0].Disk == disk.Number && v.Extents[0].Offset == p.Offset);
                return new MachinePartition
                {
                    Number = p.Number,
                    Offset = p.Offset,
                    Length = p.Length,
                    Type = p.GptType ?? p.MbrType.ToString("x2", CultureInfo.InvariantCulture),
                    Guid = p.GptId,
                    Name = p.Name,
                    Attributes = p.Attributes,
                    Active = p.Active,
                    Volume = volume is null ? null : new MachineVolume
                    {
                        Path = volume.Path,
                        MountPoints = volume.MountPoints,
                        FileSystem = volume.FileSystem,
                        Label = volume.Label,
                        ClusterSize = volume.ClusterSize,
                        UsedBytes = volume.UsedBytes,
                        IsSystem = volume.MountPoints.Contains(systemRoot, StringComparer.OrdinalIgnoreCase),
                        IsBoot = p.Active || string.Equals(p.GptType, EspType, StringComparison.OrdinalIgnoreCase),
                        Read = skip is null ? MachineProtocol.VolumeReads.Live : MachineProtocol.VolumeReads.Skipped,
                    },
                };
            }).ToList(),
        };
    }

    private static T Try<T>(Func<T> read)
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
        {
            return default!;
        }
    }

    private static string Label(List<WindowsDisks.Volume> volumes, string path)
    {
        var volume = volumes.FirstOrDefault(v => string.Equals(Normalize(v.Path), Normalize(path), StringComparison.OrdinalIgnoreCase));
        return volume is null ? path : volume.MountPoints.FirstOrDefault() ?? volume.Label ?? path;
    }

    private static string Normalize(string volume) => volume.TrimEnd('\\');

    /// <summary>The volumes as the user knows them (drive letter, mount point, else label), with their space now.</summary>
    private static List<VolumeSpace> Space(IEnumerable<WindowsDisks.Volume> volumes) =>
        volumes.Select(v =>
        {
            var (total, free) = WindowsDisks.FreeSpace(v.Path);
            var name = v.MountPoints.FirstOrDefault()?.TrimEnd('\\') ?? (string.IsNullOrEmpty(v.Label) ? "a volume without a letter" : $"volume '{v.Label}'");
            return new VolumeSpace(name, total, free);
        }).ToList();

    private static string Error(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("error", out var error) ? error.GetString() ?? json : json;
        }
        catch (JsonException)
        {
            return json;
        }
    }

    private static string? Take(IntPtr text)
    {
        if (text == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUni(text);
        }
        finally
        {
            Marshal.FreeCoTaskMem(text);
        }
    }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int bdfu_vss_snapshot_create(int copyOnly, string volumes, out IntPtr json);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int bdfu_vss_snapshot_finish(int succeeded, out IntPtr json);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int bdfu_vss_snapshot_abort();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFirmwareType(out int firmwareType);

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    [DllImport("kernel32.dll")]
    private static extern bool SetThreadPriority(IntPtr thread, int priority);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    private sealed class NativeSnapshot
    {
        public string? SetId { get; set; }

        public List<NativeVolume> Volumes { get; set; } = new List<NativeVolume>();

        public List<NativeSkipped> Skipped { get; set; } = new List<NativeSkipped>();

        public List<NativeWriter> Writers { get; set; } = new List<NativeWriter>();
    }

    private sealed class NativeVolume
    {
        public string Volume { get; set; } = string.Empty;

        public string Device { get; set; } = string.Empty;
    }

    private sealed class NativeSkipped
    {
        public string Volume { get; set; } = string.Empty;

        public string Error { get; set; } = string.Empty;
    }

    private sealed class NativeWriter
    {
        public string Name { get; set; } = string.Empty;

        public string? WriterId { get; set; }

        public string? State { get; set; }

        public string? Failure { get; set; }
    }

    private sealed class NativeFinish
    {
        public int VssResult { get; set; }

        public List<NativeWriter> Writers { get; set; } = new List<NativeWriter>();

        public string? BackupComponentsXml { get; set; }
    }

    /// <summary>Background priority for the calling thread (low I/O and CPU priority).</summary>
    private sealed class BackgroundMode : IDisposable
    {
        private const int Begin = 0x00010000;
        private const int End = 0x00020000;
        private readonly bool _set;

        public BackgroundMode() => _set = SetThreadPriority(GetCurrentThread(), Begin);

        public void Dispose()
        {
            if (_set)
            {
                SetThreadPriority(GetCurrentThread(), End);
            }
        }
    }

    /// <summary>Keeps the computer from sleeping: a thread of its own holds ES_SYSTEM_REQUIRED (the state belongs to a thread).</summary>
    private sealed class Awake : IDisposable
    {
        private const uint Continuous = 0x80000000;
        private const uint SystemRequired = 0x00000001;
        private readonly ManualResetEventSlim _done = new ManualResetEventSlim();

        public Awake()
        {
            var thread = new Thread(() =>
            {
                SetThreadExecutionState(Continuous | SystemRequired);
                _done.Wait();
                SetThreadExecutionState(Continuous);
            })
            { IsBackground = true, Name = "bdfu keep awake" };
            thread.Start();
        }

        public void Dispose() => _done.Set();
    }
}
