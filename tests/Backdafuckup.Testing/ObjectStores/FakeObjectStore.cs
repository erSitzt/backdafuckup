using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Backdafuckup.Storage;

namespace Backdafuckup.Testing.ObjectStores;

/// <summary>
/// An object store in memory, behaving as S3 does for a repository: objects written whole, ranged reads, listings in key
/// order, conditional puts. Its objects' times come from <paramref name="time"/>; requests are counted per operation,
/// and <see cref="Fault"/> makes one fail. <see cref="Reopen"/> gives a new store over the same objects (a repository
/// disposes its store).
/// </summary>
public sealed class FakeObjectStore(TimeProvider? time = null, string location = "s3://test-bucket/repo") : IObjectStore
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private ConcurrentDictionary<string, (byte[] Data, DateTimeOffset Modified)> _objects = new(StringComparer.Ordinal);
    private ConcurrentDictionary<string, int> _requests = new(StringComparer.Ordinal);

    public string Location { get; } = location;

    /// <summary>Called with (operation, key) before each request; an exception it returns is thrown.</summary>
    public Func<string, string, Exception?>? Fault { get; set; }

    /// <summary>Requests so far by operation ("put", "get", "range", "head", "delete", "list").</summary>
    public IReadOnlyDictionary<string, int> Requests => _requests;

    public IReadOnlyCollection<string> Keys => [.. _objects.Keys.Order(StringComparer.Ordinal)];

    public bool Disposed { get; private set; }

    /// <summary>A new store over the same objects, counters and faults.</summary>
    public FakeObjectStore Reopen() => new(_time, Location) { _objects = _objects, _requests = _requests, Fault = Fault };

    public byte[] Get(string key) => _objects[key].Data;

    /// <summary>Sets an object's time (e.g. to make it older than a minimum storage time).</summary>
    public void Touch(string key, DateTimeOffset modified) => _objects[key] = (_objects[key].Data, modified);

    public void Remove(string key) => _objects.TryRemove(key, out _);

    public Task PutAsync(string key, ReadOnlyMemory<byte> content, bool ifAbsent, CancellationToken cancellationToken)
    {
        Request("put", key, cancellationToken);
        var value = (content.ToArray(), _time.GetUtcNow());
        if (ifAbsent ? !_objects.TryAdd(key, value) : !Set(key, value))
        {
            throw new ObjectExistsException(Location, key);
        }

        return Task.CompletedTask;
    }

    public async Task PutFileAsync(string key, string path, CancellationToken cancellationToken)
    {
        Request("put", key, cancellationToken);
        _objects[key] = (await File.ReadAllBytesAsync(path, cancellationToken), _time.GetUtcNow());
    }

    public Task<byte[]?> TryGetAsync(string key, CancellationToken cancellationToken)
    {
        Request("get", key, cancellationToken);
        return Task.FromResult(_objects.TryGetValue(key, out var value) ? value.Data.ToArray() : null);
    }

    public async Task GetFileAsync(string key, string path, CancellationToken cancellationToken)
    {
        Request("get", key, cancellationToken);
        var data = _objects.TryGetValue(key, out var value) ? value.Data : throw new ObjectNotFoundException(Location, key);
        await File.WriteAllBytesAsync(path, data, cancellationToken);
    }

    public Task ReadRangeAsync(string key, long offset, Memory<byte> destination, CancellationToken cancellationToken)
    {
        Request("range", key, cancellationToken);
        var data = _objects.TryGetValue(key, out var value) ? value.Data : throw new ObjectNotFoundException(Location, key);
        if (offset + destination.Length > data.Length)
        {
            throw new InvalidDataException($"Object '{key}' in {Location} ends at {data.Length}, before {offset + destination.Length}.");
        }

        data.AsMemory((int)offset, destination.Length).CopyTo(destination);
        return Task.CompletedTask;
    }

    public Task<ObjectInfo?> HeadAsync(string key, CancellationToken cancellationToken)
    {
        Request("head", key, cancellationToken);
        return Task.FromResult(_objects.TryGetValue(key, out var value) ? new ObjectInfo(key, value.Data.Length, value.Modified) : null);
    }

    public Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        Request("delete", key, cancellationToken);
        _objects.TryRemove(key, out _);
        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<ObjectInfo> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Request("list", prefix, cancellationToken);
        await Task.Yield();
        foreach (var (key, value) in _objects.Where(o => o.Key.StartsWith(prefix, StringComparison.Ordinal)).OrderBy(o => o.Key, StringComparer.Ordinal).ToList())
        {
            yield return new ObjectInfo(key, value.Data.Length, value.Modified);
        }
    }

    public Task<int> AbortStaleUploadsAsync(DateTimeOffset startedBefore, CancellationToken cancellationToken) => Task.FromResult(0);

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }

    private bool Set(string key, (byte[] Data, DateTimeOffset Modified) value)
    {
        _objects[key] = value;
        return true;
    }

    private void Request(string operation, string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Disposed, this);
        _requests.AddOrUpdate(operation, 1, (_, n) => n + 1);
        if (Fault?.Invoke(operation, key) is { } fault)
        {
            throw fault;
        }
    }
}
