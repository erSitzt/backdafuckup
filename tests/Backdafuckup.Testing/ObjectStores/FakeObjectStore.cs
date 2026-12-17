using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Backdafuckup.Storage;

namespace Backdafuckup.Testing.ObjectStores;

/// <summary>
/// An object store in memory, behaving as S3 does for a repository: objects written whole, ranged reads, listings in key
/// order, conditional puts. Its objects' times come from <paramref name="time"/>; requests are counted per operation,
/// and <see cref="Fault"/> makes one fail. <see cref="Reopen"/> gives a new store over the same objects (a repository
/// disposes its store).
/// With <see cref="Versioning"/> (and <see cref="ObjectLock"/>) it keeps versions as a versioned bucket does (spec
/// 2026-12-09-2316): a put adds a version, a plain delete a delete marker, and a version locked until a time after now
/// (by <paramref name="time"/>) cannot be deleted, and its retention only grows.
/// </summary>
public sealed class FakeObjectStore(TimeProvider? time = null, string location = "s3://test-bucket/repo") : IVersionedObjectStore
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private ConcurrentDictionary<string, (byte[] Data, DateTimeOffset Modified)> _objects = new(StringComparer.Ordinal);
    private ConcurrentDictionary<string, int> _requests = new(StringComparer.Ordinal);
    private ConcurrentDictionary<string, List<Version>> _versions = new(StringComparer.Ordinal);
    private StrongBox<long> _lastVersion = new(0);

    public string Location { get; } = location;

    /// <summary>Keeps versions: puts add one, plain deletes add a delete marker.</summary>
    public bool Versioning { get; init; }

    /// <summary>Object Lock is on for the bucket (needs <see cref="Versioning"/>): versions can be locked.</summary>
    public bool ObjectLock { get; init; }

    /// <summary>The bucket's default retention, as its lock configuration would say.</summary>
    public BucketDefaultRetention? DefaultRetention { get; init; }

    /// <summary>How far the service's clock is ahead of <paramref name="time"/>.</summary>
    public TimeSpan ClockSkew { get; set; }

    /// <summary>Called with (operation, key) before each request; an exception it returns is thrown.</summary>
    public Func<string, string, Exception?>? Fault { get; set; }

    /// <summary>Requests so far by operation ("put", "get", "range", "head", "delete", "list", "lock", "versions", "delete version", "copy", "uploads").</summary>
    public IReadOnlyDictionary<string, int> Requests => _requests;

    public IReadOnlyCollection<string> Keys => [.. _objects.Keys.Order(StringComparer.Ordinal)];

    public bool Disposed { get; private set; }

    /// <summary>A new store over the same objects, versions, counters and faults.</summary>
    public FakeObjectStore Reopen() => new(_time, Location)
    {
        _objects = _objects, _requests = _requests, _versions = _versions, Fault = Fault, Versioning = Versioning, ObjectLock = ObjectLock,
        DefaultRetention = DefaultRetention, ClockSkew = ClockSkew, _lastVersion = _lastVersion,
    };

    public byte[] Get(string key) => _objects[key].Data;

    /// <summary>Sets an object's time (e.g. to make it older than a minimum storage time).</summary>
    public void Touch(string key, DateTimeOffset modified) => _objects[key] = (_objects[key].Data, modified);

    /// <summary>Removes an object with all its versions, past any lock (damage, not a request).</summary>
    public void Remove(string key)
    {
        _objects.TryRemove(key, out _);
        _versions.TryRemove(key, out _);
    }

    public Task PutAsync(string key, ReadOnlyMemory<byte> content, bool ifAbsent, CancellationToken cancellationToken) =>
        PutVersionAsync(key, content, ifAbsent, null, cancellationToken);

    public Task PutFileAsync(string key, string path, CancellationToken cancellationToken) => PutFileVersionAsync(key, path, null, cancellationToken);

    public Task<string> PutVersionAsync(string key, ReadOnlyMemory<byte> content, bool ifAbsent, ObjectRetention? retention, CancellationToken cancellationToken)
    {
        Request("put", key, cancellationToken);
        return Task.FromResult(Store(key, content.ToArray(), ifAbsent, retention));
    }

    public async Task<string> PutFileVersionAsync(string key, string path, ObjectRetention? retention, CancellationToken cancellationToken)
    {
        Request("put", key, cancellationToken);
        return Store(key, await File.ReadAllBytesAsync(path, cancellationToken), ifAbsent: false, retention);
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
        lock (_versions)
        {
            if (Versioning)
            {
                // A delete marker on top; the versions below stay.
                if (_objects.ContainsKey(key))
                {
                    History(key).Add(new Version(NewVersionId(), null, _time.GetUtcNow(), null));
                }
            }
            else
            {
                _versions.TryRemove(key, out _);
            }

            _objects.TryRemove(key, out _);
        }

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

    public Task<int> AbortStaleUploadsAsync(DateTimeOffset startedBefore, CancellationToken cancellationToken)
    {
        Request("uploads", string.Empty, cancellationToken);
        return Task.FromResult(0);
    }

    public Task<ObjectVersionInfo?> HeadVersionAsync(string key, string? versionId, CancellationToken cancellationToken)
    {
        Request("head", key, cancellationToken);
        lock (_versions)
        {
            if (!Versioning)
            {
                return Task.FromResult(_objects.TryGetValue(key, out var value) ? new ObjectVersionInfo(key, "null", value.Data.Length, value.Modified, null) : null);
            }

            var version = versionId is null ? History(key).LastOrDefault() : History(key).FirstOrDefault(v => v.Id == versionId);
            return Task.FromResult(version is { Data: { } data } ? new ObjectVersionInfo(key, version.Id, data.Length, version.Modified, version.Retention) : null);
        }
    }

    public Task<byte[]?> TryGetVersionAsync(string key, string versionId, CancellationToken cancellationToken)
    {
        Request("get", key, cancellationToken);
        lock (_versions)
        {
            return Task.FromResult(History(key).FirstOrDefault(v => v.Id == versionId)?.Data?.ToArray());
        }
    }

    public Task ExtendRetentionAsync(string key, string versionId, ObjectRetention retention, CancellationToken cancellationToken)
    {
        Request("lock", key, cancellationToken);
        lock (_versions)
        {
            if (!ObjectLock)
            {
                throw new IOException($"{Location}: lock of '{key}' failed: 400 InvalidRequest: Bucket is missing Object Lock Configuration");
            }

            var history = History(key);
            var at = history.FindIndex(v => v.Id == versionId);
            if (at < 0 || history[at].Data is null)
            {
                throw new ObjectNotFoundException(Location, key);
            }

            if (history[at].Retention is { } held && held.Until > _time.GetUtcNow()
                && (retention.Until < held.Until || (held.Mode == ObjectLockMode.Compliance && retention.Mode != ObjectLockMode.Compliance)))
            {
                throw new ObjectLockedException(Location, key, $"its retention cannot become {retention.Mode} until {retention.Until:yyyy-MM-dd HH:mm:ss} UTC (AccessDenied)");
            }

            history[at] = history[at] with { Retention = retention };
        }

        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<ObjectVersion> ListVersionsAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Request("versions", prefix, cancellationToken);
        await Task.Yield();
        List<ObjectVersion> listed;
        lock (_versions)
        {
            listed = Versioning
                ? [.. _versions.Where(e => e.Key.StartsWith(prefix, StringComparison.Ordinal)).OrderBy(e => e.Key, StringComparer.Ordinal)
                    .SelectMany(e => e.Value.Select((v, i) => new ObjectVersion(e.Key, v.Id, v.Data?.Length ?? 0, v.Modified, i == e.Value.Count - 1, v.Data is null)).Reverse())]
                : [.. _objects.Where(o => o.Key.StartsWith(prefix, StringComparison.Ordinal)).OrderBy(o => o.Key, StringComparer.Ordinal)
                    .Select(o => new ObjectVersion(o.Key, "null", o.Value.Data.Length, o.Value.Modified, true, false))];
        }

        foreach (var version in listed)
        {
            yield return version;
        }
    }

    public Task DeleteVersionAsync(string key, string versionId, CancellationToken cancellationToken)
    {
        Request("delete version", key, cancellationToken);
        lock (_versions)
        {
            if (!Versioning)
            {
                _objects.TryRemove(key, out _);
                return Task.CompletedTask;
            }

            var history = History(key);
            var at = history.FindIndex(v => v.Id == versionId);
            if (at < 0)
            {
                return Task.CompletedTask;
            }

            if (history[at].Retention is { } held && held.Until > _time.GetUtcNow())
            {
                throw new ObjectLockedException(Location, key, $"version {versionId} cannot be deleted (AccessDenied: locked in {held.Mode} mode until {held.Until:yyyy-MM-dd HH:mm:ss} UTC)");
            }

            history.RemoveAt(at);
            Current(key, history);
        }

        return Task.CompletedTask;
    }

    public Task<string> CopyVersionAsync(string key, string versionId, ObjectRetention? retention, CancellationToken cancellationToken)
    {
        Request("copy", key, cancellationToken);
        byte[] data;
        lock (_versions)
        {
            data = History(key).FirstOrDefault(v => v.Id == versionId)?.Data ?? throw new ObjectNotFoundException(Location, key);
        }

        return Task.FromResult(Store(key, data, ifAbsent: false, retention));
    }

    public Task<BucketLockState> GetLockStateAsync(CancellationToken cancellationToken)
    {
        Request("lock state", string.Empty, cancellationToken);
        return Task.FromResult(new BucketLockState(Versioning, ObjectLock, DefaultRetention));
    }

    public Task<DateTimeOffset?> ServerTimeAsync(CancellationToken cancellationToken)
    {
        Request("time", string.Empty, cancellationToken);
        return Task.FromResult<DateTimeOffset?>(_time.GetUtcNow() + ClockSkew);
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }

    private string Store(string key, byte[] data, bool ifAbsent, ObjectRetention? retention)
    {
        var now = _time.GetUtcNow();
        lock (_versions)
        {
            if (ifAbsent && _objects.ContainsKey(key))
            {
                throw new ObjectExistsException(Location, key);
            }

            if (retention is not null && !ObjectLock)
            {
                throw new IOException($"{Location}: put of '{key}' failed: 400 InvalidRequest: Bucket is missing Object Lock Configuration");
            }

            var id = "null";
            if (Versioning)
            {
                id = NewVersionId();
                retention ??= DefaultRetention is { } defaults
                    ? new ObjectRetention(defaults.Mode, now.AddDays(defaults.Days ?? 0).AddYears(defaults.Years ?? 0))
                    : null;
                History(key).Add(new Version(id, data, now, retention));
            }

            _objects[key] = (data, now);
            return id;
        }
    }

    private List<Version> History(string key) => _versions.GetOrAdd(key, _ => []);

    /// <summary>The newest version is the current one; a delete marker there, or none, hides the object.</summary>
    private void Current(string key, List<Version> history)
    {
        if (history.Count > 0 && history[^1] is { Data: { } data } newest)
        {
            _objects[key] = (data, newest.Modified);
        }
        else
        {
            _objects.TryRemove(key, out _);
        }

        if (history.Count == 0)
        {
            _versions.TryRemove(key, out _);
        }
    }

    private string NewVersionId() => $"v{Interlocked.Increment(ref _lastVersion.Value):D8}";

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

    /// <summary>A version: its content (null: a delete marker), when it was written, how long it is locked.</summary>
    private sealed record Version(string Id, byte[]? Data, DateTimeOffset Modified, ObjectRetention? Retention);
}
