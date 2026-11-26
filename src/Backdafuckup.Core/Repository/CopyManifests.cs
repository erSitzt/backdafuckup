namespace Backdafuckup.Core.Repository;

/// <summary>How a restore point's manifest reads as a copy made by a backup copy job.</summary>
public static class CopyManifests
{
    /// <summary>
    /// The copy belongs to no backup job and is no base for one: the job and every base are left out, and so is every
    /// change token (they stay with the original, whose job releases them on the hypervisor). <see cref="RestorePointManifest.Copy"/>
    /// records where it came from.
    /// </summary>
    public static RestorePointManifest ForCopy(RestorePointManifest manifest, Guid copyJobId, string copyJobName, Guid sourceRestorePointId)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest with
        {
            Job = null,
            BaseRestorePointId = null,
            Copy = new ManifestCopy(copyJobId, copyJobName, sourceRestorePointId, manifest.Job),
            Disks = [.. manifest.Disks.Select(d => d with { ChangeToken = null })],
            Memory = manifest.Memory is { } memory ? memory with { ChangeToken = null } : null,
            FileTrees = [.. manifest.FileTrees.Select(t => t with { BaseRestorePointId = null })],
        };
    }
}
