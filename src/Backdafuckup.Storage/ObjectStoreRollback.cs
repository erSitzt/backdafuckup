namespace Backdafuckup.Storage;

/// <summary>What a rollback of a repository on a bucket with versions did, or (a preview) would do.</summary>
/// <param name="To">The point in time it rolls back to.</param>
/// <param name="Preview">Nothing was changed: the numbers say what a rollback would do.</param>
/// <param name="Objects">Objects (keys) looked at.</param>
/// <param name="Restored">Objects whose version of then is current again (after a delete or an overwrite).</param>
/// <param name="CopiedBack">Of those, objects whose version of then was copied back over a newer locked version.</param>
/// <param name="Hidden">Objects made after then that are locked: hidden behind a delete marker.</param>
/// <param name="VersionsRemoved">Versions and delete markers made after then, deleted (those of the index not counted).</param>
/// <param name="RestorePoints">Restore points and SQL Server backups that are back (their manifest was deleted or changed after then).</param>
/// <param name="IndexObjects">Index segments and the retention ledger dropped: the repository rebuilds them from its packs when it opens.</param>
/// <param name="Locked">Some of the objects with a newer locked version (at most 20), for the message.</param>
public sealed record ObjectStoreRollbackResult(
    DateTimeOffset To, bool Preview, int Objects, int Restored, int CopiedBack, int Hidden, int VersionsRemoved, int RestorePoints, int IndexObjects,
    IReadOnlyList<string> Locked)
{
    /// <summary>One line for the console and the log.</summary>
    public string Summary =>
        (Preview ? $"Rolling back to {To:yyyy-MM-dd HH:mm:ss} UTC would bring back " : $"Rolled back to {To:yyyy-MM-dd HH:mm:ss} UTC: brought back ") +
        $"{RestorePoints} restore point(s) or SQL Server backup(s) and {Restored} object(s) in all" +
        (CopiedBack > 0 ? $" ({CopiedBack} copied back over a newer locked version)" : string.Empty) +
        $"; {VersionsRemoved} newer version(s) and delete marker(s) {(Preview ? "would be" : "were")} deleted" +
        (Hidden > 0 ? $", {Hidden} newer locked object(s) hidden" : string.Empty) +
        $". Of {Objects} object(s) the others are unchanged; the index is rebuilt from the packs when the repository opens.";
}

/// <summary>
/// Rolls a repository on a bucket with versions and S3 Object Lock back to how it was at a point in time (spec
/// 2026-12-09-2316, P7), after someone with its access key deleted or overwrote objects. For each key the version that
/// was current then becomes current again: newer versions and delete markers are deleted by id; where a newer version
/// is locked, the version of then is copied back over it. Keys made after then are deleted, or hidden behind a delete
/// marker where they are locked. Index segments and the retention ledger are dropped (the repository rebuilds them from
/// its packs when it opens); the lease is left alone. The repository must be closed everywhere while it runs, and its
/// local cache dropped afterwards.
/// </summary>
public static class ObjectStoreRollback
{
    private const string ManifestSuffix = "/" + LocalDirectoryRepository.ManifestFileName;

    public static async Task<ObjectStoreRollbackResult> RunAsync(IObjectStore store, DateTimeOffset to, bool preview, CancellationToken cancellationToken, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (store is not IVersionedObjectStore versioned)
        {
            throw new NotSupportedException($"{store.Location} keeps no versions of its objects; only a repository with S3 Object Lock can be rolled back.");
        }

        // Without versioning a listing of versions names only the current objects: deleting by id would delete for good.
        var state = await versioned.GetLockStateAsync(cancellationToken).ConfigureAwait(false);
        if (!state.VersioningEnabled || !state.ObjectLockEnabled)
        {
            throw new NotSupportedException($"The bucket of {store.Location} has no {(state.VersioningEnabled ? "S3 Object Lock" : "versioning")}; only a repository with S3 Object Lock can be rolled back.");
        }

        var now = (time ?? TimeProvider.System).GetUtcNow();
        if (to > now)
        {
            throw new ArgumentOutOfRangeException(nameof(to), $"{to:yyyy-MM-dd HH:mm:ss} UTC lies in the future; roll back to a time before the objects were deleted or changed.");
        }

        // Every key with its versions, newest first, as the bucket lists them.
        var keys = new Dictionary<string, List<ObjectVersion>>(StringComparer.Ordinal);
        await foreach (var version in versioned.ListVersionsAsync(string.Empty, cancellationToken).ConfigureAwait(false))
        {
            if (!keys.TryGetValue(version.Key, out var versions))
            {
                keys[version.Key] = versions = [];
            }

            versions.Add(version);
        }

        int restored = 0, copiedBack = 0, hidden = 0, removed = 0, restorePoints = 0, index = 0;
        var locked = new List<string>();
        foreach (var (key, versions) in keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (key == ObjectStoreBackend.LeaseKey)
            {
                continue;
            }

            // The index is dropped whole; everything else goes back to its version of then (none: it did not exist).
            var isIndex = key.StartsWith(ObjectStoreBackend.IndexPrefix, StringComparison.Ordinal);
            var then = isIndex ? null : versions.FirstOrDefault(v => v.LastModified <= to);
            var target = then is { IsDeleteMarker: false } ? then : null;
            var newer = isIndex ? versions : versions.Where(v => v.LastModified > to).ToList();
            if (newer.Count == 0)
            {
                continue;
            }

            var stays = new List<ObjectVersion>();
            foreach (var version in newer)
            {
                if (preview)
                {
                    if (!version.IsDeleteMarker && await IsLockedAsync(versioned, version, now, cancellationToken).ConfigureAwait(false))
                    {
                        stays.Add(version);
                        continue;
                    }
                }
                else
                {
                    try
                    {
                        await versioned.DeleteVersionAsync(key, version.VersionId, cancellationToken).ConfigureAwait(false);
                    }
                    catch (ObjectLockedException)
                    {
                        stays.Add(version);
                        continue;
                    }
                }

                if (!isIndex)
                {
                    removed++;
                }
            }

            if (isIndex)
            {
                index++;
            }

            // A newer version that stays is the current one: the version of then is copied over it, or the key hidden.
            if (stays.Count > 0)
            {
                if (locked.Count < 20)
                {
                    locked.Add(key);
                }

                if (target is not null)
                {
                    if (!preview)
                    {
                        var retention = (await versioned.HeadVersionAsync(key, target.VersionId, cancellationToken).ConfigureAwait(false))?.Retention;
                        await versioned.CopyVersionAsync(key, target.VersionId, retention is { } r && r.Until > now ? r : null, cancellationToken).ConfigureAwait(false);
                    }

                    copiedBack++;
                }
                else
                {
                    if (!preview)
                    {
                        await versioned.DeleteAsync(key, cancellationToken).ConfigureAwait(false);
                    }

                    hidden++;
                }
            }

            if (target is not null)
            {
                restored++;
                if (key.EndsWith(ManifestSuffix, StringComparison.Ordinal))
                {
                    restorePoints++;
                }
            }
        }

        return new ObjectStoreRollbackResult(to, preview, keys.Count, restored, copiedBack, hidden, removed, restorePoints, index, locked);
    }

    private static async Task<bool> IsLockedAsync(IVersionedObjectStore store, ObjectVersion version, DateTimeOffset now, CancellationToken cancellationToken) =>
        (await store.HeadVersionAsync(version.Key, version.VersionId, cancellationToken).ConfigureAwait(false))?.Retention is { } retention && retention.Until > now;
}
