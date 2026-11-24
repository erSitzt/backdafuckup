namespace Backdafuckup.Core.Repository;

/// <summary>
/// A repository's format and the work that keeps its packs in shape (conversion to packs, packing loose chunks, repack
/// settings), beside backups and restores. Implemented where the repository is held: by the directory repository, and
/// for a repository on a backup proxy by the server's remote view of it.
/// </summary>
public interface IRepositoryMaintenance
{
    /// <summary>1: one file per chunk; 2: pack files.</summary>
    int FormatVersion { get; }

    /// <summary>Size of new packs (format 2), in bytes; 0 for format 1.</summary>
    long PackTargetSize { get; }

    /// <summary>Whether loose chunk files may still exist (a conversion to packs is not finished).</summary>
    bool LooseChunksMayExist { get; }

    /// <summary>What opening the repository found and repaired, for the server log.</summary>
    IReadOnlyList<string> OpenReport { get; }

    /// <summary>GC repacks a pack once this share of it is unreferenced.</summary>
    int RepackUnusedPercent { get; set; }

    /// <summary>The most bytes one GC run copies out of repacked packs.</summary>
    long RepackMaxBytesPerRun { get; set; }

    ValueTask<RepositoryPackStats?> GetPackStatsAsync(CancellationToken cancellationToken);

    /// <summary>Switches a format 1 repository to packs: new chunks go into packs from then on.</summary>
    Task UpgradeToPacksAsync(long packTargetSize, CancellationToken cancellationToken);

    /// <summary>Moves loose chunk files into packs for at most <paramref name="maxDuration"/>.</summary>
    Task<PackLooseResult> PackLooseChunksAsync(TimeSpan maxDuration, IProgress<string>? progress, CancellationToken cancellationToken);
}

/// <param name="Packs">Sealed packs.</param>
/// <param name="PackBytes">Their total size.</param>
/// <param name="IndexEntries">Chunks in the index.</param>
/// <param name="IndexMemoryBytes">Memory the index uses (approximate).</param>
/// <param name="LooseChunksMayExist">Whether loose chunk files may still exist (conversion not finished).</param>
/// <param name="UnusedBytes">Unreferenced bytes left in packs after the last GC.</param>
public sealed record RepositoryPackStats(long Packs, long PackBytes, long IndexEntries, long IndexMemoryBytes, bool LooseChunksMayExist, long UnusedBytes);

/// <param name="Packed">Loose chunks moved into packs.</param>
/// <param name="RemovedDuplicates">Loose files removed because a packed copy already existed.</param>
/// <param name="KeptDamaged">Loose files left in place because they could not be read or were damaged.</param>
/// <param name="Finished">False when the time limit stopped it.</param>
/// <param name="LooseChunksRemain">Whether loose chunk files remain (unreferenced ones are removed by GC).</param>
public sealed record PackLooseResult(long Packed, long RemovedDuplicates, long KeptDamaged, bool Finished, bool LooseChunksRemain);
