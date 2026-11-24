using Backdafuckup.Core.DataMover;
using Backdafuckup.Core.Repository;
using Backdafuckup.DataMover;
using Backdafuckup.Storage.Remote;

namespace Backdafuckup.Proxy;

/// <summary>
/// Disk backups on this proxy into a repository it holds (spec 2026-11-24-1246, stage 3): the disk the server had the
/// agent open (a hot-added snapshot disk) is read here, and only the restore point's index reference and counters go
/// back to the server; the data never leaves the machine.
/// </summary>
/// <param name="device">The agent's open device by handle (<see cref="ProxyAgentClient.Device"/>), or null.</param>
public sealed class ProxyDirectDiskBackup(Func<string, IOpenDevice?> device, Action<string>? log = null) : IDirectDiskBackup
{
    public async Task<ReadOnlyMemory<byte>> BackupAsync(
        DirectDiskRequest request, ReadOnlyMemory<byte> changes, IBackupRepository repository, IRepositoryWriter writer, IProgress<string> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var open = device(request.DeviceHandle) ?? throw new InvalidOperationException($"No disk is open under handle {request.DeviceHandle} on this proxy (was it released?).");
        log?.Invoke($"Backing up {open.Device.Path} ({request.DiskKey}) directly into {repository.Info.Location}.");
        await using var reader = new OpenDeviceReader(open);
        return await HostedDiskBackup.RunAsync(request, changes, reader, repository, writer, progress, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>An open device as the pipeline's random-access reader (the device stays open: the server releases it).</summary>
    private sealed class OpenDeviceReader(IOpenDevice open) : IDiskReader
    {
        public long Capacity => open.Size;

        public string TransportName => "hotadd-direct";

        public int MaxRequestBytes => 8 << 20;

        public int MaxConcurrentRequests => 16;

        public ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken) => open.ReadAsync(offset, destination, cancellationToken);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
