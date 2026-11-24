using System.Runtime.InteropServices;

namespace Backdafuckup.Storage;

/// <summary>Flushes all dirty data of the file system that contains a path (Linux: syncfs; Windows: FlushFileBuffers on the volume). No-op elsewhere.</summary>
internal static partial class FileSystemSync
{
    public static void SyncFileSystem(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            FlushVolume(path);
            return;
        }

        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var fd = Open(path, 0 /* O_RDONLY */);
        if (fd < 0)
        {
            return;
        }

        try
        {
            if (SyncFs(fd) != 0)
            {
                throw new IOException($"syncfs failed for '{path}' (errno {Marshal.GetLastPInvokeError()}).");
            }
        }
        finally
        {
            _ = Close(fd);
        }
    }

    /// <summary>
    /// Windows: flushes the volume that holds <paramref name="path"/> (needs administrator rights, which the proxy's agent
    /// and the server's service have). Without a drive letter (a UNC path) nothing is done: the files are flushed one by one.
    /// </summary>
    private static void FlushVolume(string path)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(path));
        if (root is not { Length: >= 2 } || root[1] != ':' || !char.IsAsciiLetter(root[0]))
        {
            return;
        }

        // Best effort: the files themselves were flushed when written, and renames are write-through. Without administrator
        // rights (a test run) or for a volume that cannot be opened, nothing more is done.
        try
        {
            using var volume = File.OpenHandle($@"\\.\{root[0]}:", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            _ = FlushFileBuffers(volume);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "FlushFileBuffers", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FlushFileBuffers(Microsoft.Win32.SafeHandles.SafeFileHandle handle);

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Open(string path, int flags);

    [LibraryImport("libc", EntryPoint = "syncfs", SetLastError = true)]
    private static partial int SyncFs(int fd);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int Close(int fd);
}
