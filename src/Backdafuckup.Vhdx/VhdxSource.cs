using Microsoft.Win32.SafeHandles;

namespace Backdafuckup.Vhdx;

/// <summary>Random reads of a VHDX file's bytes. Reads past the end return zeros. Must be safe for concurrent reads.</summary>
public interface IVhdxSource : IAsyncDisposable
{
    /// <summary>The file's length in bytes.</summary>
    long Length { get; }

    /// <summary>Where the file is, for messages (a path, or a name in tests).</summary>
    string Name { get; }

    /// <summary>Fills <paramref name="destination"/> with the bytes at <paramref name="offset"/>; bytes past the end read as zeros.</summary>
    ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken);
}

/// <summary>A VHDX file opened read-only, sharing read and write with others (the hypervisor keeps a frozen parent open).</summary>
public sealed class FileVhdxSource : IVhdxSource
{
    private readonly SafeFileHandle _handle;

    private FileVhdxSource(SafeFileHandle handle, string path)
    {
        _handle = handle;
        Name = path;
    }

    public long Length => RandomAccess.GetLength(_handle);

    public string Name { get; }

    public static FileVhdxSource Open(string path) =>
        new(File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous | FileOptions.RandomAccess), path);

    public async ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
    {
        var done = 0;
        while (done < destination.Length)
        {
            var n = await RandomAccess.ReadAsync(_handle, destination[done..], offset + done, cancellationToken).ConfigureAwait(false);
            if (n == 0)
            {
                destination.Span[done..].Clear();
                return;
            }

            done += n;
        }
    }

    public ValueTask DisposeAsync()
    {
        _handle.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>A VHDX held in memory (tests, and small files).</summary>
public sealed class MemoryVhdxSource(byte[] data, string name = "memory") : IVhdxSource
{
    public long Length => data.LongLength;

    public string Name => name;

    public ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
    {
        var span = destination.Span;
        span.Clear();
        if (offset < data.LongLength)
        {
            var n = (int)Math.Min(span.Length, data.LongLength - offset);
            data.AsSpan((int)offset, n).CopyTo(span);
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
