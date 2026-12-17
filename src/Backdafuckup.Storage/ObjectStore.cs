using Backdafuckup.Core.Repository;

namespace Backdafuckup.Storage;

/// <summary>An object of an object store; its key is relative to the store's prefix.</summary>
public sealed record ObjectInfo(string Key, long Size, DateTimeOffset LastModified);

/// <summary>
/// Object storage under one prefix (an S3 bucket and prefix), as a repository on object storage uses it (spec
/// 2026-11-27-0924). Keys are relative to the prefix and separated by '/'. Objects are written whole and never changed;
/// a put either stores the whole object or nothing.
/// </summary>
public interface IObjectStore : IAsyncDisposable
{
    /// <summary>Where the objects are ("s3://bucket/prefix at https://endpoint"), for messages.</summary>
    string Location { get; }

    /// <summary>Puts an object. With <paramref name="ifAbsent"/> an existing object is kept and <see cref="ObjectExistsException"/> thrown.</summary>
    Task PutAsync(string key, ReadOnlyMemory<byte> content, bool ifAbsent, CancellationToken cancellationToken);

    /// <summary>Puts a local file as an object (a large one in parts).</summary>
    Task PutFileAsync(string key, string path, CancellationToken cancellationToken);

    /// <summary>The whole object, or null when there is none.</summary>
    Task<byte[]?> TryGetAsync(string key, CancellationToken cancellationToken);

    /// <summary>Downloads an object into a local file (replaced); <see cref="ObjectNotFoundException"/> when there is none.</summary>
    Task GetFileAsync(string key, string path, CancellationToken cancellationToken);

    /// <summary>
    /// Fills <paramref name="destination"/> from <paramref name="offset"/> of the object: <see cref="ObjectNotFoundException"/>
    /// when there is none, <see cref="InvalidDataException"/> when it ends before.
    /// </summary>
    Task ReadRangeAsync(string key, long offset, Memory<byte> destination, CancellationToken cancellationToken);

    /// <summary>The object's size and time, or null when there is none.</summary>
    Task<ObjectInfo?> HeadAsync(string key, CancellationToken cancellationToken);

    /// <summary>Deletes an object; one that is not there is fine.</summary>
    Task DeleteAsync(string key, CancellationToken cancellationToken);

    /// <summary>Every object whose key starts with <paramref name="prefix"/>, in key order.</summary>
    IAsyncEnumerable<ObjectInfo> ListAsync(string prefix, CancellationToken cancellationToken);

    /// <summary>
    /// Aborts the unfinished multipart uploads below the prefix started before <paramref name="startedBefore"/>; returns
    /// how many. <see cref="UnauthorizedAccessException"/> when the service does not let the key list them.
    /// </summary>
    Task<int> AbortStaleUploadsAsync(DateTimeOffset startedBefore, CancellationToken cancellationToken);
}

/// <summary>How S3 Object Lock holds a version: Governance yields to a special permission, Compliance to nobody.</summary>
public enum ObjectLockMode
{
    Governance,
    Compliance,
}

/// <summary>A version's retention: it cannot be deleted or overwritten in place before <paramref name="Until"/>.</summary>
public sealed record ObjectRetention(ObjectLockMode Mode, DateTimeOffset Until);

/// <summary>One version of an object, or a delete marker, as a listing of versions shows it.</summary>
public sealed record ObjectVersion(string Key, string VersionId, long Size, DateTimeOffset LastModified, bool IsLatest, bool IsDeleteMarker);

/// <summary>An object's current version (or the one asked for): its id, size, time and retention.</summary>
public sealed record ObjectVersionInfo(string Key, string VersionId, long Size, DateTimeOffset LastModified, ObjectRetention? Retention);

/// <summary>The bucket's default retention, which every new version gets unless it names its own.</summary>
public sealed record BucketDefaultRetention(ObjectLockMode Mode, int? Days, int? Years);

/// <summary>What the bucket does with versions: versioning, Object Lock and its default retention.</summary>
public sealed record BucketLockState(bool VersioningEnabled, bool ObjectLockEnabled, BucketDefaultRetention? DefaultRetention);

/// <summary>
/// Object storage with versions and S3 Object Lock (spec 2026-12-09-2316): puts that lock the version they make and
/// return its id, retention of one version, versions listed, deleted, read and copied back by id. Plain deletes leave a
/// delete marker; a locked version cannot be deleted (<see cref="ObjectLockedException"/>) and its retention only grows.
/// </summary>
public interface IVersionedObjectStore : IObjectStore
{
    /// <summary>Puts an object as a new version, locked until <paramref name="retention"/> if given; returns the version's id.</summary>
    Task<string> PutVersionAsync(string key, ReadOnlyMemory<byte> content, bool ifAbsent, ObjectRetention? retention, CancellationToken cancellationToken);

    /// <summary>Puts a local file as a new version (a large one in parts), locked if given; returns the version's id.</summary>
    Task<string> PutFileVersionAsync(string key, string path, ObjectRetention? retention, CancellationToken cancellationToken);

    /// <summary>The current version (or <paramref name="versionId"/>) with its retention, or null when there is none (or a delete marker).</summary>
    Task<ObjectVersionInfo?> HeadVersionAsync(string key, string? versionId, CancellationToken cancellationToken);

    /// <summary>The content of one version, or null when there is none.</summary>
    Task<byte[]?> TryGetVersionAsync(string key, string versionId, CancellationToken cancellationToken);

    /// <summary>Locks a version until a later time; a shorter one is refused (<see cref="ObjectLockedException"/>).</summary>
    Task ExtendRetentionAsync(string key, string versionId, ObjectRetention retention, CancellationToken cancellationToken);

    /// <summary>Every version and delete marker of every key that starts with <paramref name="prefix"/>: keys in order, the newest version first.</summary>
    IAsyncEnumerable<ObjectVersion> ListVersionsAsync(string prefix, CancellationToken cancellationToken);

    /// <summary>Deletes one version (or delete marker) for good; a locked one throws <see cref="ObjectLockedException"/>.</summary>
    Task DeleteVersionAsync(string key, string versionId, CancellationToken cancellationToken);

    /// <summary>Makes a copy of an older version the current one (locked if given); returns the new version's id.</summary>
    Task<string> CopyVersionAsync(string key, string versionId, ObjectRetention? retention, CancellationToken cancellationToken);

    /// <summary>Versioning, Object Lock and the default retention of the bucket.</summary>
    Task<BucketLockState> GetLockStateAsync(CancellationToken cancellationToken);

    /// <summary>The service's clock (its Date header), to compare with this machine's before locking anything.</summary>
    Task<DateTimeOffset?> ServerTimeAsync(CancellationToken cancellationToken);
}

/// <summary>A version is locked by S3 Object Lock: it cannot be deleted, overwritten in place or kept for a shorter time.</summary>
public sealed class ObjectLockedException(string location, string key, string message)
    : IOException($"Object '{key}' in {location} is locked: {message}")
{
    public string Key { get; } = key;
}

/// <summary>The object does not exist (a <see cref="FileNotFoundException"/>, as a missing pack file is for a directory repository).</summary>
public sealed class ObjectNotFoundException(string location, string key)
    : FileNotFoundException($"Object '{key}' does not exist in {location}.", key);

/// <summary>A put that must not overwrite found the object there already.</summary>
public sealed class ObjectExistsException(string location, string key)
    : IOException($"Object '{key}' exists in {location} already.");

/// <summary>The repository on object storage is held by another installation (its lease is fresh).</summary>
public sealed class RepositoryInUseException(string location, string owner, DateTimeOffset heartbeatUtc)
    : IOException($"The repository at {location} is in use by {owner} (last seen {heartbeatUtc:yyyy-MM-dd HH:mm:ss} UTC). " +
                  "Remove it there first, or take it over if that installation no longer uses it.")
{
    public string Owner { get; } = owner;

    public DateTimeOffset HeartbeatUtc { get; } = heartbeatUtc;
}

/// <summary>
/// The repository's repo.json was deleted or overwritten at the provider while an earlier version of it is kept there
/// (a bucket with versions, as with S3 Object Lock): it looks attacked, and a rollback to before <see cref="ChangedUtc"/>
/// brings it back.
/// </summary>
public sealed class RepositoryTamperedException(string location, Guid repositoryId, DateTimeOffset changedUtc, bool deleted)
    : InvalidOperationException(
        $"repo.json of {location} was {(deleted ? "deleted" : "overwritten")} at the provider at {changedUtc:yyyy-MM-dd HH:mm:ss} UTC (the service's clock), " +
        "while its earlier version is kept there: the repository looks attacked, since then at the latest. Roll it back to a time before the attack " +
        "(Repositories, the repository's menu, Roll back; its preview says how many restore points come back), and change its access keys.")
{
    public string Location { get; } = location;

    /// <summary>The repository the kept version of repo.json names.</summary>
    public Guid RepositoryId { get; } = repositoryId;

    /// <summary>When repo.json was first changed after its kept version (on the service's clock).</summary>
    public DateTimeOffset ChangedUtc { get; } = changedUtc;

    /// <summary>Deleted (a delete marker on top); otherwise overwritten.</summary>
    public bool Deleted { get; } = deleted;
}

/// <summary>A repository whose repo.json is hidden or overwritten: its last good descriptor, and when that was changed.</summary>
public sealed record HiddenRepository(RepositoryDescriptor Descriptor, DateTimeOffset ChangedUtc, bool Deleted);

/// <summary>How this installation holds a repository on object storage.</summary>
public sealed record ObjectStoreOptions
{
    /// <summary>The installation that holds the repository (its lease names it).</summary>
    public required Guid OwnerId { get; init; }

    /// <summary>"backup server backup01", for the message another installation gets.</summary>
    public required string OwnerName { get; init; }

    /// <summary>Takes the lease from another installation that still holds it.</summary>
    public bool TakeOver { get; init; }

    /// <summary>Packs younger than this are never repacked (providers that bill a minimum storage time).</summary>
    public TimeSpan MinRepackAge { get; init; }

    /// <summary>The space it may use (for free space and placement); null: no limit.</summary>
    public long? QuotaBytes { get; init; }

    /// <summary>Sealed packs uploaded at the same time.</summary>
    public int UploadsInFlight { get; init; } = 4;
}
