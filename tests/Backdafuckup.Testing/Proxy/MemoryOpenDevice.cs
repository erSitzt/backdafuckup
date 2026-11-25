using Backdafuckup.Proxy;

namespace Backdafuckup.Testing.Proxy;

/// <summary>A read-only disk open on a fake proxy, in memory (an array snapshot LUN); counts what is read from it.</summary>
public sealed class MemoryOpenDevice(string name, byte[] data, string? serial = null) : IOpenDevice
{
    private long _readBytes;

    public ProxyDevice Device { get; } = new(name, $"/dev/{name}", data.LongLength, serial, "Storage");

    public long Size => data.LongLength;

    public bool ReadOnly => true;

    /// <summary>Bytes read so far.</summary>
    public long ReadBytes => Interlocked.Read(ref _readBytes);

    public ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
    {
        data.AsMemory((int)offset, destination.Length).CopyTo(destination);
        Interlocked.Add(ref _readBytes, destination.Length);
        return ValueTask.CompletedTask;
    }

    public ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> data1, CancellationToken cancellationToken) => throw new NotSupportedException("The device is read-only.");

    public ValueTask FlushAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    public ValueTask WriteZeroesAsync(long offset, long length, CancellationToken cancellationToken) => throw new NotSupportedException("The device is read-only.");

    public void Dispose()
    {
    }
}
