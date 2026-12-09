using Backdafuckup.Contracts;
using Backdafuckup.Core.Repository;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;
using Backdafuckup.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Backdafuckup.Server.ScaleOut;

/// <summary>Settings of scale-out repositories (section <c>ScaleOut</c>).</summary>
public sealed class ScaleOutOptions
{
    /// <summary>Allows two extents of one scale-out on the same volume (tests, a lab); their free space would count twice.</summary>
    public bool AllowSameVolume { get; set; }

    /// <summary>How long switching maintenance on waits for an extent to become idle before it answers "waiting for …".</summary>
    public TimeSpan MaintenanceWait { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How often the balancer checks extents, cleans up after moves and starts automatic rebalancing.</summary>
    public TimeSpan BalancerInterval { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>A refused scale-out request: the message says why, the status code how (400, 404, 409).</summary>
public sealed class ScaleOutRequestException(string message, int statusCode = StatusCodes.Status400BadRequest) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>Adds extents (converting a standalone repository), seals them and switches their maintenance.</summary>
public sealed class ScaleOutAdmin(
    IDbContextFactory<AppDbContext> dbFactory,
    RepositoryManager repositories,
    ExtentSpace volumes,
    TimeProvider time,
    IOptions<ScaleOutOptions> options,
    Proxies.ProxyAgents? proxies = null,
    RepositoryKeys? keys = null)
{
    /// <summary>
    /// Adds a directory as an extent of the scale-out repository <paramref name="repositoryId"/>, or converts the
    /// standalone repository <paramref name="repositoryId"/> into the first extent of a new scale-out repository.
    /// Returns the scale-out repository and the new extent; an existing directory's restore points are imported after.
    /// </summary>
    public async Task<(BackupRepositoryEntity ScaleOut, BackupRepositoryEntity Extent, bool Existing)> AddExtentAsync(Guid repositoryId, AddExtentDto request, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var target = await db.Repositories.FirstOrDefaultAsync(r => r.Id == repositoryId, cancellationToken).ConfigureAwait(false)
            ?? throw new ScaleOutRequestException($"Repository {repositoryId} does not exist.", StatusCodes.Status404NotFound);
        if (target.ScaleOutId is not null)
        {
            throw new ScaleOutRequestException($"{target.Name} is an extent; add the new extent to its scale-out repository.");
        }

        if (target.Kind == RepositoryKind.ObjectStore)
        {
            throw new ScaleOutRequestException($"{target.Name} is on object storage, which cannot be an extent of a scale-out repository yet.");
        }

        var converting = target.Kind != RepositoryKind.ScaleOut;
        var scaleOutName = request.ScaleOutName?.Trim();
        if (converting && string.IsNullOrEmpty(scaleOutName))
        {
            throw new ScaleOutRequestException($"{target.Name} becomes the first extent of a new scale-out repository: give the scale-out repository a name.");
        }

        var name = request.Name.Trim();
        if (name.Length == 0 || await db.Repositories.AnyAsync(r => r.Name == name || (converting && r.Name == scaleOutName), cancellationToken).ConfigureAwait(false) || name == scaleOutName)
        {
            throw new ScaleOutRequestException($"The names must be new and different: a repository named '{(await db.Repositories.AnyAsync(r => r.Name == name, cancellationToken).ConfigureAwait(false) ? name : scaleOutName)}' exists already.", StatusCodes.Status409Conflict);
        }

        if (request.PackSizeMiB is < 16 or > 512)
        {
            throw new ScaleOutRequestException("The pack size must be between 16 and 512 MiB.");
        }

        var extents = converting ? [target] : await db.Repositories.Where(r => r.ScaleOutId == target.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (await db.Sessions.AnyAsync(s => s.Kind == SessionKind.RepositoryMove && (s.State == SessionState.Queued || s.State == SessionState.Running || s.State == SessionState.Stopping), cancellationToken).ConfigureAwait(false))
        {
            throw new ScaleOutRequestException("A move between extents is running; add the extent when it has finished.", StatusCodes.Status409Conflict);
        }

        if (converting)
        {
            var jobIds = await db.Jobs.Where(j => j.RepositoryId == target.Id).Select(j => j.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
            if (await db.Sessions.AnyAsync(s => s.JobId != null && jobIds.Contains(s.JobId.Value) && s.Kind == SessionKind.Backup && (s.State == SessionState.Queued || s.State == SessionState.Running || s.State == SessionState.Stopping), cancellationToken).ConfigureAwait(false))
            {
                throw new ScaleOutRequestException($"Backups to {target.Name} are running or queued; convert it when they have finished.", StatusCodes.Status409Conflict);
            }
        }

        // On this server, or on a backup proxy (spec 2026-11-24-1246): a path of that machine, created or found there by its agent.
        var proxyId = request.HostProxyId;
        var path = proxyId is null ? Path.GetFullPath(request.Path.Trim()) : request.Path.Trim();
        if (proxyId is { } onProxy)
        {
            if (!(path.StartsWith('/') || (path.Length > 2 && path[1] == ':' && path[2] is '\\' or '/')))
            {
                throw new ScaleOutRequestException($"'{path}' is no absolute path on the proxy (/srv/backups/extent1, or R:\\extent1).");
            }

            var held = await db.Repositories.Where(r => r.HostProxyId == onProxy).Select(r => new { r.Name, r.Path }).ToListAsync(cancellationToken).ConfigureAwait(false);
            if (held.FirstOrDefault(r => ExtentSpace.ProxyPathsOverlap(r.Path, path)) is { } clashOnProxy)
            {
                throw new ScaleOutRequestException($"{path} is or overlaps the directory of repository {clashOnProxy.Name} ({clashOnProxy.Path}) on that proxy.", StatusCodes.Status409Conflict);
            }
        }
        else
        {
            var all = await db.Repositories.Where(r => r.Kind == RepositoryKind.LocalDirectory && r.HostProxyId == null).Select(r => new { r.Name, r.Path }).ToListAsync(cancellationToken).ConfigureAwait(false);
            if (all.FirstOrDefault(r => SamePathOrNested(r.Path, path)) is { } clash)
            {
                throw new ScaleOutRequestException($"{path} is or overlaps the directory of repository {clash.Name} ({clash.Path}).", StatusCodes.Status409Conflict);
            }
        }

        if (!options.Value.AllowSameVolume)
        {
            if (proxyId is null)
            {
                Directory.CreateDirectory(path);
            }

            var volume = volumes.VolumeOf(proxyId, path);
            if (volume is not null && extents.FirstOrDefault(e => volumes.VolumeOf(e.HostProxyId, e.Path) == volume) is { } same)
            {
                throw new ScaleOutRequestException(
                    $"{path} is on the same volume ({volume}) as extent {same.Name} ({same.Path}); extents must be on different volumes, or their free space counts twice.");
            }
        }

        var chunkSize = target.ChunkSize;
        var compression = target.CompressionLevel;

        // Encrypted (spec 2026-12-09-2316): every extent with the scale-out repository's key, each with a master key of its own.
        ExtentKey? key = null;
        if (target.EncryptionKeyId is { } keyId)
        {
            var fingerprint = await db.TapeKeys.Where(k => k.Id == keyId).Select(k => k.Fingerprint).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (fingerprint is null || keys is null)
            {
                throw new ScaleOutRequestException($"The key of {target.Name} is not in the key list; add it under Settings → Keys first.", StatusCodes.Status409Conflict);
            }

            key = new ExtentKey(keyId, fingerprint, keys);
        }

        var what = converting ? target.Name : $"scale-out repository {target.Name}";
        var directory = proxyId is { } holder
            ? await OnProxyAsync(holder, path, chunkSize, compression, request.PackSizeMiB, key, what, cancellationToken).ConfigureAwait(false)
            : await OnServerAsync(path, chunkSize, compression, request.PackSizeMiB, key, what, cancellationToken).ConfigureAwait(false);
        var existing = directory.Existing;
        BackupRepositoryEntity extent;
        BackupRepositoryEntity scaleOut;
        var kept = false;
        try
        {
            if (directory.ChunkSize != chunkSize)
            {
                throw new ScaleOutRequestException(
                    $"{path} holds a repository with chunks of {directory.ChunkSize / 1024} KiB; the extents of {(converting ? target.Name : target.Name)} use {chunkSize / 1024} KiB. Restore points move between extents only with equal chunk sizes.");
            }

            if (await db.Repositories.AnyAsync(r => r.RepositoryUuid == directory.RepositoryUuid, cancellationToken).ConfigureAwait(false))
            {
                throw new ScaleOutRequestException($"The repository in {path} is registered already.", StatusCodes.Status409Conflict);
            }

            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            if (converting)
            {
                scaleOut = new BackupRepositoryEntity
                {
                    Name = scaleOutName!,
                    Kind = RepositoryKind.ScaleOut,
                    Path = string.Empty,
                    ChunkSize = chunkSize,
                    CompressionLevel = compression,
                    MaxConcurrentTasks = target.MaxConcurrentTasks,
                    ScaleOutSettings = new ScaleOutSettings(),
                    EncryptionKeyId = target.EncryptionKeyId,
                    EncryptionFingerprint = target.EncryptionFingerprint,
                };
                scaleOut.RepositoryUuid = scaleOut.Id;
                db.Repositories.Add(scaleOut);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

                // The repository keeps its name (and its metric history) as the first extent; its jobs write to the scale-out.
                target.ScaleOutId = scaleOut.Id;
                target.ExtentState = ExtentState.Active;
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await db.Jobs.Where(j => j.RepositoryId == target.Id).ExecuteUpdateAsync(u => u.SetProperty(j => j.RepositoryId, scaleOut.Id), cancellationToken).ConfigureAwait(false);

                // Every existing chain stays where it is.
                var now = time.GetUtcNow();
                var chains = await db.RestorePoints.Where(r => r.RepositoryId == target.Id && r.JobId != null)
                    .Select(r => new { JobId = r.JobId!.Value, r.VmNativeId })
                    .Union(db.SqlBackups.Where(b => b.RepositoryId == target.Id && b.JobId != null).Select(b => new { JobId = b.JobId!.Value, b.VmNativeId }))
                    .Distinct().ToListAsync(cancellationToken).ConfigureAwait(false);
                var jobs = await db.Jobs.Select(j => j.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
                foreach (var chain in chains.Where(c => jobs.Contains(c.JobId)))
                {
                    db.ChainPlacements.Add(new ChainPlacementEntity
                    {
                        ScaleOutId = scaleOut.Id, JobId = chain.JobId, ObjectNativeId = chain.VmNativeId, ExtentId = target.Id, PlacedUtc = now, Reason = "adopted",
                    });
                }
            }
            else
            {
                scaleOut = target;
            }

            extent = new BackupRepositoryEntity
            {
                Id = directory.Id,
                Name = name,
                Path = directory.Location,
                HostProxyId = proxyId,
                RepositoryUuid = directory.RepositoryUuid,
                ChunkSize = directory.ChunkSize,
                CompressionLevel = directory.CompressionLevel,
                MaxConcurrentTasks = target.MaxConcurrentTasks,
                TotalBytes = directory.TotalBytes,
                FreeBytes = directory.FreeBytes,
                ScaleOutId = scaleOut.Id,
                ExtentState = ExtentState.Active,
                EncryptionKeyId = key?.Id,
                EncryptionFingerprint = key?.Fingerprint,
            };
            db.Repositories.Add(extent);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            kept = true;
        }
        finally
        {
            await directory.Release(kept).ConfigureAwait(false);
        }

        return (scaleOut, extent, existing);
    }

    /// <summary>
    /// A new extent's repository as found or created: its ids and properties; <see cref="Release"/> lets go of what was opened
    /// for the check (on a proxy, a refused one is closed there again; a kept one stays open for the server).
    /// </summary>
    private sealed record ExtentDirectory(
        Guid Id, Guid RepositoryUuid, string Location, int ChunkSize, int CompressionLevel, long TotalBytes, long FreeBytes, bool Existing, Func<bool, ValueTask> Release);

    /// <summary>The key of an encrypted scale-out repository, from which each extent derives its own.</summary>
    private sealed record ExtentKey(Guid Id, string Fingerprint, RepositoryKeys Keys);

    /// <summary>Why an extent's encryption does not fit the scale-out repository's (null: it fits).</summary>
    private static string? Misfit(string where, string? found, ExtentKey? key, string what) => (found, key) switch
    {
        (null, null) => null,
        ({ } fingerprint, null) => $"{where} holds a repository encrypted with key {fingerprint}; the extents of {what} are not encrypted, and extents do not mix.",
        (null, { } wanted) => $"{where} holds a repository without encryption; the extents of {what} are encrypted with key {wanted.Fingerprint}, and extents do not mix.",
        ({ } fingerprint, { } wanted) when !string.Equals(fingerprint, wanted.Fingerprint, StringComparison.Ordinal) =>
            $"{where} holds a repository encrypted with key {fingerprint}; the extents of {what} use key {wanted.Fingerprint}.",
        _ => null,
    };

    private async Task<ExtentDirectory> OnServerAsync(
        string path, int chunkSize, int compression, int packSizeMiB, ExtentKey? key, string what, CancellationToken cancellationToken)
    {
        var existing = File.Exists(Path.Combine(path, LocalDirectoryRepository.DescriptorFileName));
        LocalDirectoryRepository directory;
        try
        {
            if (existing)
            {
                var descriptor = await LocalDirectoryRepository.ReadDescriptorAsync(path, cancellationToken).ConfigureAwait(false);
                if (Misfit(path, descriptor.Encryption?.Fingerprint, key, what) is { } misfit)
                {
                    throw new ScaleOutRequestException(misfit, StatusCodes.Status409Conflict);
                }

                var found = key is null ? default : await key.Keys.SetupAsync(key.Id, descriptor.RepositoryId, cancellationToken).ConfigureAwait(false);
                try
                {
                    directory = await LocalDirectoryRepository.OpenAsync(path, cancellationToken, time, found.Setup?.Key).ConfigureAwait(false);
                }
                finally
                {
                    found.Setup?.Key.Dispose();
                }
            }
            else
            {
                var setup = key is null ? null : (await key.Keys.SetupAsync(key.Id, Guid.CreateVersion7(), cancellationToken).ConfigureAwait(false)).Setup;
                try
                {
                    directory = await LocalDirectoryRepository.CreateAsync(path, cancellationToken, chunkSize, compression, time, packSizeMiB * 1024L * 1024, setup).ConfigureAwait(false);
                }
                finally
                {
                    setup?.Key.Dispose();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException or KeyNotFoundException)
        {
            throw new ScaleOutRequestException($"The directory {path} cannot be used: {ex.Message}");
        }

        var stats = directory.GetStorageStats();
        return new ExtentDirectory(
            Guid.CreateVersion7(), directory.Info.RepositoryId, path, directory.Info.ChunkSize, directory.Info.CompressionLevel, stats.TotalBytes, stats.FreeBytes, existing,
            _ => directory.DisposeAsync());
    }

    private async Task<ExtentDirectory> OnProxyAsync(
        Guid proxyId, string path, int chunkSize, int compression, int packSizeMiB, ExtentKey? key, string what, CancellationToken cancellationToken)
    {
        var agents = proxies ?? throw new ScaleOutRequestException("This server has no backup proxies.");
        Storage.Remote.RepositoryCaller caller;
        try
        {
            caller = await agents.EnsureRepositoryConnectionAsync(proxyId, cancellationToken).ConfigureAwait(false);
        }
        catch (Proxies.ProxyRequestException ex)
        {
            throw new ScaleOutRequestException(ex.Message, ex.StatusCode);
        }

        if (key is not null && agents.Connected().FirstOrDefault(p => p.Id == proxyId) is { } connected
            && !connected.Capabilities.Contains(Core.Proxies.ProxyCapabilities.RepositoryEncryption, StringComparer.Ordinal))
        {
            throw new ScaleOutRequestException($"The agent of proxy {connected.Name} cannot hold encrypted repositories yet; it can after its next update.");
        }

        var id = Guid.CreateVersion7();
        var args = new Storage.Remote.CreateArgs(id, path, chunkSize, compression, packSizeMiB * 1024L * 1024);
        Storage.Remote.OpenedRepository opened;
        try
        {
            var encryption = key is null ? null : await key.Keys.ArgsAsync(key.Id, Guid.CreateVersion7(), cancellationToken).ConfigureAwait(false);
            try
            {
                opened = await caller.CallAsync<Storage.Remote.OpenedRepository>(Storage.Remote.RepoOp.Create, args with { Encryption = encryption }, cancellationToken).ConfigureAwait(false);
            }
            catch (RepositoryKeyRequiredException ex)
            {
                // An encrypted repository found there: with the scale-out repository's key only.
                if (Misfit($"{path} on the proxy", ex.Encryption.Fingerprint, key, what) is { } misfit)
                {
                    throw new ScaleOutRequestException(misfit, StatusCodes.Status409Conflict);
                }

                opened = await caller.CallAsync<Storage.Remote.OpenedRepository>(
                    Storage.Remote.RepoOp.Create, args with { Encryption = await key!.Keys.ArgsAsync(key.Id, ex.RepositoryId, cancellationToken).ConfigureAwait(false) },
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException or KeyNotFoundException)
        {
            throw new ScaleOutRequestException($"The directory {path} on the proxy cannot be used: {ex.Message}");
        }

        // A plain repository found there with a key asked for, or an agent that ignored the key.
        if (Misfit($"{path} on the proxy", opened.EncryptionFingerprint, key, what) is { } other)
        {
            await caller.CallAsync(Storage.Remote.RepoOp.Close, new Storage.Remote.RepoArgs(id), CancellationToken.None).ConfigureAwait(false);
            throw new ScaleOutRequestException(other, StatusCodes.Status409Conflict);
        }

        return new ExtentDirectory(
            id, opened.RepositoryUuid, opened.Location, opened.ChunkSize, opened.CompressionLevel, opened.TotalBytes, opened.FreeBytes, opened.Imported,
            async kept =>
            {
                if (!kept)
                {
                    await caller.CallAsync(Storage.Remote.RepoOp.Close, new Storage.Remote.RepoArgs(id), CancellationToken.None).ConfigureAwait(false);
                }
            });
    }

    /// <summary>
    /// Seals or unseals an extent and switches its maintenance. Maintenance on refuses new reads and writes at once and
    /// closes the extent when it is idle; the result says what it still waits for (null: closed).
    /// </summary>
    public async Task<string?> SetExtentStateAsync(Guid extentId, ExtentStateDto request, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var extent = await db.Repositories.FirstOrDefaultAsync(r => r.Id == extentId, cancellationToken).ConfigureAwait(false)
            ?? throw new ScaleOutRequestException($"Repository {extentId} does not exist.", StatusCodes.Status404NotFound);
        if (extent.ScaleOutId is not { } scaleOutId)
        {
            throw new ScaleOutRequestException($"{extent.Name} is not an extent of a scale-out repository.");
        }

        var scaleOutName = await db.Repositories.Where(r => r.Id == scaleOutId).Select(r => r.Name).FirstAsync(cancellationToken).ConfigureAwait(false);
        if (request.Sealed is { } seal)
        {
            if (!seal && extent.ExtentState == ExtentState.Evacuating)
            {
                throw new ScaleOutRequestException($"{extent.Name} is being evacuated; cancel the evacuation first (it stays sealed).", StatusCodes.Status409Conflict);
            }

            if (seal && extent.ExtentState == ExtentState.Active
                && !await db.Repositories.AnyAsync(r => r.ScaleOutId == scaleOutId && r.Id != extentId && r.ExtentState == ExtentState.Active && !r.Maintenance, cancellationToken).ConfigureAwait(false))
            {
                throw new ScaleOutRequestException($"{extent.Name} is the only active extent of {scaleOutName}; new chains would have nowhere to go. Add an extent first.", StatusCodes.Status409Conflict);
            }

            if (extent.ExtentState != ExtentState.Evacuating)
            {
                extent.ExtentState = seal ? ExtentState.Sealed : ExtentState.Active;
            }
        }

        string? waiting = null;
        if (request.Maintenance is { } maintenance)
        {
            if (maintenance && !extent.Maintenance)
            {
                extent.Maintenance = true;
                extent.MaintenanceSinceUtc = time.GetUtcNow();
            }
            else if (!maintenance && extent.Maintenance)
            {
                extent.Maintenance = false;
                extent.MaintenanceSinceUtc = null;
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        if (request.Maintenance == true)
        {
            var busy = await repositories.CloseForMaintenanceAsync(extent.Id, RepositoryManager.MaintenanceReason(extent, scaleOutName), options.Value.MaintenanceWait, cancellationToken).ConfigureAwait(false);
            waiting = busy is { } activity ? $"Entering maintenance: {extent.Name} closes once nothing uses it any more (now: {activity})." : null;
        }
        else if (request.Maintenance == false)
        {
            repositories.Reopen(extent.Id);
        }

        return waiting;
    }

    /// <summary>Whether <paramref name="a"/> and <paramref name="b"/> are the same directory or one inside the other.</summary>
    private static bool SamePathOrNested(string a, string b)
    {
        if (string.IsNullOrEmpty(a))
        {
            return false;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var x = Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)) + Path.DirectorySeparatorChar;
        var y = Path.TrimEndingDirectorySeparator(b) + Path.DirectorySeparatorChar;
        return x.StartsWith(y, comparison) || y.StartsWith(x, comparison);
    }
}
