using Backdafuckup.Core.HyperV;
using Backdafuckup.Vhdx;

namespace Backdafuckup.Proxy.HyperV;

/// <summary>A device that must be completed before it is closed (a VHDX being written gets its BAT and headers).</summary>
public interface ICompletingDevice
{
    Task CompleteAsync(CancellationToken cancellationToken);
}

/// <summary>
/// VHDX files of a Hyper-V host opened for the server like a block device: a checkpoint's frozen file with its
/// differencing parents, read-only while the VM runs, a new file a restore writes, or an existing file a quick rollback
/// writes into in place.
/// </summary>
public static class VhdxDevices
{
    /// <summary>Only these files are opened (no arbitrary files of the host).</summary>
    public static bool IsVirtualDisk(string path) =>
        path.EndsWith(".vhdx", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".avhdx", StringComparison.OrdinalIgnoreCase);

    public static async Task<IOpenDevice> OpenAsync(string path, VhdxCreateRequest? create, bool update, CancellationToken cancellationToken)
    {
        if (!IsVirtualDisk(path) || !System.IO.Path.IsPathFullyQualified(path))
        {
            throw new InvalidOperationException($"{path} is not the full path of a VHDX file.");
        }

        if (update)
        {
            // A plain file open: a VM that runs on the file keeps it from being opened for writing (no virtdisk handle).
            var updater = await VhdxUpdater.OpenFileAsync(path, cancellationToken).ConfigureAwait(false);
            return new UpdateDevice(updater, new ProxyDevice(System.IO.Path.GetFileName(path), path, updater.Capacity, null, "vhdx"));
        }

        if (create is null)
        {
            var chain = await VhdxChain.OpenFilesAsync(path, cancellationToken).ConfigureAwait(false);
            return new ReadDevice(chain, new ProxyDevice(System.IO.Path.GetFileName(path), path, chain.Capacity, chain.VirtualDiskId.ToString("N"), "vhdx"));
        }

        if (!path.EndsWith(".vhdx", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"{path}: a new disk is a .vhdx file.");
        }

        if (System.IO.Path.GetDirectoryName(path) is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
        }

        var target = FileVhdxTarget.Create(path);
        var writer = VhdxWriter.Create(target, new VhdxCreateOptions(create.VirtualSize, create.DiskId,
            LogicalSectorSize: create.LogicalSectorSize, PhysicalSectorSize: create.PhysicalSectorSize));
        return new WriteDevice(writer, new ProxyDevice(System.IO.Path.GetFileName(path), path, create.VirtualSize, create.DiskId.ToString("N"), "vhdx"));
    }

    private sealed class ReadDevice(VhdxChain chain, ProxyDevice device) : IOpenDevice
    {
        public ProxyDevice Device => device;

        public long Size => chain.Capacity;

        public bool ReadOnly => true;

        public ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken) => chain.ReadAsync(offset, destination, cancellationToken);

        public ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken) =>
            throw new InvalidOperationException($"{device.Path} is open read-only.");

        public ValueTask FlushAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask WriteZeroesAsync(long offset, long length, CancellationToken cancellationToken) =>
            throw new InvalidOperationException($"{device.Path} is open read-only.");

        public void Dispose() => chain.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    /// <summary>An existing VHDX written in place: reads are refused (a rollback only writes), zeros are written as data.</summary>
    private sealed class UpdateDevice(VhdxUpdater updater, ProxyDevice device) : IOpenDevice, ICompletingDevice
    {
        private static readonly ReadOnlyMemory<byte> Zeros = new byte[1024 * 1024];

        public ProxyDevice Device => device;

        public long Size => updater.Capacity;

        public bool ReadOnly => false;

        public ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken) =>
            throw new InvalidOperationException($"{device.Path} is being written in place; it is not read through this handle.");

        public ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken) => updater.WriteAsync(offset, data, cancellationToken);

        public ValueTask FlushAsync(CancellationToken cancellationToken) => updater.FlushAsync(cancellationToken);

        public async ValueTask WriteZeroesAsync(long offset, long length, CancellationToken cancellationToken)
        {
            for (var done = 0L; done < length;)
            {
                var n = (int)Math.Min(Zeros.Length, length - done);
                await updater.WriteAsync(offset + done, Zeros[..n], cancellationToken).ConfigureAwait(false);
                done += n;
            }
        }

        public async Task CompleteAsync(CancellationToken cancellationToken) => await updater.FlushAsync(cancellationToken).ConfigureAwait(false);

        public void Dispose() => updater.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    /// <summary>A new VHDX being written: reads are refused (a restore only writes), zeros stay unallocated where they can.</summary>
    private sealed class WriteDevice(VhdxWriter writer, ProxyDevice device) : IOpenDevice, ICompletingDevice
    {
        private static readonly ReadOnlyMemory<byte> Zeros = new byte[1024 * 1024];

        private int _completed;

        public ProxyDevice Device => device;

        public long Size => writer.Capacity;

        public bool ReadOnly => false;

        public ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken) =>
            throw new InvalidOperationException($"{device.Path} is being written; it cannot be read back.");

        public ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken) => writer.WriteAsync(offset, data, cancellationToken);

        public ValueTask FlushAsync(CancellationToken cancellationToken) => writer.FlushAsync(cancellationToken);

        public async ValueTask WriteZeroesAsync(long offset, long length, CancellationToken cancellationToken)
        {
            for (var done = 0L; done < length;)
            {
                var n = (int)Math.Min(Zeros.Length, length - done);
                await writer.WriteAsync(offset + done, Zeros[..n], cancellationToken).ConfigureAwait(false);
                done += n;
            }
        }

        public async Task CompleteAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _completed, 1) == 0)
            {
                await writer.CompleteAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public void Dispose() => writer.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
