using System.Text.Json;
using Backdafuckup.Core.Repository;
using Backdafuckup.Storage.Crypto;

namespace Backdafuckup.Storage;

/// <summary>
/// Repositories on object storage, e.g. an S3 bucket (spec 2026-11-27-0924): a <see cref="LocalDirectoryRepository"/>
/// whose directory is a local cache (index, manifests and indexes of disks, packs being written) and whose sealed packs,
/// index segments and committed restore points and SQL Server backups are in the object store. Same formats, same
/// interfaces; reuse checks never cost a request.
/// </summary>
public static class ObjectStoreRepository
{
    /// <summary>How far this machine's clock may be off the service's for S3 Object Lock.</summary>
    public static TimeSpan ObjectLockClockMargin => ObjectStoreLock.ClockMargin;

    /// <summary>
    /// Creates a repository in the empty prefix of <paramref name="store"/> and opens it with its local cache in
    /// <paramref name="cacheRoot"/>. The store belongs to the repository from then on. With
    /// <paramref name="objectLock"/> the bucket must have versioning and S3 Object Lock, and the prefix may hold no
    /// versions either.
    /// </summary>
    public static async Task<LocalDirectoryRepository> CreateAsync(
        IObjectStore store,
        string cacheRoot,
        ObjectStoreOptions options,
        CancellationToken cancellationToken,
        int chunkSize = LocalDirectoryRepository.DefaultChunkSize,
        int compressionLevel = LocalDirectoryRepository.DefaultCompressionLevel,
        TimeProvider? time = null,
        long packTargetSize = LocalDirectoryRepository.DefaultPackTargetSize,
        RepositoryEncryptionSetup? encryption = null,
        RepositoryObjectLock? objectLock = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        time ??= TimeProvider.System;
        try
        {
            var descriptor = LocalDirectoryRepository.NewDescriptor(chunkSize, compressionLevel, packTargetSize, time, allowLoose: false, encryption, objectLock);

            // An attacked repository there (its repo.json deleted, its earlier version kept) is rolled back, not replaced.
            if (await FindHiddenAsync(store, cancellationToken).ConfigureAwait(false) is { } hidden)
            {
                throw new InvalidOperationException(
                    $"{store.Location} holds a repository whose repo.json was {(hidden.Deleted ? "deleted" : "overwritten")} at {hidden.ChangedUtc:yyyy-MM-dd HH:mm:ss} UTC " +
                    "while its earlier version is kept: roll that repository back instead of creating a new one there.");
            }

            await foreach (var item in store.ListAsync(string.Empty, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException(item.Key == LocalDirectoryRepository.DescriptorFileName
                    ? $"{store.Location} contains a backup repository already. Add it to import it instead of creating a new one."
                    : $"{store.Location} is not empty (it holds '{item.Key}'); a new repository needs a prefix of its own.");
            }

            var json = JsonSerializer.SerializeToUtf8Bytes(descriptor, CoreJsonContext.Default.RepositoryDescriptor);
            if (objectLock is null)
            {
                await store.PutAsync(LocalDirectoryRepository.DescriptorFileName, json, ifAbsent: true, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // Versions of an earlier repository there would get in the way of a rollback.
                var versioned = await CheckLockedBucketAsync(store, cancellationToken).ConfigureAwait(false);
                await foreach (var version in versioned.ListVersionsAsync(string.Empty, cancellationToken).ConfigureAwait(false))
                {
                    throw new InvalidOperationException($"{store.Location} is not empty (it holds versions of '{version.Key}'); a new repository with Object Lock needs a prefix of its own.");
                }

                var retention = new ObjectRetention(
                    objectLock.Mode == RepositoryObjectLock.Governance ? ObjectLockMode.Governance : ObjectLockMode.Compliance,
                    time.GetUtcNow() + TimeSpan.FromDays(objectLock.Days) + ObjectStoreLock.Grace);
                await versioned.PutVersionAsync(LocalDirectoryRepository.DescriptorFileName, json, ifAbsent: true, retention, cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            await store.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return await OpenAsync(store, cacheRoot, options, cancellationToken, time, encryption?.Key).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens the repository in <paramref name="store"/>: takes its lease (refused while another installation holds it),
    /// brings the local cache in <paramref name="cacheRoot"/> up to date (it is made anew when it belongs to another
    /// repository) and recovers from interrupted writes. The store belongs to the repository from then on. An encrypted
    /// repository needs its <paramref name="key"/>, checked before the lease is taken.
    /// </summary>
    /// <summary>
    /// A repository whose repo.json is gone (a delete marker) or unreadable (overwritten) while an earlier version of it is
    /// kept, as on a bucket with S3 Object Lock after an attack: that version's descriptor, and when the first change after
    /// it was made (on the service's clock). Null when no such version is there, or the service keeps no versions.
    /// </summary>
    public static async Task<HiddenRepository?> FindHiddenAsync(IObjectStore store, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (store is not IVersionedObjectStore versioned)
        {
            return null;
        }

        var versions = new List<ObjectVersion>();
        try
        {
            await foreach (var version in versioned.ListVersionsAsync(LocalDirectoryRepository.DescriptorFileName, cancellationToken).ConfigureAwait(false))
            {
                if (version.Key == LocalDirectoryRepository.DescriptorFileName)
                {
                    versions.Add(version);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException)
        {
            return null; // A service that does not list versions.
        }

        // Newest first: the current one (a delete marker, or what overwrote it) is the first; the newest readable one
        // below it is what the repository wrote last.
        if (versions.Count == 0 || (!versions[0].IsDeleteMarker && Readable(await versioned.TryGetVersionAsync(versions[0].Key, versions[0].VersionId, cancellationToken).ConfigureAwait(false)) is not null))
        {
            return null;
        }

        for (var i = 1; i < versions.Count; i++)
        {
            if (!versions[i].IsDeleteMarker
                && Readable(await versioned.TryGetVersionAsync(versions[i].Key, versions[i].VersionId, cancellationToken).ConfigureAwait(false)) is { } descriptor)
            {
                return new HiddenRepository(descriptor, versions[i - 1].LastModified, versions[0].IsDeleteMarker);
            }
        }

        return null;

        static RepositoryDescriptor? Readable(byte[]? json)
        {
            try
            {
                return json is null ? null : JsonSerializer.Deserialize(json, CoreJsonContext.Default.RepositoryDescriptor) is { RepositoryId: var id } d && id != Guid.Empty ? d : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    /// <summary>How the lease of an encrypted repository names the installation that holds it (not by its machine's name).</summary>
    public static string AnonymousOwner(Guid ownerId) => $"an installation of backdafuckup ({ownerId.ToString("N")[..8]})";

    public static async Task<LocalDirectoryRepository> OpenAsync(
        IObjectStore store, string cacheRoot, ObjectStoreOptions options, CancellationToken cancellationToken, TimeProvider? time = null, RepositoryKey? key = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheRoot);
        time ??= TimeProvider.System;
        var root = Path.GetFullPath(cacheRoot);

        // The lease is readable at the provider: an encrypted repository's names this installation by a part of its id only.
        var backend = new ObjectStoreBackend(store, key is null ? options : options with { OwnerName = AnonymousOwner(options.OwnerId) }, root, time);
        try
        {
            (RepositoryDescriptor Descriptor, byte[] Json)? read = null;
            Exception? damaged = null;
            try
            {
                read = await backend.GetDescriptorAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                damaged = ex;
            }

            if (read is not var (descriptor, json))
            {
                // Deleted or overwritten while its earlier version is kept (S3 Object Lock): an attack, for a rollback.
                if (await FindHiddenAsync(store, cancellationToken).ConfigureAwait(false) is { } hidden)
                {
                    throw new RepositoryTamperedException(store.Location, hidden.Descriptor.RepositoryId, hidden.ChangedUtc, hidden.Deleted);
                }

                throw damaged is not null
                    ? new InvalidDataException($"{LocalDirectoryRepository.DescriptorFileName} of {store.Location} cannot be read: {damaged.Message}", damaged)
                    : new InvalidOperationException($"{store.Location} is not a backup repository ({LocalDirectoryRepository.DescriptorFileName} is missing).");
            }
            if (!descriptor.IsPacked || descriptor.Packs is null)
            {
                throw new NotSupportedException($"The repository at {store.Location} has format version {descriptor.FormatVersion}; object storage holds pack repositories (version 2 and later) only.");
            }

            LocalDirectoryRepository.CheckDescriptor(descriptor, store.Location);
            LocalDirectoryRepository.CipherFor(descriptor, key, store.Location)?.Dispose();
            if (descriptor.ObjectLock is { } objectLock)
            {
                await backend.StartLockAsync(objectLock, cancellationToken).ConfigureAwait(false);
            }

            await backend.AcquireLeaseAsync(cancellationToken).ConfigureAwait(false);

            // The cache is of this repository, or it is made anew.
            var local = Path.Combine(root, LocalDirectoryRepository.DescriptorFileName);
            if (File.Exists(local))
            {
                var cached = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(local, cancellationToken).ConfigureAwait(false), CoreJsonContext.Default.RepositoryDescriptor);
                if (cached?.RepositoryId != descriptor.RepositoryId)
                {
                    Directory.Delete(root, recursive: true);
                }
            }

            foreach (var sub in new[] { "restore-points", "sql-backups", "tmp" })
            {
                Directory.CreateDirectory(Path.Combine(root, sub));
            }

            PackStore.CreateDirectories(root);
            await File.WriteAllBytesAsync(local, json, cancellationToken).ConfigureAwait(false);
            return await LocalDirectoryRepository.OpenCoreAsync(root, cancellationToken, time, backend, key).ConfigureAwait(false);
        }
        catch
        {
            await backend.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>The store of a bucket with versioning and S3 Object Lock (and no default retention), else why not.</summary>
    public static async Task<IVersionedObjectStore> CheckLockedBucketAsync(IObjectStore store, CancellationToken cancellationToken)
    {
        if (store is not IVersionedObjectStore versioned)
        {
            throw new NotSupportedException($"{store.Location} offers no S3 Object Lock.");
        }

        var state = await versioned.GetLockStateAsync(cancellationToken).ConfigureAwait(false);
        if (!state.ObjectLockEnabled)
        {
            throw new InvalidOperationException($"The bucket of {store.Location} has no S3 Object Lock. It can only be turned on when a bucket is made: make a new bucket with Object Lock at the provider.");
        }

        if (!state.VersioningEnabled)
        {
            throw new InvalidOperationException($"The bucket of {store.Location} has versioning suspended; Object Lock needs it enabled.");
        }

        if (state.DefaultRetention is { } retention)
        {
            throw new InvalidOperationException(
                $"The bucket of {store.Location} locks every new object by default ({retention.Mode}, {(retention.Days is { } days ? $"{days} day(s)" : $"{retention.Years} year(s)")}). " +
                "Remove the default retention at the provider: the repository locks what it writes itself, and its lease and indexes must stay deletable.");
        }

        return versioned;
    }
}
