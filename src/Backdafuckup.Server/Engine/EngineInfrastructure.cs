using System.Collections.Concurrent;
using System.Net;
using System.Threading.Channels;
using Backdafuckup.Contracts;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;
using Backdafuckup.Core.Repository;
using Backdafuckup.Server.Data;
using Backdafuckup.Storage;
using Backdafuckup.Xen;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Engine;

public sealed class EngineOptions
{
    public int MaxConcurrentBackupSessions { get; set; } = 1;

    /// <summary>
    /// Backup sessions of computer jobs at once, beside those of VM jobs: they wait for computers that are off and read
    /// little on the server, so they must not hold back the VM jobs (or the VM jobs them).
    /// </summary>
    public int MaxConcurrentComputerBackupSessions { get; set; } = 2;

    public int MaxConcurrentRestoreSessions { get; set; } = 2;

    /// <summary>File-level restores at the same time (each holds a share or guest connection and a reader thread).</summary>
    public int MaxConcurrentFileRestoreSessions { get; set; } = 2;

    public TimeSpan SchedulerInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Backup copy job runs at the same time (they run beside backups and maintenance).</summary>
    public int MaxConcurrentCopySessions { get; set; } = 2;

    /// <summary>An immediate copy job starts at most this often: a burst of backups (SQL Server logs) becomes one run.</summary>
    public TimeSpan CopyMinInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Copy jobs with work left (a target was offline, a run failed) are started again after this long.</summary>
    public TimeSpan CopyCatchUpInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Automatic garbage collection of a repository waits this long for interrupted copies into it to continue: what
    /// arrived of them is referenced by no restore point yet, and collecting it would mean sending it again.
    /// </summary>
    public TimeSpan CopyResumeHold { get; set; } = TimeSpan.FromDays(3);

    public TimeSpan MisfireGrace { get; set; } = TimeSpan.FromHours(1);

    public int SessionHistoryDays { get; set; } = 180;

    /// <summary>How often running sessions' data paths are updated (spec 2026-11-27-1346).</summary>
    public TimeSpan DataPathTick { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Pack files: GC repacks a pack once at least this share of its bytes is no longer referenced.</summary>
    public int RepackUnusedPercent { get; set; } = 20;

    /// <summary>Pack files: GC copies at most this many still referenced bytes out of packs per run.</summary>
    public long RepackMaxBytesPerRun { get; set; } = 256L * 1024 * 1024 * 1024;

    /// <summary>Converting a repository to pack files: how long one maintenance run packs loose chunks before it pauses.</summary>
    public TimeSpan PackLooseMaxDuration { get; set; } = TimeSpan.FromHours(4);

    /// <summary>
    /// Lab spike only: freeze the guest with VSS around a snapshot with memory too. Off by default: a VM backed up with
    /// memory gets no guest processing, the checkpoint pauses the whole VM instead.
    /// </summary>
    public bool CheckpointWithVss { get; set; }

    /// <summary>Identifies this server process; sessions owned by another instance are stale after a restart.</summary>
    public string ServerInstanceId { get; } = Guid.NewGuid().ToString("N");
}

/// <summary>Pushes live updates to clients (implemented with SignalR by the API layer).</summary>
public interface ILiveNotifier
{
    Task SessionUpdatedAsync(SessionSummaryDto session);

    Task TaskUpdatedAsync(SessionTaskDto task);

    Task LogEntryUpsertedAsync(LogEntryDto entry);

    Task DataPathUpdatedAsync(Guid sessionId, DataPathDto path);
}

public sealed class NullLiveNotifier : ILiveNotifier
{
    public Task SessionUpdatedAsync(SessionSummaryDto session) => Task.CompletedTask;

    public Task TaskUpdatedAsync(SessionTaskDto task) => Task.CompletedTask;

    public Task LogEntryUpsertedAsync(LogEntryDto entry) => Task.CompletedTask;

    public Task DataPathUpdatedAsync(Guid sessionId, DataPathDto path) => Task.CompletedTask;
}

public static class DtoMapping
{
    public static SessionSummaryDto ToDto(this SessionEntity s) => new(
        s.Id, s.Kind.ToString(), s.Name, s.State.ToString(), s.TriggeredBy, s.RunMode.ToString(), s.JobId,
        s.CreatedUtc, s.StartedUtc, s.EndedUtc, s.Progress, s.ReadBytes, s.TransferredBytes, s.Summary, s.Metrics, s.ObjectKind, DataPathSummary.Of(s.DataPath));

    public static SessionTaskDto ToDto(this SessionTaskEntity t) => new(
        t.Id, t.SessionId, t.ObjectNativeId, t.ObjectName, t.State.ToString(), t.Attempt, t.Progress, t.ReadBytes,
        t.TransferredBytes, t.StartedUtc, t.EndedUtc, t.RestorePointId, t.Error, t.Metrics);

    public static LogEntryDto ToDto(this SessionLogEntry e) => new(e.Id, e.SessionId, e.TaskId, e.TimestampUtc, e.Severity.ToString(), e.Message, e.Key);
}

/// <summary>Opens hypervisor sessions for stored connections (decrypts credentials, applies certificate pins).</summary>
public sealed class ConnectionManager(IEnumerable<IHypervisorProvider> providers, IDbContextFactory<AppDbContext> dbFactory, CredentialProtector protector, Clusters.ClusterAgents agents)
{
    public IHypervisorProvider Provider(HypervisorKind kind) =>
        providers.FirstOrDefault(p => p.Kind == kind) ?? throw new NotSupportedException($"No provider for {kind}.");

    public ConnectionSettings BuildSettings(HypervisorConnection connection) => new(
        connection.Id,
        connection.Kind,
        connection.CurrentMasterAddress ?? connection.Address,
        connection.Port,
        new NetworkCredential(connection.Credential.Username, protector.Unprotect(connection.Credential.ProtectedSecret)),
        connection.TrustMode,
        connection.Hosts.Select(h => new PinnedCertificate(h.Address, h.SpkiSha256, h.Sha256Thumbprint, h.CertificatePem)).ToList(),
        Options(connection, KindOptions(connection.Kind, connection.AllowInsecureNbd)));

    /// <summary>The options a connection of the kind starts from (the connection test gets the same).</summary>
    public static Dictionary<string, string> KindOptions(HypervisorKind kind, bool allowInsecureNbd) => kind switch
    {
        HypervisorKind.XenServer => new Dictionary<string, string> { [XenConnectionOptions.AllowInsecureNbd] = allowInsecureNbd ? "true" : "false" },
        _ => [],
    };

    /// <summary>The options every session of the connection gets, the platforms set by hand among them (Kubernetes).</summary>
    public static Dictionary<string, string> Options(HypervisorConnection connection, Dictionary<string, string> options)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(options);
        if (connection.PlatformOverride is { } platforms)
        {
            options[Backdafuckup.Kubernetes.KubernetesConnectionOptions.Platforms] = string.Join(',', platforms);
        }

        return options;
    }

    public async Task<IHypervisorSession> OpenAsync(Guid connectionId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var connection = await db.Connections.AsNoTracking().Include(c => c.Credential).Include(c => c.Hosts)
            .FirstOrDefaultAsync(c => c.Id == connectionId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Connection {connectionId} does not exist.");

        // The status columns are written with plain updates, without the connection's row version: several VMs of a job
        // open the same connection at the same time (e.g. automatic agent installations), and a version conflict on this
        // bookkeeping must not fail them.
        IHypervisorSession session;
        try
        {
            // A cluster behind its agent: the tunnel's local port, with the token and CA the agent sent.
            var settings = connection.Access == ConnectionAccess.Agent ? agents.Settings(connection) : BuildSettings(connection);
            session = await Provider(connection.Kind).OpenAsync(settings, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            try
            {
                await db.Connections.Where(c => c.Id == connectionId).ExecuteUpdateAsync(s => s
                    .SetProperty(c => c.Status, ConnectionStatus.Error)
                    .SetProperty(c => c.LastError, ex.Message), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception statusError) when (statusError is not OperationCanceledException)
            {
                // The connection error is what counts; the status is shown again at the next attempt.
            }

            throw;
        }

        try
        {
            // Through an agent the client talks to a local port; the cluster's API server is the agent's business.
            var master = connection.Access == ConnectionAccess.Agent ? connection.Address : session.Platform.MasterAddress;
            var now = DateTimeOffset.UtcNow;
            await db.Connections.Where(c => c.Id == connectionId).ExecuteUpdateAsync(s => s
                .SetProperty(c => c.Status, ConnectionStatus.Connected)
                .SetProperty(c => c.LastConnectedUtc, now)
                .SetProperty(c => c.LastError, (string?)null)
                .SetProperty(c => c.CurrentMasterAddress, master), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return session;
    }
}

/// <summary>Owns the open backup repositories (each repository directory is locked by this process).</summary>
public sealed class RepositoryManager(
    IDbContextFactory<AppDbContext> dbFactory,
    TimeProvider time,
    Microsoft.Extensions.Options.IOptions<EngineOptions> options,
    Microsoft.Extensions.Logging.ILogger<RepositoryManager> logger,
    Proxies.ProxyRepositoryChannels? proxyRepositories = null,
    Proxies.ProxyAgents? proxyAgents = null,
    ObjectStoreRepositories? objectStores = null,
    RepositoryKeys? keys = null) : IAsyncDisposable
{
    /// <summary>Why a repository at <paramref name="path"/> on the proxy cannot be used now, as its repository disks say; null: nothing known against it.</summary>
    public string? ProxyDiskProblem(Guid proxyId, string path) => proxyAgents?.RepositoryDiskProblem(proxyId, path);

    private readonly ConcurrentDictionary<Guid, Lazy<Task<IBackupRepository>>> _open = new();

    // Extents entering or in maintenance: new opens are refused with the reason, what is open is closed once idle.
    private readonly ConcurrentDictionary<Guid, string> _unavailable = new();

    // Repositories with S3 Object Lock that lost restore points outside this server (found when they were opened).
    private readonly ConcurrentDictionary<Guid, string> _alarms = new();

    /// <summary>
    /// Why a repository with S3 Object Lock needs attention: restore points the catalog knows are gone from its bucket
    /// (deleted outside this server). Null: nothing found.
    /// </summary>
    public string? Alarm(Guid repositoryId) => _alarms.GetValueOrDefault(repositoryId);

    public async Task<IBackupRepository> GetAsync(Guid repositoryId, CancellationToken cancellationToken)
    {
        if (_unavailable.TryGetValue(repositoryId, out var reason))
        {
            throw new RepositoryUnavailableException(reason);
        }

        var lazy = _open.GetOrAdd(repositoryId, id => new Lazy<Task<IBackupRepository>>(() => OpenAsync(id)));
        try
        {
            return await lazy.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _open.TryRemove(repositoryId, out _);
            throw;
        }
    }

    /// <summary>The repository if this process has it open already (never opens it).</summary>
    public IBackupRepository? TryGetOpen(Guid repositoryId) =>
        _open.TryGetValue(repositoryId, out var lazy) && lazy.IsValueCreated && lazy.Value.IsCompletedSuccessfully
            ? lazy.Value.Result
            : null;

    // The task slots of each repository (its "Max concurrent tasks"), shared by every session of this server.
    private readonly ConcurrentDictionary<Guid, TaskSlots> _slots = new();

    /// <summary>
    /// A task slot of the repository: at most its MaxConcurrentTasks disks (or volumes) are written into it at the same
    /// time, over all sessions. <paramref name="waiting"/> hears when none is free. Disposing the result frees the slot.
    /// </summary>
    public async Task<IDisposable> AcquireTaskSlotAsync(Guid repositoryId, Action<string>? waiting, CancellationToken cancellationToken)
    {
        int limit;
        string name;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = await db.Repositories.AsNoTracking().Where(r => r.Id == repositoryId).Select(r => new { r.Name, r.MaxConcurrentTasks })
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            (limit, name) = (Math.Max(1, row?.MaxConcurrentTasks ?? 4), row?.Name ?? repositoryId.ToString());
        }

        // A changed limit takes effect for new slots; the ones in use are freed into the old gate.
        var slots = _slots.AddOrUpdate(repositoryId, _ => new TaskSlots(limit), (_, current) => current.Limit == limit ? current : new TaskSlots(limit));
        if (!await slots.Gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            waiting?.Invoke($"waiting for a free task slot of repository {name}: all {limit} are in use (Max concurrent tasks)");
            await slots.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        return new SlotRelease(slots.Gate);
    }

    private sealed class TaskSlots(int limit)
    {
        public int Limit => limit;

        public SemaphoreSlim Gate { get; } = new(limit, limit);
    }

    private sealed class SlotRelease(SemaphoreSlim gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                gate.Release();
            }
        }
    }

    /// <summary>
    /// Refuses new opens of the repository with <paramref name="reason"/>, waits up to <paramref name="wait"/> until
    /// what is open is idle (no pins, writers or garbage collection), then closes it, which releases its directory.
    /// Returns null once closed, else what it is still waiting for (new opens stay refused; call again later).
    /// </summary>
    public async Task<RepositoryActivity?> CloseForMaintenanceAsync(Guid repositoryId, string reason, TimeSpan wait, CancellationToken cancellationToken)
    {
        _unavailable[repositoryId] = reason;
        var deadline = time.GetUtcNow() + wait;
        while (TryGetOpen(repositoryId) is IRepositoryTransfer open && !open.Activity.Idle)
        {
            if (time.GetUtcNow() >= deadline)
            {
                return open.Activity;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), time, cancellationToken).ConfigureAwait(false);
        }

        await CloseAsync(repositoryId).ConfigureAwait(false);
        return null;
    }

    /// <summary>Allows opening the repository again (maintenance switched off).</summary>
    public void Reopen(Guid repositoryId) => _unavailable.TryRemove(repositoryId, out _);

    public async Task CloseAsync(Guid repositoryId)
    {
        if (_open.TryRemove(repositoryId, out var lazy) && lazy.IsValueCreated)
        {
            await (await lazy.Value.ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Has the proxy that holds the repository close it (the repository is removed from the catalog); nothing when it is offline.</summary>
    public async Task CloseOnProxyAsync(Guid repositoryId, Guid proxyId, CancellationToken cancellationToken)
    {
        await CloseAsync(repositoryId).ConfigureAwait(false);
        if (proxyRepositories?.Caller(proxyId) is { } caller)
        {
            try
            {
                await caller.CallAsync(Backdafuckup.Storage.Remote.RepoOp.Close, new Backdafuckup.Storage.Remote.RepoArgs(repositoryId), cancellationToken).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                logger.LogWarning("Repository {Id}: its proxy did not close it: {Error}", repositoryId, ex.Message);
            }
        }
    }

    /// <summary>
    /// Rolls a repository on object storage with S3 Object Lock back to how its bucket was at <paramref name="to"/>
    /// (spec 2026-12-09-2316, P7), after objects were deleted or overwritten outside this server: closed here (and on its
    /// proxy, which runs the rollback where it reaches the bucket), its local cache dropped, so the next open rebuilds the
    /// index from the bucket and checks the catalog again. A preview changes nothing.
    /// </summary>
    public async Task<ObjectStoreRollbackResult> RollbackObjectStoreAsync(Guid repositoryId, DateTimeOffset to, bool preview, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var entity = await db.Repositories.FindAsync([repositoryId], cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Repository {repositoryId} does not exist.");
        if (entity is not { Kind: RepositoryKind.ObjectStore, ObjectStore: { ObjectLockMode: not null } settings })
        {
            throw new InvalidOperationException($"{entity.Name} ({entity.Path}) is not kept with S3 Object Lock; only such a repository can be rolled back.");
        }

        var stores = objectStores ?? throw new RepositoryUnavailableException($"{entity.Name} is on object storage, which this server does not open.");
        var credential = (entity.CredentialId is { } credentialId ? await db.Credentials.FindAsync([credentialId], cancellationToken).ConfigureAwait(false) : null)
            ?? throw new RepositoryUnavailableException($"{entity.Name} ({entity.Path}) has no access key; enter it under Repositories.");

        // On a proxy: the proxy reaches the bucket, so the rollback runs there.
        Backdafuckup.Storage.Remote.RepositoryCaller? caller = null;
        Backdafuckup.Storage.Remote.ObjectStoreArgs? args = null;
        if (entity.HostProxyId is { } proxyId)
        {
            var proxyName = await db.Proxies.Where(p => p.Id == proxyId).Select(p => p.Name).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) ?? proxyId.ToString();
            caller = proxyRepositories?.Caller(proxyId)
                ?? throw new RepositoryUnavailableException($"{entity.Name} is on proxy {proxyName}, which is not connected; the rollback runs there.");
            if (proxyAgents?.Connected().FirstOrDefault(p => p.Id == proxyId) is { } connected
                && !connected.Capabilities.Contains(Core.Proxies.ProxyCapabilities.RepositoryObjectLock, StringComparer.Ordinal))
            {
                throw new RepositoryUnavailableException($"The agent of proxy {proxyName} cannot roll back repositories with S3 Object Lock yet. Update the agent.");
            }

            args = ObjectStoreRepositories.Args(settings, credential.Username, stores.Unprotect(credential), proxyId, proxyName);
        }

        if (!preview)
        {
            var busy = await CloseForMaintenanceAsync(
                repositoryId, $"{entity.Name} ({entity.Path}) is being rolled back to {to:yyyy-MM-dd HH:mm} UTC.", TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            if (busy is { } activity)
            {
                Reopen(repositoryId);
                throw new InvalidOperationException($"{entity.Name} ({entity.Path}) is in use ({activity}); roll it back when no job, restore or cleanup uses it.");
            }

            if (entity.HostProxyId is { } holder)
            {
                await CloseOnProxyAsync(repositoryId, holder, cancellationToken).ConfigureAwait(false);
            }
        }

        try
        {
            ObjectStoreRollbackResult result;
            if (caller is not null)
            {
                result = await caller.CallAsync<ObjectStoreRollbackResult>(
                    Backdafuckup.Storage.Remote.RepoOp.RollbackObjectStore, new Backdafuckup.Storage.Remote.RollbackArgs(repositoryId, args!, to, preview), cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await using var store = new Backdafuckup.Storage.S3.S3ObjectStore(ObjectStoreRepositories.Settings(settings, credential.Username, stores.Unprotect(credential)));
                result = await ObjectStoreRollback.RunAsync(store, to, preview, cancellationToken, time).ConfigureAwait(false);
                var cache = stores.CacheDirectory(repositoryId);
                if (!preview && Directory.Exists(cache))
                {
                    Directory.Delete(cache, recursive: true);
                }
            }

            if (!preview)
            {
                _alarms.TryRemove(repositoryId, out _);
                logger.LogWarning("Repository {Name} ({Path}): {Summary}", entity.Name, entity.Path, result.Summary);
            }

            return result;
        }
        finally
        {
            if (!preview)
            {
                Reopen(repositoryId);
            }
        }
    }

    /// <summary>Whether the proxy that holds repositories has its repository connection up.</summary>
    public bool ProxyConnected(Guid proxyId) => proxyRepositories?.Caller(proxyId) is not null;

    public async ValueTask DisposeAsync()
    {
        foreach (var id in _open.Keys.ToArray())
        {
            try
            {
                await CloseAsync(id).ConfigureAwait(false);
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>Referenced bytes garbage collection copies out of packs per run on object storage (each is a download and an upload).</summary>
    public const long ObjectStoreRepackMaxBytesPerRun = 64L << 30;

    private async Task<IBackupRepository> OpenAsync(Guid repositoryId)
    {
        await using var db = await dbFactory.CreateDbContextAsync().ConfigureAwait(false);
        var entity = await db.Repositories.FindAsync(repositoryId).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Repository {repositoryId} does not exist.");
        if (entity.Kind == RepositoryKind.ScaleOut)
        {
            throw new InvalidOperationException($"{entity.Name} is a scale-out repository: its data is on its extents, which are opened one by one.");
        }

        // An extent in maintenance is not opened, on this server or on a proxy.
        if (entity.Maintenance)
        {
            var scaleOut = entity.ScaleOutId is { } scaleOutId ? await db.Repositories.Where(r => r.Id == scaleOutId).Select(r => r.Name).FirstOrDefaultAsync().ConfigureAwait(false) : null;
            throw new RepositoryUnavailableException(MaintenanceReason(entity, scaleOut));
        }

        // Encrypted (spec 2026-12-09-2316): its key from the key list, derived for it. A repository the catalog does not
        // know as encrypted (imported before its key was added) asks for its key, which is then looked up by fingerprint.
        var what = entity.HostProxyId is null ? $"{entity.Name} ({entity.Path})" : $"{entity.Name} ({entity.Path} on a proxy)";
        Backdafuckup.Storage.Remote.RepositoryKeyArgs? encryption = null;
        if (entity.EncryptionKeyId is { } keyId)
        {
            if (keys is null)
            {
                throw new RepositoryUnavailableException($"{what} is encrypted, and this server has no key list.");
            }

            try
            {
                encryption = await keys.ArgsAsync(keyId, entity.RepositoryUuid, CancellationToken.None).ConfigureAwait(false);
            }
            catch (KeyNotFoundException ex)
            {
                throw new RepositoryUnavailableException($"{what} is encrypted with the key {entity.EncryptionFingerprint}: {ex.Message}");
            }
        }

        try
        {
            return await CheckLockedAsync(db, entity, await OpenWithAsync(db, entity, encryption).ConfigureAwait(false)).ConfigureAwait(false);
        }
        catch (RepositoryKeyRequiredException ex) when (encryption is null && keys is not null)
        {
            if (await keys.ByFingerprintAsync(ex.Encryption.Fingerprint, ex.RepositoryId, CancellationToken.None).ConfigureAwait(false) is not { } found)
            {
                throw new RepositoryUnavailableException(keys.Want(ex.Encryption, what));
            }

            entity.EncryptionKeyId = found.KeyId;
            entity.EncryptionFingerprint = ex.Encryption.Fingerprint;
            await db.SaveChangesAsync().ConfigureAwait(false);
            logger.LogInformation("Repository {Name} ({Path}) is encrypted with the key {Fingerprint}, found in the key list.", entity.Name, entity.Path, ex.Encryption.Fingerprint);
            return await CheckLockedAsync(db, entity, await OpenWithAsync(db, entity, found.Args).ConfigureAwait(false)).ConfigureAwait(false);
        }
        catch (RepositoryKeyRequiredException ex)
        {
            throw new RepositoryUnavailableException($"{what}: {ex.Message}");
        }
        catch (RepositoryKeyMismatchException ex)
        {
            throw new RepositoryUnavailableException($"{what}: {ex.Message}");
        }
        catch (RepositoryTamperedException ex)
        {
            // Its repo.json deleted or overwritten at the provider: the alarm, as for restore points gone from there.
            _alarms[entity.Id] = ex.Message;
            logger.LogError("Repository {Name}: {Alarm}", entity.Name, ex.Message);
            throw new RepositoryUnavailableException($"{what}: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// With S3 Object Lock nothing the catalog knows may be gone from the bucket: restore points that are were deleted
    /// outside this server (stolen keys, a script). They stay in the catalog, the repository raises the alarm, and their
    /// locked versions are there for a rollback of the bucket.
    /// </summary>
    private async Task<IBackupRepository> CheckLockedAsync(AppDbContext db, BackupRepositoryEntity entity, IBackupRepository repository)
    {
        _alarms.TryRemove(entity.Id, out _);
        if (entity.ObjectStore?.ObjectLockMode is null)
        {
            return repository;
        }

        var found = new HashSet<Guid>();
        await foreach (var info in repository.ListRestorePointsAsync(CancellationToken.None).ConfigureAwait(false))
        {
            found.Add(info.RestorePointId);
        }

        var known = await db.RestorePoints.AsNoTracking().Where(r => r.RepositoryId == entity.Id && r.State == RestorePointState.Available)
            .Select(r => new { r.Id, r.VmName, r.CreatedUtc }).ToListAsync().ConfigureAwait(false);
        var gone = known.Where(r => !found.Contains(r.Id)).OrderBy(r => r.CreatedUtc).ToList();
        if (gone.Count > 0)
        {
            var alarm = $"{gone.Count} restore point(s) the catalog knows are gone from {entity.Path} (the oldest: {gone[0].VmName} of {gone[0].CreatedUtc:yyyy-MM-dd HH:mm} UTC): " +
                        "they were deleted outside this server. S3 Object Lock keeps their locked versions: roll the repository back to a time before that " +
                        "(Repositories, the repository's menu, Roll back) instead of deleting them here; and change its access keys.";
            _alarms[entity.Id] = alarm;
            logger.LogError("Repository {Name}: {Alarm}", entity.Name, alarm);
        }

        return repository;
    }

    private async Task<IBackupRepository> OpenWithAsync(AppDbContext db, BackupRepositoryEntity entity, Backdafuckup.Storage.Remote.RepositoryKeyArgs? encryption)
    {
        // A repository on a backup proxy (spec 2026-11-24-1246): only its agent opens it; it is reached through the proxy.
        if (entity.HostProxyId is { } proxyId)
        {
            var proxyName = await db.Proxies.Where(p => p.Id == proxyId).Select(p => p.Name).FirstOrDefaultAsync().ConfigureAwait(false) ?? proxyId.ToString();
            var channels = proxyRepositories ?? throw new RepositoryUnavailableException($"{entity.Name} is on proxy {proxyName}, which this server cannot reach.");

            // On object storage that the proxy reaches itself: it gets the keys with the open request.
            Backdafuckup.Storage.Remote.ObjectStoreArgs? objectStoreArgs = null;
            if (entity is { Kind: RepositoryKind.ObjectStore, ObjectStore: { } objectStore })
            {
                var credential = entity.CredentialId is { } credentialId ? await db.Credentials.FindAsync(credentialId).ConfigureAwait(false) : null;
                if (credential is null || objectStores is null)
                {
                    throw new RepositoryUnavailableException($"{entity.Name} ({entity.Path}) has no access key; enter it under Repositories.");
                }

                objectStoreArgs = ObjectStoreRepositories.Args(objectStore, credential.Username, objectStores.Unprotect(credential), proxyId, proxyName);
            }

            if (encryption is not null && proxyAgents?.Connected().FirstOrDefault(p => p.Id == proxyId) is { } connected
                && !connected.Capabilities.Contains(Core.Proxies.ProxyCapabilities.RepositoryEncryption, StringComparer.Ordinal))
            {
                throw new RepositoryUnavailableException($"{entity.Name} ({entity.Path}) is encrypted; the agent of proxy {proxyName} cannot open encrypted repositories yet. Update the agent.");
            }

            if (entity.ObjectStore?.ObjectLockMode is not null && proxyAgents?.Connected().FirstOrDefault(p => p.Id == proxyId) is { } holder
                && !holder.Capabilities.Contains(Core.Proxies.ProxyCapabilities.RepositoryObjectLock, StringComparer.Ordinal))
            {
                throw new RepositoryUnavailableException($"{entity.Name} ({entity.Path}) is kept with S3 Object Lock; the agent of proxy {proxyName} cannot open such repositories yet. Update the agent.");
            }

            var remote = new Backdafuckup.Storage.Remote.RemoteRepository(
                entity.Id, entity.Path, entity.RepositoryUuid, () => channels.Caller(proxyId), $"proxy {proxyName}", options.Value.RepackUnusedPercent,
                entity.Kind == RepositoryKind.ObjectStore ? Math.Min(options.Value.RepackMaxBytesPerRun, ObjectStoreRepackMaxBytesPerRun) : options.Value.RepackMaxBytesPerRun,
                proxyId, objectStoreArgs, encryption);
            try
            {
                await remote.EnsureOpenAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or KeyNotFoundException
                && ex is not (RepositoryKeyRequiredException or RepositoryKeyMismatchException or RepositoryTamperedException))
            {
                throw new RepositoryUnavailableException($"{entity.Name} on proxy {proxyName} ({entity.Path}) cannot be reached: {ex.Message}");
            }

            foreach (var line in remote.OpenReport)
            {
                logger.LogWarning("Repository {Name} ({Path} on proxy {Proxy}): {Report}", entity.Name, entity.Path, proxyName, line);
            }

            return remote;
        }

        LocalDirectoryRepository repository;
        if (entity.Kind == RepositoryKind.ObjectStore)
        {
            // On S3-compatible object storage (spec 2026-11-27-0924): its lease taken, its local cache brought up to date.
            var stores = objectStores ?? throw new RepositoryUnavailableException($"{entity.Name} is on object storage, which this server does not open.");
            var credential = entity.CredentialId is { } credentialId ? await db.Credentials.FindAsync(credentialId).ConfigureAwait(false) : null;
            if (credential is null)
            {
                throw new RepositoryUnavailableException($"{entity.Name} ({entity.Path}) has no access key; enter it under Repositories.");
            }

            try
            {
                using var key = encryption?.ToKey();
                repository = await stores.OpenAsync(entity, credential, CancellationToken.None, key: key).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or NotSupportedException or System.Security.Cryptography.CryptographicException
                && ex is not (RepositoryKeyRequiredException or RepositoryKeyMismatchException or RepositoryTamperedException))
            {
                throw new RepositoryUnavailableException($"{entity.Name} ({entity.Path}) cannot be opened: {ex.Message}");
            }
        }
        else
        {
            using var key = encryption?.ToKey();
            repository = await LocalDirectoryRepository.OpenAsync(entity.Path, CancellationToken.None, time, key).ConfigureAwait(false);
        }

        if (repository.Info.RepositoryId != entity.RepositoryUuid)
        {
            await repository.DisposeAsync().ConfigureAwait(false);
            throw new InvalidOperationException($"The directory {entity.Path} contains a different repository ({repository.Info.RepositoryId}).");
        }

        if (entity.Kind != RepositoryKind.ObjectStore)
        {
            repository.RepackUnusedPercent = options.Value.RepackUnusedPercent;
        }

        repository.RepackMaxBytesPerRun = entity.Kind == RepositoryKind.ObjectStore ? Math.Min(options.Value.RepackMaxBytesPerRun, ObjectStoreRepackMaxBytesPerRun) : options.Value.RepackMaxBytesPerRun;
        foreach (var line in repository.OpenReport)
        {
            logger.LogWarning("Repository {Name} ({Path}): {Report}", entity.Name, entity.Path, line);
        }

        return repository;
    }

    /// <summary>Why an extent in maintenance cannot be used, naming it, its path and its scale-out repository.</summary>
    public static string MaintenanceReason(BackupRepositoryEntity extent, string? scaleOutName) =>
        $"The extent {extent.Name} ({extent.Path}){(scaleOutName is null ? string.Empty : $" of {scaleOutName}")} is in maintenance" +
        (extent.MaintenanceSinceUtc is { } since ? $" since {since.ToLocalTime():g}" : string.Empty) +
        "; nothing is read or written there until maintenance is switched off.";
}

/// <summary>A repository (an extent) that cannot be used now: in maintenance or offline. The message names it and why.</summary>
public sealed class RepositoryUnavailableException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>Running sessions of this process and their cancellation sources (Stop button).</summary>
public sealed class RunningSessions
{
    private readonly ConcurrentDictionary<Guid, (SessionKind Kind, string? ObjectKind, CancellationTokenSource Cancel)> _running = new();

    public int Count(SessionKind kind) => _running.Values.Count(r => r.Kind == kind);

    /// <summary>Running sessions of the kind about this kind of object (backups of computers apart from those of VMs).</summary>
    public int Count(SessionKind kind, Func<string?, bool> objectKind) => _running.Values.Count(r => r.Kind == kind && objectKind(r.ObjectKind));

    public bool IsRunning(Guid sessionId) => _running.ContainsKey(sessionId);

    public CancellationTokenSource Register(Guid sessionId, SessionKind kind, CancellationToken stopping, string? objectKind = null)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        _running[sessionId] = (kind, objectKind, cts);
        return cts;
    }

    public void Unregister(Guid sessionId)
    {
        if (_running.TryRemove(sessionId, out var entry))
        {
            entry.Cancel.Dispose();
        }
    }

    public bool RequestStop(Guid sessionId)
    {
        if (_running.TryGetValue(sessionId, out var entry))
        {
            entry.Cancel.Cancel();
            return true;
        }

        return false;
    }
}

/// <summary>
/// Session log pipeline: operation logs enqueue entries; a background writer persists them in batches
/// (entries with a key update the previous line with that key) and pushes them to live clients.
/// </summary>
public sealed class SessionEventWriter(IDbContextFactory<AppDbContext> dbFactory, ILiveNotifier notifier, TimeProvider time, ILogger<SessionEventWriter> logger) : BackgroundService
{
    private readonly Channel<SessionLogEntry> _entries = Channel.CreateUnbounded<SessionLogEntry>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _flushWaiters = new();

    public IOperationLog CreateLog(Guid sessionId, Guid? taskId, string? prefix = null) => new SessionOperationLog(this, sessionId, taskId, prefix);

    public void Write(Guid sessionId, Guid? taskId, LogSeverity severity, string message, string? key)
    {
        _entries.Writer.TryWrite(new SessionLogEntry
        {
            SessionId = sessionId,
            TaskId = taskId,
            Severity = severity,
            Message = message,
            Key = key,
            TimestampUtc = time.GetUtcNow(),
        });
    }

    /// <summary>Waits until everything written so far is persisted.</summary>
    public Task FlushAsync()
    {
        var marker = Guid.NewGuid();
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _flushWaiters[marker] = tcs;
        _entries.Writer.TryWrite(new SessionLogEntry { SessionId = marker, Message = "\0flush" });
        return tcs.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var batch = new List<SessionLogEntry>();
        while (await _entries.Reader.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
        {
            batch.Clear();
            while (batch.Count < 500 && _entries.Reader.TryRead(out var entry))
            {
                batch.Add(entry);
            }

            try
            {
                await PersistAsync(batch.Where(e => e.Message != "\0flush").ToList()).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or Npgsql.NpgsqlException)
            {
                logger.LogError(ex, "Writing {Count} session log entries failed.", batch.Count);
            }

            foreach (var marker in batch.Where(e => e.Message == "\0flush"))
            {
                if (_flushWaiters.TryRemove(marker.SessionId, out var tcs))
                {
                    tcs.TrySetResult();
                }
            }

            // A single-reader channel cannot count (Count throws NotSupportedException), but it can peek.
            if (stoppingToken.IsCancellationRequested && !_entries.Reader.TryPeek(out _))
            {
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), CancellationToken.None).ConfigureAwait(false);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _entries.Writer.TryComplete();
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task PersistAsync(List<SessionLogEntry> entries)
    {
        if (entries.Count == 0)
        {
            return;
        }

        // Collapse keyed entries inside the batch to their latest state.
        var collapsed = new List<SessionLogEntry>();
        var keyed = new Dictionary<(Guid, string), SessionLogEntry>();
        foreach (var entry in entries)
        {
            if (entry.Key is null)
            {
                collapsed.Add(entry);
            }
            else if (keyed.TryGetValue((entry.SessionId, entry.Key), out var existing))
            {
                existing.Message = entry.Message;
                existing.Severity = entry.Severity;
                existing.TimestampUtc = entry.TimestampUtc;
            }
            else
            {
                keyed[(entry.SessionId, entry.Key)] = entry;
                collapsed.Add(entry);
            }
        }

        await using var db = await dbFactory.CreateDbContextAsync().ConfigureAwait(false);
        var saved = new List<SessionLogEntry>();
        foreach (var entry in collapsed)
        {
            if (entry.Key is not null)
            {
                var previous = await db.SessionLog.FirstOrDefaultAsync(e => e.SessionId == entry.SessionId && e.Key == entry.Key).ConfigureAwait(false);
                if (previous is not null)
                {
                    previous.Message = entry.Message;
                    previous.Severity = entry.Severity;
                    previous.TimestampUtc = entry.TimestampUtc;
                    saved.Add(previous);
                    continue;
                }
            }

            db.SessionLog.Add(entry);
            saved.Add(entry);
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
        foreach (var entry in saved)
        {
            await notifier.LogEntryUpsertedAsync(entry.ToDto()).ConfigureAwait(false);
        }
    }

    private sealed class SessionOperationLog(SessionEventWriter writer, Guid sessionId, Guid? taskId, string? prefix) : IOperationLog
    {
        public void Write(LogSeverity severity, string message, string? key = null) =>
            writer.Write(sessionId, taskId, severity, prefix is null ? message : $"{prefix}: {message}", key is null ? null : $"{taskId}:{key}");
    }
}
