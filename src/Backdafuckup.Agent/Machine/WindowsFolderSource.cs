using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Backdafuckup.Agent.Core.Machine;
using Microsoft.Win32.SafeHandles;

namespace Backdafuckup.Agent.Machine;

/// <summary>
/// A volume's shadow copy read file by file (<c>\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopyN\</c>): folders listed with
/// GetFileInformationByHandleEx(FileIdBothDirectoryInfo), which gives the change time and the file id of every entry in one
/// pass; everything opened with backup semantics (SeBackupPrivilege), so ACLs do not stop the agent. Junctions and symbolic
/// links are recorded with their target, never followed; so are app execution aliases (WindowsApps), with the program they
/// start. The number of hard links is not read (1): a hard-linked file is stored once per name, its content deduplicated.
/// <para>Files are stamped (spec 2026-12-04-1144-folder-change-detection) from the shadow copy itself: on NTFS with a digest
/// of their file record (FSCTL_GET_NTFS_FILE_RECORD on the shadow copy's volume), on ReFS with their change journal number
/// (FSCTL_READ_FILE_USN_DATA); other file systems keep no such record.</para>
/// <para>The loaded registry hives on the volume (the system's hive list, <c>HKLM\SYSTEM\CurrentControlSet\Control\hivelist</c>,
/// mapped to the volume by its device name) are named for the always-read list: Windows writes them without new times.</para>
/// </summary>
internal sealed class WindowsFolderSource : IFolderSource, IFolderStamps, IFolderAlwaysRead
{
    private const long UnixEpochFileTime = 116444736000000000;

    private readonly string _root;
    private readonly string? _volume;
    private readonly Lazy<FolderStampInfo> _stamps;
    private readonly Lazy<FolderAlwaysRead> _alwaysRead;
    private SafeFileHandle? _device;
    private HashAlgorithm? _sha;
    private byte[] _record = new byte[12 + 4096];

    /// <param name="root">The shadow copy's root (<c>\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopyN\</c>).</param>
    /// <param name="volume">The volume it is a copy of (<c>\\?\Volume{…}\</c>), for its change journal when the copy does not answer.</param>
    public WindowsFolderSource(string root, string? volume = null)
    {
        _root = root.EndsWith("\\", StringComparison.Ordinal) ? root : root + "\\";
        _volume = volume;
        _stamps = new Lazy<FolderStampInfo>(OpenStamps);
        _alwaysRead = new Lazy<FolderAlwaysRead>(LoadedHives);
        WindowsRestoreFileSystem.EnablePrivileges();
    }

    public FolderStampInfo Stamps => _stamps.Value;

    public FolderAlwaysRead AlwaysRead => _alwaysRead.Value;

    /// <summary>The hives of the system's hive list that lie on the volume this is a copy of.</summary>
    private FolderAlwaysRead LoadedHives()
    {
        if (string.IsNullOrEmpty(_volume))
        {
            return new FolderAlwaysRead { Remark = "the volume of the shadow copy is not known" };
        }

        // \\?\Volume{…}\ → Volume{…} → \Device\HarddiskVolumeN, the form the hive list names files in.
        var name = _volume!.TrimEnd('\\');
        name = name.StartsWith(@"\\?\", StringComparison.Ordinal) ? name.Substring(4) : name;
        var target = new StringBuilder(1024);
        if (QueryDosDeviceW(name, target, target.Capacity) == 0)
        {
            return new FolderAlwaysRead { Remark = $"the device of {_volume} cannot be found: {new Win32Exception(Marshal.GetLastWin32Error()).Message}" };
        }

        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\hivelist");
            if (key is null)
            {
                return new FolderAlwaysRead { Remark = @"HKLM\SYSTEM\CurrentControlSet\Control\hivelist does not exist" };
            }

            var list = new List<string>();
            foreach (var value in key.GetValueNames())
            {
                if (key.GetValue(value) is string file)
                {
                    list.Add(file);
                }
            }

            return new FolderAlwaysRead { Hives = RegistryHives.OnVolume(list, target.ToString()) };
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return new FolderAlwaysRead { Remark = $@"HKLM\SYSTEM\CurrentControlSet\Control\hivelist cannot be read: {ex.Message}" };
        }
    }

    public FolderEntry Root()
    {
        using var handle = Open(_root, FileListDirectory | FileReadAttributes, FileFlagBackupSemantics);
        var basic = new FileBasicInfo();
        if (!GetFileInformationByHandleEx(handle, FileBasicInfoClass, out basic, Marshal.SizeOf<FileBasicInfo>()))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Reading the root of {_root} failed");
        }

        return new FolderEntry { Name = string.Empty, Kind = FolderEntryKind.Directory, MtimeNs = Ns(basic.LastWriteTime), CtimeNs = Ns(basic.ChangeTime) };
    }

    public IReadOnlyList<FolderEntry> List(string path)
    {
        var folder = Full(path);
        using var handle = Open(folder.EndsWith("\\", StringComparison.Ordinal) ? folder : folder + "\\", FileListDirectory | FileReadAttributes, FileFlagBackupSemantics);
        var entries = new List<FolderEntry>();
        var buffer = Marshal.AllocHGlobal(BufferSize);
        try
        {
            var infoClass = FileIdBothDirectoryRestartInfoClass;
            while (true)
            {
                if (!GetFileInformationByHandleEx(handle, infoClass, buffer, BufferSize))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error == ErrorNoMoreFiles)
                    {
                        break;
                    }

                    throw new Win32Exception(error, $"Listing {Shown(path)} failed");
                }

                infoClass = FileIdBothDirectoryInfoClass;
                var offset = 0;
                while (true)
                {
                    var entry = buffer + offset;
                    var next = Marshal.ReadInt32(entry, 0);
                    var nameLength = Marshal.ReadInt32(entry, 60);
                    var name = Marshal.PtrToStringUni(entry + 104, nameLength / 2);
                    if (name != "." && name != "..")
                    {
                        entries.Add(Entry(path, name, entry));
                    }

                    if (next == 0)
                    {
                        break;
                    }

                    offset += next;
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return entries;
    }

    public Stream OpenRead(string path)
    {
        var handle = Open(Full(path), GenericRead, FileFlagBackupSemantics | FileFlagSequentialScan);
        return new FileStream(handle, FileAccess.Read, 1024 * 1024, false);
    }

    public void Dispose()
    {
        _device?.Dispose();
        _sha?.Dispose();
    }

    public byte[]? Stamp(string path, FolderEntry entry)
    {
        if (entry is null)
        {
            throw new ArgumentNullException(nameof(entry));
        }

        var info = Stamps;
        try
        {
            return info.Kind == FolderStamps.NtfsRecord ? RecordStamp(entry.FileId)
                : info.Kind == FolderStamps.Usn ? UsnStamp(path)
                : null;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>How this volume's files are stamped: its file system, and for NTFS a handle on the shadow copy's volume.</summary>
    private FolderStampInfo OpenStamps()
    {
        var fileSystem = new StringBuilder(64);
        if (!GetVolumeInformationW(_root, null, 0, out var serial, out _, out _, fileSystem, fileSystem.Capacity))
        {
            return new FolderStampInfo { Missing = $"the file system of {_root} cannot be read ({new Win32Exception(Marshal.GetLastWin32Error()).Message})", ReadAll = true };
        }

        var name = fileSystem.ToString();
        if (string.Equals(name, "NTFS", StringComparison.OrdinalIgnoreCase))
        {
            var device = CreateFileW(_root.TrimEnd('\\'), GenericRead, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (device.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                device.Dispose();
                return new FolderStampInfo { Missing = $"the shadow copy {_root.TrimEnd('\\')} cannot be opened as a volume ({new Win32Exception(error).Message})", ReadAll = true };
            }

            var data = new byte[128];
            if (!DeviceIoControl(device, FsctlGetNtfsVolumeData, IntPtr.Zero, 0, data, data.Length, out var got, IntPtr.Zero) || got < 56)
            {
                var error = Marshal.GetLastWin32Error();
                device.Dispose();
                return new FolderStampInfo { Missing = $"the NTFS data of the shadow copy {_root.TrimEnd('\\')} cannot be read ({new Win32Exception(error).Message})", ReadAll = true };
            }

            var recordSize = BitConverter.ToInt32(data, 48);
            _record = new byte[12 + Math.Max(1024, recordSize)];
            _device = device;
            _sha = Sha256();
            var (journal, remark) = Journal();
            return new FolderStampInfo { Kind = FolderStamps.NtfsRecord, Identity = $"{BitConverter.ToUInt64(data, 0):X16}/{journal}", Remark = remark };
        }

        if (string.Equals(name, "ReFS", StringComparison.OrdinalIgnoreCase))
        {
            var (journal, remark) = Journal();
            if (remark is not null)
            {
                return new FolderStampInfo { Missing = $"the ReFS volume {_root.TrimEnd('\\')} keeps no change journal ({remark})" };
            }

            _sha = Sha256();
            return new FolderStampInfo { Kind = FolderStamps.Usn, Identity = $"{serial:X8}/{journal}" };
        }

        return new FolderStampInfo { Missing = $"the file system of the volume is {name}, which keeps no file records to compare" };
    }

    /// <summary>The id of the volume's change journal, from the shadow copy or else the volume itself; with a remark if it is off.</summary>
    private (string Id, string? Remark) Journal()
    {
        var error = 0;
        foreach (var path in new[] { _root, _volume })
        {
            if (string.IsNullOrEmpty(path))
            {
                continue;
            }

            try
            {
                using var handle = Open(path!.EndsWith("\\", StringComparison.Ordinal) ? path : path + "\\", FileReadAttributes, FileFlagBackupSemantics);
                var data = new byte[80];
                if (DeviceIoControl(handle, FsctlQueryUsnJournal, IntPtr.Zero, 0, data, data.Length, out var got, IntPtr.Zero) && got >= 8)
                {
                    return (BitConverter.ToUInt64(data, 0).ToString("X16", System.Globalization.CultureInfo.InvariantCulture), null);
                }

                error = Marshal.GetLastWin32Error();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = ex.HResult & 0xFFFF;
            }
        }

        return error == ErrorJournalNotActive
            ? ("none", "the volume's change journal is off: content written without new times or size is found only by the always-read list and when every file is read")
            : ("unknown", $"the volume's change journal cannot be queried ({new Win32Exception(error).Message}); content written without new times or size may be found only when every file is read");
    }

    /// <summary>The digest of a file's record (and its extension records) in the shadow copy; null if the record is not the file's.</summary>
    private byte[]? RecordStamp(ulong fileReference)
    {
        if (_device is null || _sha is null || fileReference == 0)
        {
            return null;
        }

        var records = new List<(byte[] Record, int Used)>();
        var baseRecord = ReadRecord(fileReference);
        if (baseRecord is null)
        {
            return null;
        }

        records.Add(baseRecord.Value);
        foreach (var extension in NtfsRecordStamp.ExtensionRecords(baseRecord.Value.Record, baseRecord.Value.Record.Length, fileReference))
        {
            var part = ReadRecord(extension);
            if (part is null || NtfsRecordStamp.BaseRecord(part.Value.Record) != (fileReference & 0x0000FFFFFFFFFFFF))
            {
                return null;
            }

            records.Add(part.Value);
        }

        return NtfsRecordStamp.Digest(_sha, records);
    }

    /// <summary>One file record, canonical; null if the file system answers with another record (the one asked for is not in use).</summary>
    private (byte[] Record, int Used)? ReadRecord(ulong fileReference)
    {
        var input = BitConverter.GetBytes((long)fileReference);
        if (!DeviceIoControl(_device!, FsctlGetNtfsFileRecord, input, input.Length, _record, _record.Length, out var got, IntPtr.Zero) || got < 12)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Reading file record {fileReference & 0x0000FFFFFFFFFFFF} of {_root} failed");
        }

        // NTFS_FILE_RECORD_OUTPUT_BUFFER: the record's file reference, its length, the record.
        var answered = BitConverter.ToUInt64(_record, 0);
        var length = Math.Min(BitConverter.ToInt32(_record, 8), got - 12);
        if ((answered & 0x0000FFFFFFFFFFFF) != (fileReference & 0x0000FFFFFFFFFFFF) || length <= 0)
        {
            return null;
        }

        var record = new byte[length];
        Buffer.BlockCopy(_record, 12, record, 0, length);
        if (!NtfsRecordStamp.IsRecordOf(record, length, fileReference))
        {
            return null;
        }

        var used = NtfsRecordStamp.Canonicalize(record, length);
        return used < 0 ? null : (record, used);
    }

    /// <summary>A file's change journal number (ReFS): opened for its attributes only, so a file held open by others still answers.</summary>
    private byte[]? UsnStamp(string path)
    {
        using var handle = Open(Full(path), FileReadAttributes, FileFlagBackupSemantics | FileFlagOpenReparsePoint);
        var output = new byte[1024];
        if (!DeviceIoControl(handle, FsctlReadFileUsnData, new byte[] { 2, 0, 3, 0 }, 4, output, output.Length, out var got, IntPtr.Zero) || got < 32)
        {
            return null;
        }

        // USN_RECORD_V2: the number at 24; V3 (128-bit file ids): at 40.
        var major = BitConverter.ToUInt16(output, 4);
        var usn = major == 3 ? BitConverter.ToInt64(output, 40) : BitConverter.ToInt64(output, 24);
        return usn == 0 ? null : NtfsRecordStamp.Digest(_sha!, new[] { (BitConverter.GetBytes(usn), 8) });
    }

    /// <summary>One FILE_ID_BOTH_DIR_INFO: times at 24/32, size at 40, attributes at 56, the reparse tag in EaSize at 64, the file id at 96.</summary>
    private FolderEntry Entry(string folder, string name, IntPtr info)
    {
        var attributes = (uint)Marshal.ReadInt32(info, 56);
        var entry = new FolderEntry
        {
            Name = name,
            MtimeNs = Ns(Marshal.ReadInt64(info, 24)),
            CtimeNs = Ns(Marshal.ReadInt64(info, 32)),
            Size = Marshal.ReadInt64(info, 40),
            FileId = (ulong)Marshal.ReadInt64(info, 96),
            Kind = (attributes & FileAttributeDirectory) != 0 ? FolderEntryKind.Directory : FolderEntryKind.File,

            // A cloud placeholder (OneDrive Files On-Demand) or a file moved to remote storage: its content is not here.
            OnlineOnly = (attributes & FileAttributeDirectory) == 0 && (attributes & (FileAttributeOffline | FileAttributeRecallOnOpen | FileAttributeRecallOnDataAccess)) != 0,
        };
        if ((attributes & FileAttributeReparsePoint) != 0)
        {
            var tag = (uint)Marshal.ReadInt32(info, 64);
            if (tag == IoReparseTagMountPoint || tag == IoReparseTagSymlink || tag == IoReparseTagAppExecLink)
            {
                entry.Kind = FolderEntryKind.Link;
                entry.Size = 0;
                entry.LinkTarget = Target(Combine(folder, name));
            }
        }

        return entry;
    }

    /// <summary>A junction's or symbolic link's target as Windows shows it (its print name).</summary>
    private string Target(string path)
    {
        try
        {
            using var handle = Open(Full(path), FileReadAttributes, FileFlagBackupSemantics | FileFlagOpenReparsePoint);
            var buffer = new byte[16 * 1024];
            if (!DeviceIoControl(handle, FsctlGetReparsePoint, IntPtr.Zero, 0, buffer, buffer.Length, out var returned, IntPtr.Zero) || returned < 16)
            {
                return string.Empty;
            }

            var tag = BitConverter.ToUInt32(buffer, 0);
            if (tag == IoReparseTagAppExecLink)
            {
                // Version, then NUL-terminated strings: package, app user model id, the program it starts, …
                var strings = Encoding.Unicode.GetString(buffer, 12, Math.Max(0, Math.Min(returned, 8 + BitConverter.ToUInt16(buffer, 4)) - 12)).Split('\0');
                return strings.Length > 2 ? strings[2] : string.Empty;
            }

            // REPARSE_DATA_BUFFER: tag, data length, reserved, then the name offsets; a symbolic link has 4 bytes of flags more.
            var pathBuffer = tag == IoReparseTagSymlink ? 20 : 16;
            var printOffset = BitConverter.ToUInt16(buffer, 12);
            var printLength = BitConverter.ToUInt16(buffer, 14);
            if (printLength == 0)
            {
                var substituteOffset = BitConverter.ToUInt16(buffer, 8);
                var substituteLength = BitConverter.ToUInt16(buffer, 10);
                return Encoding.Unicode.GetString(buffer, pathBuffer + substituteOffset, substituteLength);
            }

            return Encoding.Unicode.GetString(buffer, pathBuffer + printOffset, printLength);
        }
        catch (Exception ex) when (ex is Win32Exception or ArgumentException)
        {
            return string.Empty;
        }
    }

    private string Full(string path) => path.Length == 0 ? _root : _root + path;

#if NET48
    private static HashAlgorithm Sha256() => new SHA256Cng();
#else
    private static HashAlgorithm Sha256() => SHA256.Create();
#endif

    private static string Combine(string folder, string name) => folder.Length == 0 ? name : folder + "\\" + name;

    private static string Shown(string path) => path.Length == 0 ? "the volume's root" : path;

    private static long Ns(long fileTime) => fileTime <= 0 ? 0 : (fileTime - UnixEpochFileTime) * 100;

    private static SafeFileHandle Open(string path, uint access, uint flags)
    {
        var handle = CreateFileW(path, access, FileShareRead | FileShareWrite | FileShareDelete, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw error == 5
                ? new UnauthorizedAccessException($"Access to {path} is denied.")
                : new IOException($"Opening {path} failed: {new Win32Exception(error).Message}", error);
        }

        return handle;
    }

    private const int BufferSize = 64 * 1024;
    private const int FileBasicInfoClass = 0;
    private const int FileIdBothDirectoryInfoClass = 10;
    private const int FileIdBothDirectoryRestartInfoClass = 11;
    private const int ErrorNoMoreFiles = 18;
    private const uint GenericRead = 0x80000000;
    private const uint FileListDirectory = 0x0001;
    private const uint FileReadAttributes = 0x0080;
    private const uint FileShareRead = 1;
    private const uint FileShareWrite = 2;
    private const uint FileShareDelete = 4;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagSequentialScan = 0x08000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileAttributeDirectory = 0x10;
    private const uint FileAttributeReparsePoint = 0x400;
    private const uint FileAttributeOffline = 0x1000;
    private const uint FileAttributeRecallOnOpen = 0x40000;
    private const uint FileAttributeRecallOnDataAccess = 0x400000;
    private const uint IoReparseTagMountPoint = 0xA0000003;
    private const uint IoReparseTagSymlink = 0xA000000C;
    private const uint IoReparseTagAppExecLink = 0x8000001B;
    private const uint FsctlGetReparsePoint = 0x000900A8;
    private const uint FsctlGetNtfsVolumeData = 0x00090064;
    private const uint FsctlGetNtfsFileRecord = 0x00090068;
    private const uint FsctlQueryUsnJournal = 0x000900F4;
    private const uint FsctlReadFileUsnData = 0x000900EB;
    private const int ErrorJournalNotActive = 1179;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInfo
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, IntPtr info, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, out FileBasicInfo info, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, IntPtr input, int inputSize, byte[] output, int outputSize, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputSize, byte[] output, int outputSize, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int QueryDosDeviceW(string deviceName, StringBuilder targetPath, int max);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationW(
        string rootPath, StringBuilder? volumeName, int volumeNameSize, out uint serialNumber, out uint maxComponentLength, out uint flags, StringBuilder fileSystemName, int fileSystemNameSize);
}
