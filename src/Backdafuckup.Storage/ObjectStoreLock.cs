using System.Text.Json;
using System.Text.Json.Serialization;
using Backdafuckup.Core.Repository;

namespace Backdafuckup.Storage;

/// <summary>A version the repository wrote, and until when it is locked (null: not known yet, asked for when needed).</summary>
internal sealed record LockedVersion(string VersionId, DateTimeOffset? Until);

internal sealed record RetentionLedger(Dictionary<string, LockedVersion> Versions);

[JsonSerializable(typeof(RetentionLedger))]
internal sealed partial class RetentionJsonContext : JsonSerializerContext;

/// <summary>
/// S3 Object Lock of a repository on object storage (spec 2026-12-09-2316). A pack is locked for the repository's
/// period and a week (<see cref="Grace"/>) when it is uploaded; at each commit every pack the new restore point uses is
/// extended by as much if its lock would end before the restore point's, so a pack is extended about once a week and not
/// at every commit. A restore point's or SQL Server backup's files are locked until its own end. The versions the
/// repository wrote and their locks are kept in a ledger (<see cref="LedgerKey"/>, not locked): a lock is always extended
/// on the version the repository wrote, never on one somebody else put over it, and only versions it wrote are deleted
/// for good. Index segments, the ledger and the lease are not locked; their old versions are deleted by id.
/// </summary>
internal sealed class ObjectStoreLock
{
    public const string LedgerKey = "index/retention";

    /// <summary>What a pack's lock gets beyond the period, so that it is not extended at every commit.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromDays(7);

    /// <summary>How far the service's clock may be from this machine's: a lock counts as ended only this much later.</summary>
    public static readonly TimeSpan ClockMargin = TimeSpan.FromMinutes(5);

    private readonly IVersionedObjectStore _store;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, LockedVersion> _versions = new(StringComparer.Ordinal);
    private bool _dirty;

    private ObjectStoreLock(IVersionedObjectStore store, RepositoryObjectLock settings, TimeProvider time)
    {
        _store = store;
        _time = time;
        Settings = settings;
        Mode = settings.Mode == RepositoryObjectLock.Governance ? ObjectLockMode.Governance : ObjectLockMode.Compliance;
        Period = TimeSpan.FromDays(settings.Days);
    }

    public RepositoryObjectLock Settings { get; }

    public ObjectLockMode Mode { get; }

    public TimeSpan Period { get; }

    /// <summary>Held while packs are found and extended for a commit, and while garbage collection deletes packs.</summary>
    public SemaphoreSlim Gate { get; } = new(1, 1);

    public IVersionedObjectStore Store => _store;

    /// <summary>
    /// The lock of a repository being opened: the bucket must still have versioning and Object Lock; a default retention
    /// or a clock far from the service's is reported. The ledger is read, or rebuilt from the versions of the packs.
    /// </summary>
    public static async Task<ObjectStoreLock> StartAsync(IObjectStore store, RepositoryObjectLock settings, TimeProvider time, List<string> report, CancellationToken cancellationToken)
    {
        if (store is not IVersionedObjectStore versioned)
        {
            throw new NotSupportedException($"The repository at {store.Location} is written with S3 Object Lock, which this object store does not offer.");
        }

        if (settings.Problem() is { } problem)
        {
            throw new InvalidDataException($"{LocalDirectoryRepository.DescriptorFileName} of {store.Location}: {problem}");
        }

        var state = await versioned.GetLockStateAsync(cancellationToken).ConfigureAwait(false);
        if (!state.VersioningEnabled || !state.ObjectLockEnabled)
        {
            throw new InvalidOperationException(
                $"The repository at {store.Location} is written with S3 Object Lock, but its bucket has {(state.ObjectLockEnabled ? "versioning suspended" : "no Object Lock")}. " +
                "Its restore points are not protected; check the bucket's settings at the provider.");
        }

        if (state.DefaultRetention is { } retention)
        {
            report.Add($"The bucket of {store.Location} locks every new object by default ({retention.Mode}, {retention.Days?.ToString() ?? "-"} day(s), {retention.Years?.ToString() ?? "-"} year(s)): " +
                       "the lease, index and ledger versions it keeps cannot be deleted until then. Remove the default retention at the provider; the repository locks what it writes itself.");
        }

        if (await versioned.ServerTimeAsync(cancellationToken).ConfigureAwait(false) is { } serverTime
            && (serverTime - time.GetUtcNow()).Duration() is var skew && skew > ClockMargin)
        {
            report.Add($"The clock of this machine is {skew.TotalMinutes:0} minutes off the clock of {store.Location}; Object Lock times are taken from this machine. Set its time (NTP).");
        }

        var objectLock = new ObjectStoreLock(versioned, settings, time);
        await objectLock.LoadAsync(report, cancellationToken).ConfigureAwait(false);
        return objectLock;
    }

    private async Task LoadAsync(List<string> report, CancellationToken cancellationToken)
    {
        if (await _store.TryGetAsync(LedgerKey, cancellationToken).ConfigureAwait(false) is { } json)
        {
            try
            {
                if (JsonSerializer.Deserialize(json, RetentionJsonContext.Default.RetentionLedger) is { } ledger)
                {
                    foreach (var (key, version) in ledger.Versions)
                    {
                        _versions[key] = version;
                    }

                    return;
                }
            }
            catch (JsonException)
            {
                // Rebuilt below.
            }
        }

        // No ledger (or a damaged one): the oldest version of each pack is the one the repository wrote; its lock is
        // asked for when it is needed.
        var count = 0;
        await foreach (var version in _store.ListVersionsAsync(ObjectStoreBackend.PacksPrefix, cancellationToken).ConfigureAwait(false))
        {
            if (!version.IsDeleteMarker)
            {
                _versions[version.Key] = new LockedVersion(version.VersionId, null); // Newest first: the last one listed wins.
                count++;
            }
        }

        _dirty = true;
        report.Add($"Rebuilt the Object Lock ledger of {_store.Location} from the versions of its packs ({count}).");
    }

    /// <summary>The end of a lock that starts now and holds for the period; whole seconds, up.</summary>
    public DateTimeOffset ImmutableUntil()
    {
        var until = _time.GetUtcNow() + Period;
        return until.AddTicks(TimeSpan.TicksPerSecond - (until.Ticks % TimeSpan.TicksPerSecond)).ToUniversalTime();
    }

    public ObjectRetention Retention(DateTimeOffset until) => new(Mode, until);

    /// <summary>A pack's (or repo.json's) lock when it is written: the period and a week.</summary>
    public ObjectRetention NewPackRetention() => Retention(ImmutableUntil() + Grace);

    public void Record(string key, string versionId, DateTimeOffset? until)
    {
        lock (_versions)
        {
            _versions[key] = new LockedVersion(versionId, until);
            _dirty = true;
        }
    }

    public void Forget(string key)
    {
        lock (_versions)
        {
            _dirty |= _versions.Remove(key);
        }
    }

    /// <summary>Whether a lock that ends at <paramref name="until"/> has ended (with the clock margin).</summary>
    public bool HasEnded(DateTimeOffset? until) => until is { } end && end + ClockMargin <= _time.GetUtcNow();

    /// <summary>The version the repository wrote under <paramref name="key"/> and its lock (asked for once when not known); null when there is none.</summary>
    public async Task<LockedVersion?> VersionOfAsync(string key, CancellationToken cancellationToken)
    {
        LockedVersion? known;
        lock (_versions)
        {
            _versions.TryGetValue(key, out known);
        }

        if (known is { Until: not null })
        {
            return known;
        }

        var versionId = known?.VersionId;
        if (versionId is null)
        {
            await foreach (var version in _store.ListVersionsAsync(key, cancellationToken).ConfigureAwait(false))
            {
                if (version.Key == key && !version.IsDeleteMarker)
                {
                    versionId = version.VersionId; // Newest first: the oldest is the last one.
                }
            }

            if (versionId is null)
            {
                return null;
            }
        }

        var head = await _store.HeadVersionAsync(key, versionId, cancellationToken).ConfigureAwait(false);
        if (head is null)
        {
            Forget(key);
            return null;
        }

        var result = new LockedVersion(versionId, head.Retention?.Until ?? DateTimeOffset.MinValue);
        Record(key, result.VersionId, result.Until);
        return result;
    }

    /// <summary>
    /// Makes sure each of <paramref name="keys"/> is locked until <paramref name="until"/> at least: a lock that ends
    /// before is extended to the period and a week from now. Returns how many were extended.
    /// </summary>
    public async Task<int> EnsureAsync(IEnumerable<string> keys, DateTimeOffset until, CancellationToken cancellationToken)
    {
        var extended = 0;
        foreach (var key in keys)
        {
            var version = await VersionOfAsync(key, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"'{key}' is gone from {_store.Location}; it cannot be locked for a new restore point. Verify the repository.");
            if (version.Until >= until)
            {
                continue;
            }

            var retention = NewPackRetention();
            try
            {
                await _store.ExtendRetentionAsync(key, version.VersionId, retention, cancellationToken).ConfigureAwait(false);
            }
            catch (ObjectLockedException)
            {
                // Locked longer already (by an earlier run whose ledger was not saved): fine when long enough.
                var head = await _store.HeadVersionAsync(key, version.VersionId, cancellationToken).ConfigureAwait(false);
                if (head?.Retention is not { } held || held.Until < until)
                {
                    throw;
                }

                retention = held;
            }

            Record(key, version.VersionId, retention.Until);
            extended++;
        }

        return extended;
    }

    /// <summary>Saves the ledger when it changed (and deletes its older versions).</summary>
    public async Task SaveAsync(CancellationToken cancellationToken)
    {
        byte[] json;
        lock (_versions)
        {
            if (!_dirty)
            {
                return;
            }

            json = JsonSerializer.SerializeToUtf8Bytes(new RetentionLedger(new Dictionary<string, LockedVersion>(_versions, StringComparer.Ordinal)), RetentionJsonContext.Default.RetentionLedger);
            _dirty = false;
        }

        try
        {
            var versionId = await _store.PutVersionAsync(LedgerKey, json, ifAbsent: false, retention: null, cancellationToken).ConfigureAwait(false);
            await DeleteVersionsAsync(LedgerKey, except: versionId, olderThan: null, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            lock (_versions)
            {
                _dirty = true;
            }

            throw;
        }
    }

    /// <summary>
    /// Deletes for good the versions and delete markers of <paramref name="key"/> (not locked ones): all but
    /// <paramref name="except"/>, and with <paramref name="olderThan"/> only those last changed before it.
    /// </summary>
    public async Task DeleteVersionsAsync(string key, string? except, DateTimeOffset? olderThan, CancellationToken cancellationToken)
    {
        var versions = new List<ObjectVersion>();
        await foreach (var version in _store.ListVersionsAsync(key, cancellationToken).ConfigureAwait(false))
        {
            if (version.Key == key && version.VersionId != except && (olderThan is null || version.LastModified < olderThan))
            {
                versions.Add(version);
            }
        }

        foreach (var version in versions)
        {
            try
            {
                await _store.DeleteVersionAsync(key, version.VersionId, cancellationToken).ConfigureAwait(false);
            }
            catch (ObjectLockedException)
            {
                // Locked by somebody else's default retention; it goes when that ends.
            }
        }
    }
}
