using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Backdafuckup.Core.Repository;

namespace Backdafuckup.Storage;

/// <summary>Who holds a repository on object storage, renewed every minute (<c>owner.json</c>).</summary>
internal sealed record ObjectStoreLease(Guid OwnerId, string OwnerName, DateTimeOffset HeartbeatUtc);

[JsonSerializable(typeof(ObjectStoreLease))]
internal sealed partial class ObjectStoreJsonContext : JsonSerializerContext;

/// <summary>
/// What a repository on object storage keeps there (spec 2026-11-27-0924): its sealed packs, index segments, the
/// directories of its restore points and SQL Server backups, its descriptor and its lease. The repository works on a
/// local cache with the layout of a directory repository (index, manifests, indexes of disks, packs being written);
/// everything in the cache can be rebuilt from the object store, which is the truth.
/// <para>
/// Order rules: a pack is uploaded before an index segment or a manifest names it; an object's files are uploaded before
/// its manifest, which is put without overwriting (the commit); a delete removes the manifest first.
/// </para>
/// </summary>
internal sealed class ObjectStoreBackend : IAsyncDisposable
{
    public const string LeaseKey = "owner.json";
    public const string PacksPrefix = "packs/";
    public const string IndexPrefix = "index/";
    private const string ManifestName = LocalDirectoryRepository.ManifestFileName;
    private const string DeletedManifestName = "manifest.deleted";

    /// <summary>A lease whose heartbeat is older than this is free to take.</summary>
    public static readonly TimeSpan LeaseLifetime = TimeSpan.FromMinutes(10);

    /// <summary>How often the holder renews its lease.</summary>
    public static readonly TimeSpan Heartbeat = TimeSpan.FromMinutes(1);

    private static readonly string[] ObjectAreas = ["restore-points/", "sql-backups/"];

    private readonly SemaphoreSlim _uploads;
    private readonly TimeProvider _time;
    private readonly List<string> _startReport = [];
    private ITimer? _heartbeat;
    private string? _leaseVersion;
    private int _disposed;

    public ObjectStoreBackend(IObjectStore store, ObjectStoreOptions options, string root, TimeProvider time)
    {
        Store = store;
        Options = options;
        Root = root;
        _time = time;
        _uploads = new SemaphoreSlim(Math.Max(1, options.UploadsInFlight));
    }

    public IObjectStore Store { get; }

    public ObjectStoreOptions Options { get; }

    /// <summary>The local cache.</summary>
    public string Root { get; }

    public string Location => Store.Location;

    /// <summary>S3 Object Lock of the repository; null when it has none.</summary>
    public ObjectStoreLock? Lock { get; private set; }

    /// <summary>Starts the Object Lock of a repository that has one (before its lease is taken).</summary>
    public async Task StartLockAsync(RepositoryObjectLock settings, CancellationToken cancellationToken) =>
        Lock = await ObjectStoreLock.StartAsync(Store, settings, _time, _startReport, cancellationToken).ConfigureAwait(false);

    // ---- Descriptor and lease ----

    public async Task<(RepositoryDescriptor Descriptor, byte[] Json)?> GetDescriptorAsync(CancellationToken cancellationToken)
    {
        var json = await Store.TryGetAsync(LocalDirectoryRepository.DescriptorFileName, cancellationToken).ConfigureAwait(false);
        if (json is null)
        {
            return null;
        }

        var descriptor = JsonSerializer.Deserialize(json, CoreJsonContext.Default.RepositoryDescriptor)
            ?? throw new InvalidDataException($"{LocalDirectoryRepository.DescriptorFileName} in {Location} is empty.");
        return (descriptor, json);
    }

    /// <summary>
    /// Takes the repository for this installation: refused while another one's lease is fresh (unless taking over), then
    /// renewed every minute until disposed.
    /// </summary>
    public async Task AcquireLeaseAsync(CancellationToken cancellationToken)
    {
        if (await ReadLeaseAsync(cancellationToken).ConfigureAwait(false) is { } held && held.OwnerId != Options.OwnerId
            && _time.GetUtcNow() - held.HeartbeatUtc < LeaseLifetime && !Options.TakeOver)
        {
            throw new RepositoryInUseException(Location, held.OwnerName, held.HeartbeatUtc);
        }

        await WriteLeaseAsync(cancellationToken).ConfigureAwait(false);

        // Two installations that took a free lease at the same moment: the one whose lease is not there backs off.
        if (await ReadLeaseAsync(cancellationToken).ConfigureAwait(false) is { } after && after.OwnerId != Options.OwnerId)
        {
            throw new RepositoryInUseException(Location, after.OwnerName, after.HeartbeatUtc);
        }

        _heartbeat = _time.CreateTimer(_ => _ = RenewAsync(), null, Heartbeat, Heartbeat);
        if (Lock is { } objectLock)
        {
            // Versions of leases that ran out long ago (of this installation or others).
            await objectLock.DeleteVersionsAsync(LeaseKey, except: _leaseVersion, olderThan: _time.GetUtcNow() - LeaseLifetime, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RenewAsync()
    {
        try
        {
            await WriteLeaseAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or TimeoutException or OperationCanceledException or InvalidOperationException)
        {
            // Renewed with the next heartbeat; a lease stays valid for ten of them.
        }
    }

    private async Task<ObjectStoreLease?> ReadLeaseAsync(CancellationToken cancellationToken)
    {
        var json = await Store.TryGetAsync(LeaseKey, cancellationToken).ConfigureAwait(false);
        if (json is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(json, ObjectStoreJsonContext.Default.ObjectStoreLease);
        }
        catch (JsonException)
        {
            return null; // A damaged lease holds nothing.
        }
    }

    private async Task WriteLeaseAsync(CancellationToken cancellationToken)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(new ObjectStoreLease(Options.OwnerId, Options.OwnerName, _time.GetUtcNow()), ObjectStoreJsonContext.Default.ObjectStoreLease);
        if (Lock is not { } objectLock)
        {
            await Store.PutAsync(LeaseKey, json, ifAbsent: false, cancellationToken).ConfigureAwait(false);
            return;
        }

        // With versions every renewal would stay: the previous one of this installation goes.
        var versionId = await objectLock.Store.PutVersionAsync(LeaseKey, json, ifAbsent: false, retention: null, cancellationToken).ConfigureAwait(false);
        var previous = Interlocked.Exchange(ref _leaseVersion, versionId);
        if (previous is not null && previous != versionId)
        {
            try
            {
                await objectLock.Store.DeleteVersionAsync(LeaseKey, previous, cancellationToken).ConfigureAwait(false);
            }
            catch (ObjectLockedException)
            {
                // Locked by a default retention of the bucket (reported at open).
            }
        }
    }

    // ---- Packs ----

    public static string PackKey(Guid id)
    {
        var name = id.ToString("N");
        return $"{PacksPrefix}{name[..2]}/{name}{PackFormat.Extension}";
    }

    /// <summary>A pack's place, for messages.</summary>
    public string PackPath(Guid id) => $"{Location}/{PackKey(id)}";

    /// <summary>Uploads a sealed pack (a few at a time); it is durable once this returns.</summary>
    public async Task UploadPackAsync(Guid id, string file, CancellationToken cancellationToken)
    {
        await _uploads.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Lock is { } objectLock)
            {
                var retention = objectLock.NewPackRetention();
                var versionId = await objectLock.Store.PutFileVersionAsync(PackKey(id), file, retention, cancellationToken).ConfigureAwait(false);
                objectLock.Record(PackKey(id), versionId, retention.Until);
            }
            else
            {
                await Store.PutFileAsync(PackKey(id), file, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _uploads.Release();
        }
    }

    public Task ReadRangeAsync(PackFile pack, long offset, Memory<byte> destination, CancellationToken cancellationToken) =>
        Store.ReadRangeAsync(PackKey(pack.Id), offset, destination, cancellationToken);

    /// <summary>For the synchronous readers of file-level restores.</summary>
    public void ReadRange(PackFile pack, long offset, Span<byte> destination)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(destination.Length);
        try
        {
            var length = destination.Length;
            Task.Run(() => ReadRangeAsync(pack, offset, buffer.AsMemory(0, length), CancellationToken.None)).GetAwaiter().GetResult();
            buffer.AsSpan(0, length).CopyTo(destination);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async Task<Guid> ReadPackHeaderAsync(PackFile pack, CancellationToken cancellationToken)
    {
        var header = new byte[PackFormat.HeaderSize];
        await ReadRangeAsync(pack, 0, header, cancellationToken).ConfigureAwait(false);
        return PackFormat.ReadHeader(header, pack.Path);
    }

    /// <summary>The trailer of a sealed pack: its footer, then the trailer it points to (two range requests).</summary>
    public async Task<PackTrailerEntry[]> ReadTrailerAsync(PackFile pack, CancellationToken cancellationToken)
    {
        var footer = new byte[PackFormat.FooterSize];
        if (pack.Length >= PackFormat.HeaderSize + PackFormat.FooterSize)
        {
            await ReadRangeAsync(pack, pack.Length - PackFormat.FooterSize, footer, cancellationToken).ConfigureAwait(false);
        }

        var (offset, length) = PackFormat.ParseFooter(footer, pack.Length, pack.Path);
        var trailer = new byte[length];
        await ReadRangeAsync(pack, offset, trailer, cancellationToken).ConfigureAwait(false);
        return PackFormat.ParseTrailer(trailer, footer, offset, pack.Path);
    }

    /// <summary>Deletes a pack; with Object Lock the version the repository wrote, for good, once its lock has ended.</summary>
    public async Task DeletePackAsync(PackFile pack, CancellationToken cancellationToken)
    {
        var key = PackKey(pack.Id);
        if (Lock is not { } objectLock)
        {
            await Store.DeleteAsync(key, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (await objectLock.VersionOfAsync(key, cancellationToken).ConfigureAwait(false) is not { } version)
        {
            return;
        }

        if (!objectLock.HasEnded(version.Until))
        {
            throw new ObjectLockedException(Location, key, $"its lock ends {version.Until:yyyy-MM-dd HH:mm:ss} UTC");
        }

        await objectLock.Store.DeleteVersionAsync(key, version.VersionId, cancellationToken).ConfigureAwait(false);
        objectLock.Forget(key);
    }

    /// <summary>Whether a pack cannot be deleted yet because of its lock (asked for once when not known).</summary>
    public async Task<bool> IsPackLockedAsync(PackFile pack, CancellationToken cancellationToken) =>
        Lock is { } objectLock && await objectLock.VersionOfAsync(PackKey(pack.Id), cancellationToken).ConfigureAwait(false) is { } version
        && !objectLock.HasEnded(version.Until);

    /// <summary>
    /// Before a commit with Object Lock (under <see cref="ObjectStoreLock.Gate"/>): every pack the new object uses, and
    /// repo.json, are locked until <paramref name="until"/> at least. Returns how many locks were extended.
    /// </summary>
    public async Task<int> LockForCommitAsync(IEnumerable<Guid> packs, DateTimeOffset until, CancellationToken cancellationToken)
    {
        var objectLock = Lock ?? throw new InvalidOperationException($"The repository at {Location} has no Object Lock.");
        var extended = await objectLock.EnsureAsync(packs.Select(PackKey).Append(LocalDirectoryRepository.DescriptorFileName), until, cancellationToken).ConfigureAwait(false);
        await objectLock.SaveAsync(cancellationToken).ConfigureAwait(false);
        return extended;
    }

    /// <summary>The sealed packs in the object store.</summary>
    public async IAsyncEnumerable<(Guid Id, ObjectInfo Info)> ListPacksAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var item in Store.ListAsync(PacksPrefix, cancellationToken).ConfigureAwait(false))
        {
            var name = item.Key[(item.Key.LastIndexOf('/') + 1)..];
            if (name.EndsWith(PackFormat.Extension, StringComparison.Ordinal) && Guid.TryParseExact(name[..^PackFormat.Extension.Length], "N", out var id))
            {
                yield return (id, item);
            }
        }
    }

    /// <summary>Quick verify of a pack without reading it: it is there with the size the index knows. Null: fine; else the problem.</summary>
    public async Task<string?> CheckPackAsync(PackFile pack, CancellationToken cancellationToken)
    {
        var info = await Store.HeadAsync(PackKey(pack.Id), cancellationToken).ConfigureAwait(false);
        return info is null ? $"pack '{pack.Path}' is gone"
            : info.Size != pack.Length ? $"pack '{pack.Path}' has {info.Size} bytes, the index expects {pack.Length}"
            : null;
    }

    // ---- Index segments (so that another installation opens without reading every pack's trailer) ----

    public Task UploadSegmentAsync(string path, CancellationToken cancellationToken) =>
        Store.PutFileAsync(IndexPrefix + Path.GetFileName(path), path, cancellationToken);

    public Task DeleteSegmentAsync(string path, CancellationToken cancellationToken) =>
        Lock is { } objectLock
            ? objectLock.DeleteVersionsAsync(IndexPrefix + Path.GetFileName(path), except: null, olderThan: null, cancellationToken)
            : Store.DeleteAsync(IndexPrefix + Path.GetFileName(path), cancellationToken);

    /// <summary>Downloads the index segments into an empty local index directory; returns how many.</summary>
    public async Task<int> DownloadSegmentsAsync(string indexDirectory, string tempDirectory, CancellationToken cancellationToken)
    {
        var count = 0;
        await foreach (var item in Store.ListAsync(IndexPrefix, cancellationToken).ConfigureAwait(false))
        {
            var name = item.Key[IndexPrefix.Length..];
            if (name.Contains('/', StringComparison.Ordinal) || !name.EndsWith(PackSegmentFormat.Extension, StringComparison.Ordinal))
            {
                continue;
            }

            await DownloadAsync(item.Key, Path.Combine(indexDirectory, name), tempDirectory, cancellationToken).ConfigureAwait(false);
            count++;
        }

        return count;
    }

    // ---- Restore points and SQL Server backups ----

    /// <summary>The object store key of a restore point's or SQL Server backup's local directory.</summary>
    public string KeyOf(string directory) => Path.GetRelativePath(Root, directory).Replace(Path.DirectorySeparatorChar, '/');

    /// <summary>
    /// Commits an object there: its files (indexes, blobs), then its manifest without overwriting; with Object Lock each
    /// locked until <paramref name="until"/>. Throws when any part fails; what arrived without a manifest is removed later
    /// (open, garbage collection).
    /// </summary>
    public async Task PublishObjectAsync(string directory, ReadOnlyMemory<byte> manifest, DateTimeOffset? until, CancellationToken cancellationToken)
    {
        var prefix = KeyOf(directory) + "/";
        var retention = Lock is { } objectLock && until is { } end ? objectLock.Retention(end) : null;
        foreach (var file in Directory.EnumerateFiles(directory).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(file);
            if (name is ManifestName or DeletedManifestName || name.EndsWith(".tmp", StringComparison.Ordinal))
            {
                continue;
            }

            if (retention is null)
            {
                await Store.PutFileAsync(prefix + name, file, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await Lock!.Store.PutFileVersionAsync(prefix + name, file, retention, cancellationToken).ConfigureAwait(false);
            }
        }

        if (retention is null)
        {
            await Store.PutAsync(prefix + ManifestName, manifest, ifAbsent: true, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await Lock!.Store.PutVersionAsync(prefix + ManifestName, manifest, ifAbsent: true, retention, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Deletes an object there: the manifest first (from then on it is not committed), then its other files. With
    /// Object Lock every version goes for good, the manifest's first; one still locked stops the delete.
    /// </summary>
    public async Task DeleteObjectAsync(string directory, CancellationToken cancellationToken)
    {
        var prefix = KeyOf(directory) + "/";
        if (Lock is { } objectLock)
        {
            var versions = new List<ObjectVersion>();
            await foreach (var version in objectLock.Store.ListVersionsAsync(prefix, cancellationToken).ConfigureAwait(false))
            {
                versions.Add(version);
            }

            foreach (var version in versions.OrderBy(v => v.Key == prefix + ManifestName ? 0 : 1))
            {
                await objectLock.Store.DeleteVersionAsync(version.Key, version.VersionId, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        await Store.DeleteAsync(prefix + ManifestName, cancellationToken).ConfigureAwait(false);
        var rest = new List<string>();
        await foreach (var item in Store.ListAsync(prefix, cancellationToken).ConfigureAwait(false))
        {
            rest.Add(item.Key);
        }

        foreach (var key in rest)
        {
            await Store.DeleteAsync(key, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Makes the local directories of restore points and SQL Server backups match the object store (when the repository
    /// opens, before anything uses it): committed objects are downloaded as far as they are missing or differ, local
    /// ones that are not committed there are removed, and leftovers there without a manifest (an interrupted commit or
    /// delete) are deleted. Returns what it did, for the open report.
    /// </summary>
    public async Task<List<string>> SyncObjectsAsync(string tempDirectory, CancellationToken cancellationToken)
    {
        var report = new List<string>(_startReport);
        int downloaded = 0, removedLocal = 0, removedRemote = 0, keptRemote = 0;
        foreach (var area in ObjectAreas)
        {
            var remote = await ListObjectsAsync(area, cancellationToken).ConfigureAwait(false);
            foreach (var (key, files) in remote)
            {
                if (!files.ContainsKey(ManifestName))
                {
                    // With Object Lock nothing is removed at open: a missing manifest may be an attack, kept for a rollback.
                    if (Lock is not null)
                    {
                        keptRemote++;
                        continue;
                    }

                    foreach (var file in files.Values)
                    {
                        await Store.DeleteAsync(file.Key, cancellationToken).ConfigureAwait(false);
                    }

                    removedRemote++;
                    continue;
                }

                var directory = Path.Combine(Root, key.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(directory);
                var changed = false;
                foreach (var (name, file) in files.OrderBy(f => f.Key == ManifestName ? 1 : 0))
                {
                    var local = Path.Combine(directory, name);
                    if (File.Exists(local) && new FileInfo(local).Length == file.Size)
                    {
                        continue;
                    }

                    await DownloadAsync(file.Key, local, tempDirectory, cancellationToken).ConfigureAwait(false);
                    changed = true;
                }

                foreach (var local in Directory.EnumerateFiles(directory).ToList())
                {
                    if (!files.ContainsKey(Path.GetFileName(local)))
                    {
                        File.Delete(local);
                    }
                }

                if (changed)
                {
                    downloaded++;
                }
            }

            var areaDirectory = Path.Combine(Root, area.TrimEnd('/'));
            if (!Directory.Exists(areaDirectory))
            {
                continue;
            }

            foreach (var vmDirectory in Directory.EnumerateDirectories(areaDirectory).ToList())
            {
                foreach (var directory in Directory.EnumerateDirectories(vmDirectory).ToList())
                {
                    if (!remote.TryGetValue(KeyOf(directory), out var files) || !files.ContainsKey(ManifestName))
                    {
                        Directory.Delete(directory, recursive: true);
                        removedLocal++;
                    }
                }

                if (!Directory.EnumerateFileSystemEntries(vmDirectory).Any())
                {
                    Directory.Delete(vmDirectory);
                }
            }
        }

        if (downloaded > 0)
        {
            report.Add($"Brought {downloaded} restore point(s) and SQL Server backup(s) from {Location} into the local cache '{Root}'.");
        }

        if (removedLocal > 0)
        {
            report.Add($"Removed {removedLocal} restore point(s) and SQL Server backup(s) from the local cache '{Root}' that {Location} does not hold (any more).");
        }

        if (removedRemote > 0)
        {
            report.Add($"Removed {removedRemote} leftover(s) of interrupted backups or deletes in {Location} (objects without a manifest).");
        }

        if (keptRemote > 0)
        {
            report.Add($"Kept {keptRemote} object(s) without a manifest in {Location} (interrupted backups, or restore points deleted outside this server); " +
                       "garbage collection removes them once their lock has ended and no manifest of theirs is left.");
        }

        return report;
    }

    /// <summary>
    /// Garbage collection: deletes leftovers without a manifest whose newest part is older than <paramref name="cutoff"/>
    /// and that no active writer owns, and aborts multipart uploads older than a day. Returns how many objects it removed
    /// and, when the uploads could not be looked at, why: a note when the service does not allow it (nothing to fix
    /// here, so no warning), a warning for any other failure. Neither fails the garbage collection, which is done.
    /// </summary>
    /// <param name="active">Whether the object directory of this name belongs to an active writer.</param>
    public async Task<(int Removed, string? Note, string? Warning)> RemoveLeftoversAsync(DateTimeOffset cutoff, Func<string, bool> active, CancellationToken cancellationToken)
    {
        var removed = 0;
        foreach (var area in ObjectAreas)
        {
            foreach (var (key, files) in await ListObjectsAsync(area, cancellationToken).ConfigureAwait(false))
            {
                var name = key[(key.LastIndexOf('/') + 1)..];
                if (files.ContainsKey(ManifestName) || files.Values.Max(f => f.LastModified) > cutoff || active(name))
                {
                    continue;
                }

                if (Lock is { } objectLock)
                {
                    removed += await RemoveLockedLeftoverAsync(objectLock, key + "/", cancellationToken).ConfigureAwait(false) ? 1 : 0;
                    continue;
                }

                foreach (var file in files.Values)
                {
                    await Store.DeleteAsync(file.Key, cancellationToken).ConfigureAwait(false);
                }

                removed++;
            }
        }

        try
        {
            await Store.AbortStaleUploadsAsync(_time.GetUtcNow() - TimeSpan.FromDays(1), cancellationToken).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException ex)
        {
            return (removed, $"Unfinished multipart uploads are not looked at: {Reason(ex)}. Uploads cut off by a failure stay in the bucket " +
                "until a lifecycle rule of the bucket (abort incomplete multipart uploads) removes them, or until the key may list and abort them.", null);
        }
        catch (IOException ex)
        {
            return (removed, null, $"Unfinished multipart uploads older than a day were not removed: {Reason(ex)}. The next garbage collection tries again.");
        }

        return (removed, null, null);

        static string Reason(Exception ex) => ex.Message.TrimEnd(' ', '.', ':');
    }

    /// <summary>
    /// A leftover with Object Lock: one that ever had a manifest was deleted outside this server (kept for a rollback);
    /// else its versions go once their locks have ended. True when nothing of it is left.
    /// </summary>
    private async Task<bool> RemoveLockedLeftoverAsync(ObjectStoreLock objectLock, string prefix, CancellationToken cancellationToken)
    {
        var versions = new List<ObjectVersion>();
        await foreach (var version in objectLock.Store.ListVersionsAsync(prefix, cancellationToken).ConfigureAwait(false))
        {
            if (version.Key == prefix + ManifestName && !version.IsDeleteMarker)
            {
                return false;
            }

            versions.Add(version);
        }

        var left = 0;
        foreach (var version in versions)
        {
            try
            {
                await objectLock.Store.DeleteVersionAsync(version.Key, version.VersionId, cancellationToken).ConfigureAwait(false);
            }
            catch (ObjectLockedException)
            {
                left++;
            }
        }

        return left == 0;
    }

    /// <summary>Quick verify of an object's files: each local one is in the object store with the same size.</summary>
    public async Task CheckObjectAsync(string directory, string what, List<string> problems, CancellationToken cancellationToken)
    {
        var prefix = KeyOf(directory) + "/";
        var remote = new Dictionary<string, long>(StringComparer.Ordinal);
        await foreach (var item in Store.ListAsync(prefix, cancellationToken).ConfigureAwait(false))
        {
            remote[item.Key[prefix.Length..]] = item.Size;
        }

        foreach (var file in Directory.EnumerateFiles(directory))
        {
            var name = Path.GetFileName(file);
            if (name.EndsWith(".tmp", StringComparison.Ordinal))
            {
                continue;
            }

            if (!remote.TryGetValue(name, out var size))
            {
                problems.Add($"{what}: '{prefix}{name}' is missing in {Location}.");
            }
            else if (size != new FileInfo(file).Length)
            {
                problems.Add($"{what}: '{prefix}{name}' in {Location} has {size} bytes, the local copy {new FileInfo(file).Length}.");
            }
        }
    }

    /// <summary>Bytes the repository takes there (its sealed packs; indexes and manifests are small).</summary>
    public StorageStats Stats(long usedBytes) =>
        Options.QuotaBytes is { } quota ? new StorageStats(quota, Math.Max(0, quota - usedBytes)) : new StorageStats(0, long.MaxValue);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_heartbeat is not null)
        {
            await _heartbeat.DisposeAsync().ConfigureAwait(false);
            try
            {
                // Let the next installation in at once (only if the lease is still this one's).
                if (Lock is { } objectLock)
                {
                    await objectLock.SaveAsync(CancellationToken.None).ConfigureAwait(false);
                    if (_leaseVersion is { } leaseVersion)
                    {
                        await objectLock.Store.DeleteVersionAsync(LeaseKey, leaseVersion, CancellationToken.None).ConfigureAwait(false);
                    }
                }
                else if (await ReadLeaseAsync(CancellationToken.None).ConfigureAwait(false) is { } held && held.OwnerId == Options.OwnerId)
                {
                    await Store.DeleteAsync(LeaseKey, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or TimeoutException or InvalidOperationException)
            {
                // It expires by itself.
            }
        }

        _uploads.Dispose();
        await Store.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>The objects of an area ("restore-points/"): key of each object directory → its files by name.</summary>
    private async Task<Dictionary<string, Dictionary<string, ObjectInfo>>> ListObjectsAsync(string area, CancellationToken cancellationToken)
    {
        var objects = new Dictionary<string, Dictionary<string, ObjectInfo>>(StringComparer.Ordinal);
        await foreach (var item in Store.ListAsync(area, cancellationToken).ConfigureAwait(false))
        {
            // area/vm/ts_id/file
            var parts = item.Key.Split('/');
            if (parts.Length != 4 || parts[3].Length == 0)
            {
                continue;
            }

            var key = string.Join('/', parts[..3]);
            if (!objects.TryGetValue(key, out var files))
            {
                objects[key] = files = new Dictionary<string, ObjectInfo>(StringComparer.Ordinal);
            }

            files[parts[3]] = item;
        }

        return objects;
    }

    private async Task DownloadAsync(string key, string path, string tempDirectory, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(tempDirectory);
        var temp = Path.Combine(tempDirectory, $"{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await Store.GetFileAsync(key, temp, cancellationToken).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }
}
