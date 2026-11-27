using Backdafuckup.Core.Repository;
using Backdafuckup.Server.Data;
using Backdafuckup.Storage;

namespace Backdafuckup.Server.Engine;

/// <summary>
/// The volume of a repository's directory, read without opening the repository: on this server from its file system; for
/// a repository on a backup proxy (<see cref="BackupRepositoryEntity.HostProxyId"/>) only the proxy can tell, so the
/// catalog's last known values stand (the proxy reports them, spec 2026-11-24-1246); one on object storage has no
/// volume (its quota, if any, stands).
/// </summary>
public static class RepositoryVolumes
{
    /// <summary>Online state and space of the repository's volume.</summary>
    public static (RepositoryState State, long? TotalBytes, long? FreeBytes) Probe(BackupRepositoryEntity repository)
    {
        ArgumentNullException.ThrowIfNull(repository);
        if (repository.HostProxyId is not null || repository.Kind == RepositoryKind.ObjectStore)
        {
            return (repository.State, repository.TotalBytes, repository.FreeBytes);
        }

        try
        {
            var drive = new DriveInfo(repository.Path);
            return (Directory.Exists(repository.Path) ? RepositoryState.Online : RepositoryState.Offline, drive.TotalSize, drive.AvailableFreeSpace);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return (RepositoryState.Offline, repository.TotalBytes, repository.FreeBytes);
        }
    }

    /// <summary>Format version and pack size from the repository's repo.json; (0, 0) when unreadable (or not on this server).</summary>
    public static (int Format, long PackSize) ReadFormat(BackupRepositoryEntity repository)
    {
        ArgumentNullException.ThrowIfNull(repository);
        return repository.Kind == RepositoryKind.ObjectStore ? (RepositoryDescriptor.PackFormatVersion, repository.ObjectStore?.PackTargetSize ?? 0)
            : repository.HostProxyId is null ? ReadFormat(repository.Path) : (0, 0);
    }

    /// <summary>Format version and pack size from repo.json in <paramref name="root"/> on this server; (0, 0) when unreadable.</summary>
    public static (int Format, long PackSize) ReadFormat(string root)
    {
        try
        {
            var descriptor = System.Text.Json.JsonSerializer.Deserialize(
                File.ReadAllBytes(System.IO.Path.Combine(root, LocalDirectoryRepository.DescriptorFileName)), CoreJsonContext.Default.RepositoryDescriptor);
            return descriptor is null ? (0, 0) : (descriptor.FormatVersion, descriptor.Packs?.TargetSize ?? 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return (0, 0);
        }
    }
}
