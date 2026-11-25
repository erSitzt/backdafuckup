using Backdafuckup.Core.DataMover;

namespace Backdafuckup.Lvhd;

/// <summary>A snapshot LUN (read through the proxy, or open on it) as a block source for the LVM and VHD readers (requests split to the reader's limit).</summary>
public sealed class DiskReaderBlockSource(IDiskReader reader) : IBlockSource
{
    public long Size => reader.Capacity;

    public async ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
    {
        var max = Math.Max(4096, reader.MaxRequestBytes);
        for (var done = 0; done < destination.Length; done += max)
        {
            var piece = destination.Slice(done, Math.Min(max, destination.Length - done));
            await reader.ReadAsync(offset + done, piece, cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>A disk of a VM read through its VHD chain on the snapshot LUN. The LUN's reader belongs to whoever opened it.</summary>
public sealed class LvhdDiskReader(VhdChainReader chain, IDiskReader lun) : IDiskReader
{
    public long Capacity => chain.Capacity;

    public string TransportName => "array-lvhd";

    public int MaxRequestBytes => Math.Max(lun.MaxRequestBytes, chain.BlockSize);

    public int MaxConcurrentRequests => lun.MaxConcurrentRequests;

    public ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken) => chain.ReadAsync(offset, destination, cancellationToken);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
