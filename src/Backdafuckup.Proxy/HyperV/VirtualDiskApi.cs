using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Backdafuckup.Core.HyperV;
using Microsoft.Win32.SafeHandles;

namespace Backdafuckup.Proxy.HyperV;

/// <summary>The virtdisk.dll calls the Hyper-V module needs: change tracking state and changed ranges of a VHDX.</summary>
public interface IVirtualDiskApi
{
    /// <summary>Whether RCT is on for the file and its most recent RCT id (<c>GET_VIRTUAL_DISK_INFO_CHANGE_TRACKING_STATE</c>).</summary>
    (bool Enabled, string? MostRecentId) TrackingState(string path);

    /// <summary>The ranges changed since <paramref name="rctId"/>; <see cref="HyperVChanges.NoData"/> when the id is unknown to the file's tracking.</summary>
    HyperVChanges QueryChanges(string path, string rctId, long length);

    /// <summary>
    /// Turns change tracking of a file no VM uses off and on (<c>SetVirtualDiskInformation</c>, CHANGE_TRACKING_STATE) and
    /// answers the new most recent RCT id: ids from before are refused afterwards.
    /// </summary>
    string? ResetTracking(string path);
}

/// <summary>
/// virtdisk.dll (public Win32 API). Spike H1: <c>QueryChangesVirtualDisk</c> accepts only a handle opened with
/// <c>OPEN_VIRTUAL_DISK_VERSION_2</c>, ReadOnly = TRUE and access mask NONE, on the frozen file while its checkpoint
/// exists. Write-capable opens of a disk a VM has open are never used: they stopped the lab host.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class VirtualDiskApi : IVirtualDiskApi
{
    /// <summary>ERROR_VHD_MISSING_CHANGE_TRACKING_INFORMATION: no change tracking data for the given id.</summary>
    public const uint NoTrackingData = 0xC03A0030;

    private const uint ErrorSharingViolation = 32;
    private const uint AccessGetInfo = 0x00080000;
    private const int InfoChangeTrackingState = 15;
    private const int SetInfoChangeTrackingState = 6;

    public (bool Enabled, string? MostRecentId) TrackingState(string path)
    {
        using var handle = OpenForInfo(path);
        const int size = 4096;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.Copy(new byte[size], 0, buffer, size);
            Marshal.WriteInt32(buffer, 0, InfoChangeTrackingState);
            var used = (uint)size;
            var result = GetVirtualDiskInformation(handle, ref used, buffer, out _);
            if (result != 0)
            {
                throw new Win32Exception((int)result, $"GetVirtualDiskInformation({path}, change tracking state) failed: {result}");
            }

            // GET_VIRTUAL_DISK_INFO: Version (4), padding (4), then Enabled (BOOL), NewerChanges (BOOL), MostRecentId (WCHAR[]).
            var enabled = Marshal.ReadInt32(buffer, 8) != 0;
            var id = Marshal.PtrToStringUni(IntPtr.Add(buffer, 16));
            return (enabled, string.IsNullOrEmpty(id) ? null : id);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public HyperVChanges QueryChanges(string path, string rctId, long length)
    {
        using var handle = OpenReadOnlyV2(path);
        var ranges = new List<HyperVRange>();
        var buffer = new QueryRange[8192];
        var offset = 0UL;
        while (offset < (ulong)length)
        {
            var count = (uint)buffer.Length;
            var result = QueryChangesVirtualDisk(handle, rctId, offset, (ulong)length - offset, 0, buffer, ref count, out var processed);
            if (result == NoTrackingData)
            {
                return new HyperVChanges([], NoData: true);
            }

            if (result != 0)
            {
                throw new Win32Exception((int)result, $"QueryChangesVirtualDisk({path}, since {rctId}) failed: 0x{result:X8}");
            }

            for (var i = 0; i < count; i++)
            {
                ranges.Add(new HyperVRange((long)buffer[i].ByteOffset, (long)buffer[i].ByteLength));
            }

            if (processed == 0)
            {
                break;
            }

            offset += processed;
        }

        return new HyperVChanges(ranges, NoData: false);
    }

    public string? ResetTracking(string path)
    {
        // Spike 2026-12-14 (VM off): off and on gives the file a new tracking GUID; the parent of a merged differencing file takes the child's.
        using (var handle = OpenWritableV2(path))
        {
            var info = Marshal.AllocHGlobal(16);
            try
            {
                foreach (var enabled in new[] { false, true })
                {
                    // SET_VIRTUAL_DISK_INFO: Version (4), padding (4), ChangeTrackingEnabled (BOOL) in the union at 8.
                    Marshal.Copy(new byte[16], 0, info, 16);
                    Marshal.WriteInt32(info, 0, SetInfoChangeTrackingState);
                    Marshal.WriteInt32(info, 8, enabled ? 1 : 0);
                    var result = SetVirtualDiskInformation(handle, info);
                    if (result != 0)
                    {
                        throw new Win32Exception((int)result, $"SetVirtualDiskInformation({path}, change tracking {(enabled ? "on" : "off")}) failed: {result}");
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(info);
            }
        }

        return TrackingState(path).MostRecentId;
    }

    /// <summary>OPEN_VIRTUAL_DISK_VERSION_2, writable, access mask NONE: only for a file no VM has open.</summary>
    private static SafeFileHandle OpenWritableV2(string path)
    {
        var type = default(VirtualStorageType);
        var parameters = new byte[64];
        BitConverter.TryWriteBytes(parameters.AsSpan(0), 2);
        var result = OpenVirtualDisk(ref type, path, 0, 0, parameters, out var handle);
        if (result != 0)
        {
            handle.Dispose();
            throw new Win32Exception((int)result, $"OpenVirtualDisk({path}, writable) failed: {result}");
        }

        return handle;
    }

    /// <summary>GET_INFO access; a disk the VM has open (sharing violation) through version 2 with GetInfoOnly.</summary>
    private static SafeFileHandle OpenForInfo(string path)
    {
        var type = default(VirtualStorageType);
        var result = OpenVirtualDisk(ref type, path, AccessGetInfo, 0, null, out var handle);
        if (result == ErrorSharingViolation)
        {
            handle.Dispose();
            var parameters = new byte[64];
            BitConverter.TryWriteBytes(parameters.AsSpan(0), 2);
            BitConverter.TryWriteBytes(parameters.AsSpan(4), 1);
            result = OpenVirtualDisk(ref type, path, 0, 0, parameters, out handle);
        }

        if (result != 0)
        {
            handle.Dispose();
            throw new Win32Exception((int)result, $"OpenVirtualDisk({path}) for information failed: {result}");
        }

        return handle;
    }

    /// <summary>OPEN_VIRTUAL_DISK_VERSION_2 with ReadOnly = TRUE (offset 8), access mask NONE.</summary>
    private static SafeFileHandle OpenReadOnlyV2(string path)
    {
        var type = default(VirtualStorageType);
        var parameters = new byte[64];
        BitConverter.TryWriteBytes(parameters.AsSpan(0), 2);
        BitConverter.TryWriteBytes(parameters.AsSpan(8), 1);
        var result = OpenVirtualDisk(ref type, path, 0, 0, parameters, out var handle);
        if (result != 0)
        {
            handle.Dispose();
            throw new Win32Exception((int)result, $"OpenVirtualDisk({path}, read-only) failed: {result}");
        }

        return handle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VirtualStorageType
    {
        public uint DeviceId;
        public Guid VendorId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QueryRange
    {
        public ulong ByteOffset;
        public ulong ByteLength;
        public ulong Reserved;
    }

    [DllImport("virtdisk.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint OpenVirtualDisk(ref VirtualStorageType type, string path, uint access, uint flags, byte[]? parameters, out SafeFileHandle handle);

    [DllImport("virtdisk.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint QueryChangesVirtualDisk(SafeFileHandle handle, string changeTrackingId, ulong byteOffset, ulong byteLength, uint flags,
        [Out] QueryRange[] ranges, ref uint rangeCount, out ulong processedLength);

    [DllImport("virtdisk.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetVirtualDiskInformation(SafeFileHandle handle, ref uint size, IntPtr info, out uint used);

    [DllImport("virtdisk.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint SetVirtualDiskInformation(SafeFileHandle handle, IntPtr info);
}
