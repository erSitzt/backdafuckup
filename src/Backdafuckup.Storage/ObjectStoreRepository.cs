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
    /// <summary>
    /// Creates a repository in the empty prefix of <paramref name="store"/> and opens it with its local cache in
    /// <paramref name="cacheRoot"/>. The store belongs to the repository from then on.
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
        RepositoryEncryptionSetup? encryption = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        time ??= TimeProvider.System;
        try
        {
            var descriptor = LocalDirectoryRepository.NewDescriptor(chunkSize, compressionLevel, packTargetSize, time, allowLoose: false, encryption);
            await foreach (var item in store.ListAsync(string.Empty, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException(item.Key == LocalDirectoryRepository.DescriptorFileName
                    ? $"{store.Location} contains a backup repository already. Add it to import it instead of creating a new one."
                    : $"{store.Location} is not empty (it holds '{item.Key}'); a new repository needs a prefix of its own.");
            }

            var json = JsonSerializer.SerializeToUtf8Bytes(descriptor, CoreJsonContext.Default.RepositoryDescriptor);
            await store.PutAsync(LocalDirectoryRepository.DescriptorFileName, json, ifAbsent: true, cancellationToken).ConfigureAwait(false);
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
    public static async Task<LocalDirectoryRepository> OpenAsync(
        IObjectStore store, string cacheRoot, ObjectStoreOptions options, CancellationToken cancellationToken, TimeProvider? time = null, RepositoryKey? key = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheRoot);
        time ??= TimeProvider.System;
        var root = Path.GetFullPath(cacheRoot);
        var backend = new ObjectStoreBackend(store, options, root, time);
        try
        {
            var (descriptor, json) = await backend.GetDescriptorAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"{store.Location} is not a backup repository ({LocalDirectoryRepository.DescriptorFileName} is missing).");
            if (!descriptor.IsPacked || descriptor.Packs is null)
            {
                throw new NotSupportedException($"The repository at {store.Location} has format version {descriptor.FormatVersion}; object storage holds pack repositories (version 2 and later) only.");
            }

            LocalDirectoryRepository.CheckDescriptor(descriptor, store.Location);
            LocalDirectoryRepository.CipherFor(descriptor, key, store.Location)?.Dispose();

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
}
