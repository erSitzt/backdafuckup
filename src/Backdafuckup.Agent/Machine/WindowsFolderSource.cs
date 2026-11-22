using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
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
/// </summary>
internal sealed class WindowsFolderSource : IFolderSource
{
    private const long UnixEpochFileTime = 116444736000000000;

    private readonly string _root;

    public WindowsFolderSource(string root)
    {
        _root = root.EndsWith("\\", StringComparison.Ordinal) ? root : root + "\\";
        WindowsRestoreFileSystem.EnablePrivileges();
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
    private const uint IoReparseTagMountPoint = 0xA0000003;
    private const uint IoReparseTagSymlink = 0xA000000C;
    private const uint IoReparseTagAppExecLink = 0x8000001B;
    private const uint FsctlGetReparsePoint = 0x000900A8;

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
}
