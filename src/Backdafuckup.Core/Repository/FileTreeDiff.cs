namespace Backdafuckup.Core.Repository;

/// <summary>What happened to a file between two trees.</summary>
public enum FileTreeChangeKind
{
    Added,
    Changed,
    Removed,
}

/// <summary>A file (or link) that differs between two trees, with its entry before and after (null where it does not exist).</summary>
public sealed record FileTreeChange(string Path, FileTreeChangeKind Kind, FileTreeEntry? Before, FileTreeEntry? After);

/// <summary>
/// The files whose content differs between two file trees (spec 2026-12-04-1144-folder-change-detection): added, changed
/// (another content reference: chunks are named by their content, so the same bytes give the same reference) and removed.
/// Times and other metadata alone do not count. Listings are sorted by name and named by their encoding, so a folder whose
/// listing is the same in both trees is skipped whole; only folders on the way to a change are read.
/// </summary>
public static class FileTreeDiff
{
    /// <param name="before">The older tree's root; null: every file of <paramref name="after"/> is added.</param>
    /// <param name="after">The newer tree's root; null: every file of <paramref name="before"/> is removed.</param>
    public static IEnumerable<FileTreeChange> Compare(
        ChunkStreamRef? before, IChunkReader beforeChunks, int beforeChunkSize, ChunkStreamRef? after, IChunkReader afterChunks, int afterChunkSize, string prefix = "")
    {
        if (before is not null && after is not null && before.Key() == after.Key())
        {
            yield break;
        }

        var older = before is null || before.Length == 0 ? [] : FileTreeListing.Deserialize(ChunkStreams.ReadAll(before, beforeChunks, beforeChunkSize));
        var newer = after is null || after.Length == 0 ? [] : FileTreeListing.Deserialize(ChunkStreams.ReadAll(after, afterChunks, afterChunkSize));
        int i = 0, j = 0;
        while (i < older.Count || j < newer.Count)
        {
            var order = i >= older.Count ? 1 : j >= newer.Count ? -1 : older[i].Name.AsSpan().SequenceCompareTo(newer[j].Name);
            var old = order <= 0 ? older[i++] : null;
            var now = order >= 0 ? newer[j++] : null;
            var path = Path(prefix, (now ?? old)!.DisplayName);

            var oldFolder = old?.Type == FileTreeEntryType.Directory ? old : null;
            var newFolder = now?.Type == FileTreeEntryType.Directory ? now : null;
            if (oldFolder is not null || newFolder is not null)
            {
                foreach (var change in Compare(oldFolder?.Listing ?? (oldFolder is null ? null : ChunkStreamRef.Empty), beforeChunks, beforeChunkSize,
                             newFolder?.Listing ?? (newFolder is null ? null : ChunkStreamRef.Empty), afterChunks, afterChunkSize, path))
                {
                    yield return change;
                }
            }

            var oldFile = Countable(old) ? old : null;
            var newFile = Countable(now) ? now : null;
            if (oldFile is null && newFile is null)
            {
                continue;
            }

            if (oldFile is null)
            {
                yield return new FileTreeChange(path, FileTreeChangeKind.Added, null, newFile);
            }
            else if (newFile is null)
            {
                yield return new FileTreeChange(path, FileTreeChangeKind.Removed, oldFile, null);
            }
            else if (!SameContent(oldFile, newFile))
            {
                yield return new FileTreeChange(path, FileTreeChangeKind.Changed, oldFile, newFile);
            }
        }
    }

    private static string Path(string prefix, string name) => prefix.Length == 0 ? name : $"{prefix}/{name}";

    /// <summary>Files and links count; folders are walked, special files left out.</summary>
    private static bool Countable(FileTreeEntry? entry) => entry?.Type is FileTreeEntryType.File or FileTreeEntryType.Symlink;

    private static bool SameContent(FileTreeEntry before, FileTreeEntry after) =>
        before.Type == after.Type
        && before.Size == after.Size
        && (before.Type == FileTreeEntryType.Symlink
            ? before.LinkTarget.AsSpan().SequenceEqual(after.LinkTarget)
            : (before.Content ?? ChunkStreamRef.Empty).Key() == (after.Content ?? ChunkStreamRef.Empty).Key());
}
