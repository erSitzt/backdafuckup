using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Backdafuckup.Proxy.Windows;

/// <summary>A disk as Windows lists it: <c>\\.\PhysicalDriveN</c> (the multipath disk with MPIO, one per LUN).</summary>
/// <param name="Naa">The LUN's NAA identifier from VPD page 0x83 (lower-case hex), or null.</param>
public sealed record WindowsDisk(int Number, string Path, long SizeBytes, int SectorSize, string? Naa, string? Model);

/// <summary>The Windows disk calls the proxy needs, behind an interface so the logic is tested on Linux.</summary>
public interface IWindowsDisks
{
    IReadOnlyList<WindowsDisk> List();

    /// <summary>Opens a disk for reading only, without the cache: every read must be sector-aligned (<see cref="AlignedDiskDevice"/>).</summary>
    SafeFileHandle OpenRead(WindowsDisk disk);
}

/// <summary>
/// Lists disks one at a time, each within a time limit: a disk that does not answer (its LUN gone, or the disk of an instant
/// recovery waiting for its source, which needs this agent connected to the server first) is left out of the list instead of
/// holding it up, and is asked again once its earlier query came back.
/// </summary>
public sealed class DiskListing(Func<IReadOnlyList<int>> numbers, Func<int, WindowsDisk?> read, Action<string>? log = null, TimeSpan? limit = null)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, Task<WindowsDisk?>> _hanging = new();

    public TimeSpan Limit { get; } = limit ?? TimeSpan.FromSeconds(5);

    public IReadOnlyList<WindowsDisk> List()
    {
        var disks = new List<WindowsDisk>();
        foreach (var number in numbers())
        {
            if (_hanging.TryGetValue(number, out var earlier))
            {
                if (!earlier.IsCompleted)
                {
                    continue;
                }

                _hanging.TryRemove(number, out _);
                log?.Invoke($"Disk {number} answers again.");
            }

            // Its own thread: a disk that hangs holds that thread, not one of the pool's.
            var query = Task.Factory.StartNew(() => read(number), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            if (!((IAsyncResult)query).AsyncWaitHandle.WaitOne(Limit))
            {
                _hanging[number] = query;
                log?.Invoke($"Disk {number} did not answer within {Limit.TotalSeconds.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)} s; it is left out of this agent's disk list until it does.");
                continue;
            }

            if (query is { IsCompletedSuccessfully: true, Result: { } disk })
            {
                disks.Add(disk);
            }
        }

        return disks;
    }
}

/// <summary><see cref="IWindowsDisks"/> through <c>DeviceIoControl</c>; nothing is ever opened for writing.</summary>
[SupportedOSPlatform("windows")]
public sealed class Win32Disks : IWindowsDisks
{
    /// <summary>Disk numbers can have gaps after LUNs went away: without the list of devices, the whole range is looked at.</summary>
    private const int MaxDiskNumber = 1024;

    private readonly DiskListing _listing;

    /// <param name="log">Where a disk that does not answer is named.</param>
    public Win32Disks(Action<string>? log = null)
    {
        _listing = new DiskListing(Numbers, Read, log);
    }

    private const uint GenericRead = 0x80000000;
    private const uint ShareReadWrite = 0x3;
    private const uint OpenExisting = 3;
    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const uint IoctlDiskGetLengthInfo = 0x0007405C;
    private const int StorageDeviceProperty = 0;
    private const int StorageDeviceUniqueIdProperty = 3;
    private const int StorageAccessAlignmentProperty = 6;

    /// <summary>FILE_FLAG_NO_BUFFERING: .NET passes it through to CreateFile.</summary>
    private const FileOptions NoBuffering = (FileOptions)0x20000000;

    public IReadOnlyList<WindowsDisk> List() => _listing.List();

    private static WindowsDisk? Read(int number)
    {
        var path = $@"\\.\PhysicalDrive{number}";
        using var handle = CreateFileW(path, GenericRead, ShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            return null;
        }

        var length = new byte[8];
        var size = DeviceIoControl(handle, IoctlDiskGetLengthInfo, null, 0, length, length.Length, out _, IntPtr.Zero) ? BitConverter.ToInt64(length, 0) : 0;
        var uniqueId = Query(handle, StorageDeviceUniqueIdProperty);
        var device = Query(handle, StorageDeviceProperty);
        var alignment = Query(handle, StorageAccessAlignmentProperty);
        return new WindowsDisk(number, path, size, alignment is null ? 512 : WindowsStorageLayout.LogicalSector(alignment),
            uniqueId is null ? null : WindowsStorageLayout.NaaFromUniqueId(uniqueId), device is null ? null : WindowsStorageLayout.Model(device));
    }

    /// <summary>The numbers of the PhysicalDriveN devices there are, from the object manager's names (no I/O to any disk).</summary>
    private static IReadOnlyList<int> Numbers()
    {
        for (var size = 64 * 1024; size <= 16 * 1024 * 1024; size *= 4)
        {
            var buffer = new char[size];
            var length = QueryDosDeviceW(null, buffer, buffer.Length);
            if (length == 0)
            {
                if (Marshal.GetLastWin32Error() == InsufficientBuffer)
                {
                    continue;
                }

                break;
            }

            return [.. new string(buffer, 0, (int)length).Split('\0')
                .Where(n => n.StartsWith("PhysicalDrive", StringComparison.OrdinalIgnoreCase))
                .Select(n => int.TryParse(n.AsSpan("PhysicalDrive".Length), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : -1)
                .Where(n => n >= 0)
                .Distinct()
                .Order()];
        }

        return [.. Enumerable.Range(0, MaxDiskNumber)];
    }

    private const int InsufficientBuffer = 122;

    public SafeFileHandle OpenRead(WindowsDisk disk)
    {
        ArgumentNullException.ThrowIfNull(disk);
        return File.OpenHandle(disk.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, NoBuffering);
    }

    private static byte[]? Query(SafeFileHandle handle, int property)
    {
        var query = new byte[12];
        BitConverter.GetBytes(property).CopyTo(query, 0);
        var answer = new byte[16 * 1024];
        if (!DeviceIoControl(handle, IoctlStorageQueryProperty, query, query.Length, answer, answer.Length, out var returned, IntPtr.Zero) || returned <= 0)
        {
            return null;
        }

        return answer.AsSpan(0, returned).ToArray();
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint QueryDosDeviceW(string? deviceName, [Out] char[] targetPath, int max);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[]? input, int inputLength, byte[] output, int outputLength, out int returned, IntPtr overlapped);
}
