using System.Runtime.InteropServices;

namespace Backdafuckup.Storage;

/// <summary>Crash-safe file writes: write to a temp file on the same file system, flush to disk, rename.</summary>
internal static partial class AtomicFile
{
    /// <summary>Writes <paramref name="content"/> to <paramref name="path"/> atomically.</summary>
    /// <returns>False if <paramref name="path"/> already existed and <paramref name="overwrite"/> is false.</returns>
    public static async Task<bool> WriteAsync(string tempDirectory, string path, ReadOnlyMemory<byte> content, bool overwrite, CancellationToken cancellationToken)
    {
        var temp = Path.Combine(tempDirectory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous))
            {
                await stream.WriteAsync(content, cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            try
            {
                Move(temp, path, overwrite);
                return true;
            }
            catch (IOException) when (!overwrite && File.Exists(path))
            {
                return false;
            }
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    /// <summary>
    /// Renames a file durably: on Windows with MOVEFILE_WRITE_THROUGH (the rename is on disk when it returns; Windows has
    /// no directory fsync), elsewhere as <see cref="File.Move(string, string, bool)"/> followed by <see cref="SyncDirectory"/>
    /// where the caller needs it.
    /// </summary>
    public static void Move(string source, string destination, bool overwrite = false)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.Move(source, destination, overwrite);
            return;
        }

        const uint replaceExisting = 0x1, writeThrough = 0x8;
        if (!MoveFileExW(Path.GetFullPath(source), Path.GetFullPath(destination), writeThrough | (overwrite ? replaceExisting : 0)))
        {
            var error = Marshal.GetLastPInvokeError();
            throw new IOException($"Moving '{source}' to '{destination}' failed: {Marshal.GetPInvokeErrorMessage(error)}", error switch
            {
                80 or 183 => unchecked((int)0x80070050), // the file exists, as File.Move reports it
                _ => unchecked((int)(0x80070000 | (uint)error)),
            });
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveFileExW(string existing, string replacement, uint flags);

    /// <summary>Makes directory entries (created/renamed files) durable. No-op on Windows (see <see cref="Move"/>).</summary>
    public static void SyncDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var fd = Open(directory, 0 /* O_RDONLY */);
        if (fd < 0)
        {
            return;
        }

        try
        {
            _ = Fsync(fd);
        }
        finally
        {
            _ = Close(fd);
        }
    }

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Open(string path, int flags);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int Fsync(int fd);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int Close(int fd);
}
