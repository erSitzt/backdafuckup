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

    /// <summary>Aborts the unfinished multipart uploads below the prefix started before <paramref name="startedBefore"/>; returns how many.</summary>
    Task<int> AbortStaleUploadsAsync(DateTimeOffset startedBefore, CancellationToken cancellationToken);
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
