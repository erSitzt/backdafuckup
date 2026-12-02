using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Backdafuckup.Agent.Core.Machine;
using Microsoft.Win32.SafeHandles;

namespace Backdafuckup.Agent.Machine;

/// <summary>The disks, partitions and volumes of the computer, from the documented disk and volume IOCTLs.</summary>
internal static class WindowsDisks
{
    private const uint GenericRead = 0x80000000;
    private const uint ShareReadWrite = 0x3;
    private const uint OpenExisting = 3;
    private const uint NoBuffering = 0x20000000;
    private const uint BackupSemantics = 0x02000000;
    private const uint FileReadAttributes = 0x80;
    private const uint IoctlDiskGetDriveLayoutEx = 0x00070050;
    private const uint IoctlDiskGetLengthInfo = 0x0007405C;
    private const uint IoctlDiskGetDriveGeometryEx = 0x000700A0;
    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const uint IoctlVolumeGetVolumeDiskExtents = 0x00560000;
    private const uint FsctlGetVolumeBitmap = 0x0009006F;
    private const uint FsctlGetRetrievalPointers = 0x00090073;
    private const int ErrorMoreData = 234;
    private const int ErrorHandleEof = 38;

    public sealed class Disk
    {
        public int Number { get; set; }

        public long Size { get; set; }

        public int SectorSize { get; set; } = 512;

        public string Style { get; set; } = "raw";

        public string? DiskId { get; set; }

        public string? Model { get; set; }

        public string? Serial { get; set; }

        public int BusType { get; set; }

        public bool Removable { get; set; }

        public List<Partition> Partitions { get; } = new List<Partition>();
    }

    public sealed class Partition
    {
        public int Number { get; set; }

        public long Offset { get; set; }

        public long Length { get; set; }

        public byte MbrType { get; set; }

        public bool Active { get; set; }

        public string? GptType { get; set; }

        public string? GptId { get; set; }

        public ulong Attributes { get; set; }

        public string? Name { get; set; }
    }

    public sealed class Volume
    {
        public string Path { get; set; } = string.Empty;

        public List<string> MountPoints { get; set; } = new List<string>();

        public string? FileSystem { get; set; }

        public string? Label { get; set; }

        public int ClusterSize { get; set; }

        public long UsedBytes { get; set; }

        public List<(int Disk, long Offset, long Length)> Extents { get; } = new List<(int, long, long)>();
    }

    /// <summary>Stable across boots: the GPT disk GUID, the MBR signature, else the serial number.</summary>
    public static string KeyOf(Disk disk) => disk.Style switch
    {
        "gpt" when disk.DiskId is not null => "gpt-" + disk.DiskId,
        "mbr" when disk.DiskId is not null && disk.DiskId != "00000000" => "mbr-" + disk.DiskId,
        _ => !string.IsNullOrWhiteSpace(disk.Serial) ? "serial-" + new string(disk.Serial!.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant() : "disk-" + disk.Number.ToString(CultureInfo.InvariantCulture),
    };

    public static string BusName(int bus) => bus switch
    {
        1 => "SCSI", 2 => "ATAPI", 3 => "ATA", 4 => "IEEE 1394", 5 => "SSA", 6 => "Fibre Channel", 7 => "USB", 8 => "RAID", 9 => "iSCSI", 10 => "SAS", 11 => "SATA",
        12 => "SD", 13 => "MMC", 14 => "Virtual", 15 => "File-backed virtual", 16 => "Storage Spaces", 17 => "NVMe", 18 => "SCM", 19 => "UFS",
        _ => "unknown",
    };

    public static List<Disk> List()
    {
        var disks = new List<Disk>();
        for (var number = 0; number < 64; number++)
        {
            SafeFileHandle handle;
            try
            {
                handle = Open($@"\\.\PhysicalDrive{number}", GenericRead);
            }
            catch (Win32Exception)
            {
                continue;
            }

            using (handle)
            {
                var disk = new Disk { Number = number, Size = LengthOf(handle) };
                Geometry(handle, disk);
                Storage(handle, disk);
                Layout(handle, disk);
                disks.Add(disk);
            }
        }

        return disks;
    }

    public static List<Volume> Volumes()
    {
        var volumes = new List<Volume>();
        var name = new StringBuilder(1024);
        var find = FindFirstVolumeW(name, name.Capacity);
        if (find == new IntPtr(-1))
        {
            return volumes;
        }

        try
        {
            do
            {
                var path = name.ToString();
                var volume = new Volume { Path = path };
                var fileSystem = new StringBuilder(64);
                var label = new StringBuilder(256);
                if (GetVolumeInformationW(path, label, label.Capacity, out _, out _, out _, fileSystem, fileSystem.Capacity))
                {
                    volume.FileSystem = fileSystem.ToString();
                    volume.Label = label.Length > 0 ? label.ToString() : null;
                }

                if (GetDiskFreeSpaceW(path, out var sectorsPerCluster, out var bytesPerSector, out _, out _))
                {
                    volume.ClusterSize = (int)(sectorsPerCluster * bytesPerSector);
                }

                if (GetDiskFreeSpaceExW(path, out _, out var total, out var free))
                {
                    volume.UsedBytes = (long)(total - free);
                }

                volume.MountPoints = MountPoints(path);
                try
                {
                    using var handle = Open(path.TrimEnd('\\'), 0);
                    volume.Extents.AddRange(Extents(handle));
                }
                catch (Win32Exception)
                {
                    // A volume without extents to query (e.g. a CD drive): not on a disk we back up.
                }

                volumes.Add(volume);
                name.Clear();
            }
            while (FindNextVolumeW(find, name, name.Capacity));
        }
        finally
        {
            FindVolumeClose(find);
        }

        return volumes;
    }

    /// <summary>The bitmap of clusters in use of a volume (here its shadow copy): one bit per cluster, and the cluster count.</summary>
    public static (byte[] Bitmap, long Clusters) VolumeBitmap(SafeFileHandle volume)
    {
        var size = 1 << 20;
        while (true)
        {
            var output = Marshal.AllocHGlobal(size);
            try
            {
                var start = Marshal.AllocHGlobal(8);
                try
                {
                    Marshal.WriteInt64(start, 0);
                    if (!DeviceIoControl(volume, FsctlGetVolumeBitmap, start, 8, output, size, out var returned, IntPtr.Zero))
                    {
                        var error = Marshal.GetLastWin32Error();
                        if (error == ErrorMoreData && size < (1 << 30))
                        {
                            // The answer tells the bitmap's size: ask again with enough room.
                            var clustersNeeded = Marshal.ReadInt64(output, 8);
                            size = (int)Math.Min(1L << 30, 16 + ((clustersNeeded + 7) / 8) + 4096);
                            continue;
                        }

                        throw new Win32Exception(error);
                    }

                    var clusters = Marshal.ReadInt64(output, 8);
                    var bitmap = new byte[(clusters + 7) / 8];
                    Marshal.Copy(output + 16, bitmap, 0, (int)Math.Min(bitmap.Length, returned - 16));
                    return (bitmap, clusters);
                }
                finally
                {
                    Marshal.FreeHGlobal(start);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(output);
            }
        }
    }

    /// <summary>The cluster runs (LCN, count) of a file on a volume; none if the file does not exist there.</summary>
    public static List<(long Lcn, long Count)> FileClusters(string path)
    {
        var runs = new List<(long, long)>();
        SafeFileHandle file;
        try
        {
            file = Open(path, FileReadAttributes, BackupSemantics);
        }
        catch (Win32Exception)
        {
            return runs;
        }

        using (file)
        {
            const int size = 64 * 1024;
            var input = Marshal.AllocHGlobal(8);
            var output = Marshal.AllocHGlobal(size);
            try
            {
                long vcn = 0;
                while (true)
                {
                    Marshal.WriteInt64(input, vcn);
                    var ok = DeviceIoControl(file, FsctlGetRetrievalPointers, input, 8, output, size, out _, IntPtr.Zero);
                    var error = ok ? 0 : Marshal.GetLastWin32Error();
                    if (!ok && error != ErrorMoreData)
                    {
                        // Empty or resident file (ERROR_HANDLE_EOF), or no access: nothing to leave out.
                        return error == ErrorHandleEof ? runs : runs;
                    }

                    var count = Marshal.ReadInt32(output);
                    var previous = Marshal.ReadInt64(output, 8);
                    for (var i = 0; i < count; i++)
                    {
                        var next = Marshal.ReadInt64(output, 16 + (i * 16));
                        var lcn = Marshal.ReadInt64(output, 24 + (i * 16));
                        if (lcn >= 0)
                        {
                            runs.Add((lcn, next - previous));
                        }

                        previous = next;
                    }

                    if (ok || count == 0)
                    {
                        return runs;
                    }

                    vcn = previous;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(input);
                Marshal.FreeHGlobal(output);
            }
        }
    }

    public static SafeFileHandle Open(string path, uint access, uint flags = 0)
    {
        var handle = CreateFileW(path, access, ShareReadWrite, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error, $"{path}: {new Win32Exception(error).Message}");
        }

        return handle;
    }

    public static SafeFileHandle OpenUnbuffered(string path) => Open(path, GenericRead, NoBuffering);

    /// <summary>An NTFS volume's size (its sectors times the sector size); null for other file systems.</summary>
    public static long? NtfsSize(SafeFileHandle volume)
    {
        var output = Marshal.AllocHGlobal(128);
        try
        {
            return DeviceIoControl(volume, 0x00090064, IntPtr.Zero, 0, output, 128, out _, IntPtr.Zero)
                ? Marshal.ReadInt64(output, 8) * Marshal.ReadInt32(output, 40)
                : null;
        }
        finally
        {
            Marshal.FreeHGlobal(output);
        }
    }

    public static long LengthOf(SafeFileHandle handle)
    {
        var output = Marshal.AllocHGlobal(8);
        try
        {
            return DeviceIoControl(handle, IoctlDiskGetLengthInfo, IntPtr.Zero, 0, output, 8, out _, IntPtr.Zero) ? Marshal.ReadInt64(output) : 0;
        }
        finally
        {
            Marshal.FreeHGlobal(output);
        }
    }

    private static void Geometry(SafeFileHandle handle, Disk disk)
    {
        var output = Marshal.AllocHGlobal(256);
        try
        {
            if (DeviceIoControl(handle, IoctlDiskGetDriveGeometryEx, IntPtr.Zero, 0, output, 256, out _, IntPtr.Zero))
            {
                disk.SectorSize = Math.Max(512, Marshal.ReadInt32(output, 20));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(output);
        }
    }

    private static void Storage(SafeFileHandle handle, Disk disk)
    {
        var query = Marshal.AllocHGlobal(12);
        var output = Marshal.AllocHGlobal(4096);
        try
        {
            Marshal.WriteInt32(query, 0, 0); // StorageDeviceProperty
            Marshal.WriteInt32(query, 4, 0); // PropertyStandardQuery
            Marshal.WriteInt32(query, 8, 0);
            if (!DeviceIoControl(handle, IoctlStorageQueryProperty, query, 12, output, 4096, out var returned, IntPtr.Zero))
            {
                return;
            }

            disk.Removable = Marshal.ReadByte(output, 10) != 0;
            disk.BusType = Marshal.ReadInt32(output, 28);
            var vendor = Text(output, Marshal.ReadInt32(output, 12), returned);
            var product = Text(output, Marshal.ReadInt32(output, 16), returned);
            disk.Model = string.Join(" ", new[] { vendor, product }.Where(t => !string.IsNullOrWhiteSpace(t))).Trim();
            disk.Serial = Text(output, Marshal.ReadInt32(output, 24), returned)?.Trim();
        }
        finally
        {
            Marshal.FreeHGlobal(query);
            Marshal.FreeHGlobal(output);
        }
    }

    private static string? Text(IntPtr buffer, int offset, int length) =>
        offset > 0 && offset < length ? Marshal.PtrToStringAnsi(buffer + offset)?.Trim() : null;

    private static void Layout(SafeFileHandle handle, Disk disk)
    {
        var size = 48 + (144 * 128);
        var output = Marshal.AllocHGlobal(size);
        try
        {
            if (!DeviceIoControl(handle, IoctlDiskGetDriveLayoutEx, IntPtr.Zero, 0, output, size, out _, IntPtr.Zero))
            {
                return;
            }

            var style = Marshal.ReadInt32(output, 0);
            var count = Marshal.ReadInt32(output, 4);
            disk.Style = style switch { 0 => "mbr", 1 => "gpt", _ => "raw" };
            disk.DiskId = style switch
            {
                0 => ((uint)Marshal.ReadInt32(output, 8)).ToString("x8", CultureInfo.InvariantCulture),
                1 => Guid(output, 8),
                _ => null,
            };
            for (var i = 0; i < count; i++)
            {
                var entry = output + 48 + (i * 144);
                var partition = new Partition
                {
                    Offset = Marshal.ReadInt64(entry, 8),
                    Length = Marshal.ReadInt64(entry, 16),
                    Number = Marshal.ReadInt32(entry, 24),
                };
                if (Marshal.ReadInt32(entry, 0) == 1)
                {
                    partition.GptType = Guid(entry, 32);
                    partition.GptId = Guid(entry, 48);
                    partition.Attributes = (ulong)Marshal.ReadInt64(entry, 64);
                    partition.Name = Marshal.PtrToStringUni(entry + 72, 36)?.TrimEnd('\0');
                }
                else
                {
                    partition.MbrType = Marshal.ReadByte(entry, 32);
                    partition.Active = Marshal.ReadByte(entry, 33) != 0;
                    if (partition.MbrType == 0)
                    {
                        continue; // an unused slot of the MBR
                    }
                }

                disk.Partitions.Add(partition);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(output);
        }
    }

    private static string Guid(IntPtr buffer, int offset)
    {
        var bytes = new byte[16];
        Marshal.Copy(buffer + offset, bytes, 0, 16);
        return new Guid(bytes).ToString("D");
    }

    private static IEnumerable<(int, long, long)> Extents(SafeFileHandle volume)
    {
        var size = 8 + (24 * 32);
        var output = Marshal.AllocHGlobal(size);
        try
        {
            if (!DeviceIoControl(volume, IoctlVolumeGetVolumeDiskExtents, IntPtr.Zero, 0, output, size, out _, IntPtr.Zero))
            {
                return Array.Empty<(int, long, long)>();
            }

            var count = Marshal.ReadInt32(output);
            var extents = new List<(int, long, long)>();
            for (var i = 0; i < Math.Min(count, 32); i++)
            {
                extents.Add((Marshal.ReadInt32(output, 8 + (i * 24)), Marshal.ReadInt64(output, 16 + (i * 24)), Marshal.ReadInt64(output, 24 + (i * 24))));
            }

            return extents;
        }
        finally
        {
            Marshal.FreeHGlobal(output);
        }
    }

    private static List<string> MountPoints(string volume)
    {
        var buffer = new char[4096];
        if (!GetVolumePathNamesForVolumeNameW(volume, buffer, buffer.Length, out var length) || length <= 1)
        {
            return new List<string>();
        }

        return new string(buffer, 0, (int)length).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, IntPtr input, int inputSize, IntPtr output, int outputSize, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstVolumeW(StringBuilder name, int length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool FindNextVolumeW(IntPtr find, StringBuilder name, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FindVolumeClose(IntPtr find);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformationW(string root, StringBuilder label, int labelLength, out uint serial, out uint maxComponent, out uint flags, StringBuilder fileSystem, int fileSystemLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceW(string root, out uint sectorsPerCluster, out uint bytesPerSector, out uint freeClusters, out uint totalClusters);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceExW(string root, out ulong availableToCaller, out ulong total, out ulong free);

    /// <summary>Size and free space of a volume (its GUID path or a root); zeros if Windows does not tell.</summary>
    public static (long Total, long Free) FreeSpace(string path) =>
        GetDiskFreeSpaceExW(path.EndsWith("\\", StringComparison.Ordinal) ? path : path + "\\", out _, out var total, out var free) ? ((long)total, (long)free) : (0, 0);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumePathNamesForVolumeNameW(string volume, [Out] char[] names, int length, out uint returned);
}

/// <summary>A disk or shadow copy read unbuffered through an aligned buffer; offsets and lengths are sector multiples.</summary>
internal sealed class WindowsRawDevice : IRawDevice
{
    private const int BufferSize = 4 * 1024 * 1024;
    private readonly SafeFileHandle _handle;
    private readonly string _path;
    private readonly IntPtr _buffer;

    public WindowsRawDevice(string path)
    {
        _path = path;
        _handle = WindowsDisks.OpenUnbuffered(path);
        _buffer = VirtualAlloc(IntPtr.Zero, (UIntPtr)BufferSize, 0x3000, 0x04);
        if (_buffer == IntPtr.Zero)
        {
            _handle.Dispose();
            throw new OutOfMemoryException("No aligned read buffer.");
        }
    }

    public void Read(long offset, byte[] buffer, int bufferOffset, int count)
    {
        var done = 0;
        while (done < count)
        {
            var part = Math.Min(BufferSize, count - done);
            if (!SetFilePointerEx(_handle, offset + done, out _, 0) || !ReadFile(_handle, _buffer, part, out var read, IntPtr.Zero))
            {
                var error = Marshal.GetLastWin32Error();
                throw new IOException($"Reading {part} bytes at {offset + done} of {_path} failed: {new Win32Exception(error).Message}", error);
            }

            if (read != part)
            {
                throw new IOException($"Reading {part} bytes at {offset + done} of {_path} returned {read} bytes.");
            }

            Marshal.Copy(_buffer, buffer, bufferOffset + done, read);
            done += read;
        }
    }

    public void Dispose()
    {
        VirtualFree(_buffer, UIntPtr.Zero, 0x8000);
        _handle.Dispose();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(SafeFileHandle handle, IntPtr buffer, int count, out int read, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFilePointerEx(SafeFileHandle handle, long distance, out long position, uint method);

    [DllImport("kernel32.dll")]
    private static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint type, uint protect);

    [DllImport("kernel32.dll")]
    private static extern bool VirtualFree(IntPtr address, UIntPtr size, uint type);
}
