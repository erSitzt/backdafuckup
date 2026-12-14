using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Core.DataMover;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;
using Backdafuckup.Core.Proxies;
using Backdafuckup.Core.Repository;
using Backdafuckup.DataMover;
using Backdafuckup.Agent.Protocol;
using Backdafuckup.Server.Agents;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Sql;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Engine;

/// <summary>Runs a backup job session: every VM of the job (with retries), then retention.</summary>
public sealed class BackupSessionRunner(
    IDbContextFactory<AppDbContext> dbFactory,
    ConnectionManager connections,
    RepositoryManager repositories,
    SessionEventWriter events,
    SessionTracker tracker,
    SessionQueue queue,
    GuestProcessingService guestProcessing,
    Telemetry.BackupMetrics metrics,
    Microsoft.Extensions.Options.IOptions<EngineOptions> engineOptions,
    TimeProvider time,
    ILogger<BackupSessionRunner> logger,
    ScaleOut.RepositoryPlacement placement,
    ScaleOut.ChainLocks chainLocks,
    Arrays.ArraySnapshotService arraySnapshots,
    Arrays.ArrayGroupPlanner groupPlanner,
    Core.Proxies.IProxyPool proxies,
    DirectSourceMemory directSources,
    Proxies.ProxyMovers movers,
    DataPaths dataPaths,
    Microsoft.Extensions.Hosting.IHostApplicationLifetime? lifetime = null)
{
    public async Task<(SessionState State, string Summary)> RunAsync(SessionEntity session, CancellationToken cancellationToken)
    {
        var log = events.CreateLog(session.Id, null);
        BackupJob job;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            job = await db.Jobs.Include(j => j.Objects).Include(j => j.Repository).Include(j => j.Connection).AsNoTracking()
                .FirstOrDefaultAsync(j => j.Id == session.JobId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The job of this session no longer exists.");
        }

        var objects = job.Connection.Kind switch { HypervisorKind.Kubernetes => "namespace(s)", HypervisorKind.Computers => "computer(s)", _ => "VM(s)" };
        if (job.Objects.Count == 0)
        {
            log.Warning($"The job contains no {objects.Replace("(s)", "s", StringComparison.Ordinal)}.");
            return (SessionState.Warning, $"No {objects.Replace("(s)", "s", StringComparison.Ordinal)} in job.");
        }

        // A standalone repository, or a scale-out one whose extents each chain is placed on.
        var scope = await placement.ScopeAsync(job.RepositoryId, cancellationToken).ConfigureAwait(false);
        if (scope.IsScaleOut && scope.Extents.Count == 0)
        {
            throw new InvalidOperationException($"The scale-out repository {scope.Repository.Name} has no extents.");
        }

        if (!scope.IsScaleOut)
        {
            _ = await repositories.GetAsync(scope.Repository.Id, cancellationToken).ConfigureAwait(false); // fails early when it cannot be opened
        }

        await using var hypervisor = await connections.OpenAsync(job.ConnectionId, cancellationToken).ConfigureAwait(false);

        // A cluster's platforms, recognised at every run: they decide what is left out as made by them, and are recorded
        // with each restore point. The connection keeps them for the console.
        if (hypervisor is Backdafuckup.Kubernetes.IKubernetesPlatforms platforms)
        {
            var selection = await platforms.GetPlatformsAsync(cancellationToken).ConfigureAwait(false);
            log.Info(selection.Describe());
            var detected = selection.Detected.ToList();
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await db.Connections.Where(c => c.Id == job.ConnectionId).ExecuteUpdateAsync(u => u
                .SetProperty(c => c.DetectedPlatforms, detected)
                .SetProperty(c => c.ProductName, selection.Set.Display), cancellationToken).ConfigureAwait(false);
        }

        // Namespaces chosen by their labels: those that have them now, next to the ones chosen by name.
        var (members, selections) = await ExpandSelectorsAsync(job, hypervisor, cancellationToken).ConfigureAwait(false);
        log.Info($"Job started ({(session.RunMode == SessionRunMode.ActiveFull ? "active full" : "incremental")}), {members.Count} {objects}, repository {scope.Repository.Name}" +
            (scope.IsScaleOut ? $" (scale-out: {string.Join(", ", scope.Extents.Select(e => e.Name))})." : "."));
        foreach (var (selector, names, whole) in selections)
        {
            if (whole)
            {
                log.Info($"{selector}: {names.Count} namespace(s) ({string.Join(", ", names)}) and the cluster-scoped objects.");
            }
            else if (names.Count == 0)
            {
                log.Warning($"No namespace has the labels {selector} now.");
            }
            else
            {
                log.Info($"Namespaces with the labels {selector}: {string.Join(", ", names)}.");
            }
        }

        if (members.Count == 0)
        {
            return (SessionState.Warning, "No namespace has the labels of the job now.");
        }

        // A retry of some of the job's objects only.
        if (session.Parameters is { Length: > 0 } parameters && JsonSerializer.Deserialize<BackupRunParameters>(parameters) is { Objects.Count: > 0 } only)
        {
            var wanted = only.Objects.ToHashSet(StringComparer.Ordinal);
            members = [.. members.Where(m => wanted.Contains(m.NativeId))];
            if (members.Count == 0)
            {
                log.Warning($"None of the {objects} to retry is in the job any more.");
                return (SessionState.Warning, $"None of the {objects} to retry is in the job any more.");
            }

            log.Info($"Retry: only {string.Join(", ", members.Select(m => m.CachedName))} of the job.");
        }

        var tasks = new List<(BackupJobObject Vm, SessionTaskEntity Task)>();
        foreach (var vm in members)
        {
            tasks.Add((vm, await tracker.AddTaskAsync(session.Id, vm.NativeId, vm.CachedName, cancellationToken).ConfigureAwait(false)));
        }

        var outcomes = new Dictionary<Guid, SessionState>();
        var pending = tasks;
        for (var attempt = 0; attempt <= job.RetryCount && pending.Count > 0; attempt++)
        {
            if (attempt > 0)
            {
                log.Info($"Retrying {pending.Count} failed {objects} in {job.RetryDelayMinutes} minute(s) (attempt {attempt + 1}).");
                await Task.Delay(TimeSpan.FromMinutes(job.RetryDelayMinutes), time, cancellationToken).ConfigureAwait(false);
            }

            // The VMs start in the order of the job's list: a free slot goes to the highest waiting VM.
            var gate = new OrderedSlots(job.MaxParallelVms);

            // Backup from storage snapshots: the VMs on the same array volumes go together, one array snapshot per volume for all.
            var groups = job.FromStorageSnapshots && job.Connection.Kind != HypervisorKind.Kubernetes
                ? await groupPlanner.PlanAsync([.. pending.Select(p => p.Vm)], hypervisor, job.ConnectionId, job.MaxVmsPerArraySnapshot, cancellationToken).ConfigureAwait(false)
                : null;
            var turns = new Dictionary<Guid, GroupTurn>();
            if (groups is not null)
            {
                LogGroups(log, groups);
                GroupTurn? previous = null;
                foreach (var group in groups.Groups)
                {
                    turns[group.Id] = previous = new GroupTurn(group, previous);
                }
            }

            var results = await Task.WhenAll(pending.Select(async (item, position) =>
            {
                using VmPhases phases = groups?.GroupOf(item.Vm) is { } group
                    ? new GroupedVmPhases(turns[group.Id], gate, position, arraySnapshots, session.Id, attempt + 1)
                    : new WholeVmPhases(gate, position);
                var task = new VmBackupTask(dbFactory, events, tracker, guestProcessing, metrics, engineOptions.Value.CheckpointWithVss, time, logger, job, session, item.Vm, item.Task.Id, attempt + 1,
                    new ChainTargets(scope, placement, chainLocks, repositories), hypervisor, job.FromStorageSnapshots ? arraySnapshots : null,
                    Math.Max(1, Math.Min(job.MaxParallelVms, pending.Count)), pending.Count, phases, proxies, directSources, movers, dataPaths.Get(session.Id),
                    lifetime?.ApplicationStopping ?? default);
                return (item, State: await task.RunAsync(cancellationToken).ConfigureAwait(false));
            })).ConfigureAwait(false);

            foreach (var (item, outcome) in results)
            {
                outcomes[item.Task.Id] = outcome;
            }

            pending = results.Where(r => r.State == SessionState.Failed).Select(r => r.item).ToList();
            await tracker.RollUpAsync(session.Id, CancellationToken.None).ConfigureAwait(false);
        }

        if (!cancellationToken.IsCancellationRequested)
        {
            await ApplyRetentionAsync(job, scope, hypervisor, log, cancellationToken).ConfigureAwait(false);
        }

        var failed = outcomes.Values.Count(s => s == SessionState.Failed);
        var warnings = outcomes.Values.Count(s => s == SessionState.Warning);
        var stopped = outcomes.Values.Count(s => s == SessionState.Stopped);
        var succeeded = outcomes.Count - failed - warnings - stopped;
        var state = failed > 0 ? SessionState.Failed : warnings > 0 ? SessionState.Warning : SessionState.Succeeded;
        return (state, $"{succeeded} succeeded, {warnings} warning(s), {failed} failed{(stopped > 0 ? $", {stopped} stopped" : string.Empty)}.");
    }

    /// <summary>The run's groups for backup from storage snapshots, and the VMs read from their VM snapshots (with why).</summary>
    private static void LogGroups(IOperationLog log, Arrays.ArrayGroupPlan plan)
    {
        if (plan.Groups.Count > 0)
        {
            log.Info($"Backup from storage snapshots: {plan.Groups.Sum(g => g.Vms.Count)} VM(s) in {plan.Groups.Count} group(s); the VM snapshots of a group are taken together, " +
                     "then one array snapshot per volume serves the whole group.");
            for (var i = 0; i < plan.Groups.Count; i++)
            {
                log.Info($"Group {i + 1}: {plan.Groups[i].Describe()}.");
            }
        }

        foreach (var (vm, reason) in plan.Ungrouped)
        {
            log.Info($"{vm.CachedName}: read from its VM snapshot as usual ({reason}).");
        }
    }

    /// <summary>
    /// The job's members for this run: its VMs or namespaces by name, plus the namespaces whose labels match its label
    /// selectors now (each once); and per selector the namespaces it matched. A whole-cluster object stands for every
    /// namespace but its excludes, and the cluster-scoped objects (<see cref="KubernetesClusterScope.Member"/>, first).
    /// </summary>
    private static async Task<(List<BackupJobObject> Members, List<(string Selector, IReadOnlyList<string> Names, bool Whole)> Selections)> ExpandSelectorsAsync(
        BackupJob job, IHypervisorSession hypervisor, CancellationToken cancellationToken)
    {
        static bool Expands(string id) => KubernetesLabelSelector.IsJobObject(id) || KubernetesClusterScope.IsJobObject(id);
        var members = job.Objects.Where(o => !Expands(o.NativeId)).OrderBy(o => o.Order).ToList();
        var selections = new List<(string Selector, IReadOnlyList<string> Names, bool Whole)>();
        var selectors = job.Objects.Where(o => Expands(o.NativeId)).OrderBy(o => o.Order).ToList();
        if (selectors.Count == 0)
        {
            return (members, selections);
        }

        if (hypervisor is not Kubernetes.IKubernetesNamespaceSelector cluster)
        {
            throw new InvalidOperationException("Only namespaces of Kubernetes clusters are chosen by labels or as a whole cluster.");
        }

        var order = members.Count == 0 ? 0 : members.Max(m => m.Order) + 1;
        foreach (var selector in selectors)
        {
            string text;
            IReadOnlyList<string> names;
            if (KubernetesClusterScope.IsJobObject(selector.NativeId))
            {
                // Every namespace but the excluded ones; @platform: those the cluster's platforms make, as detected now.
                var excludes = KubernetesClusterScope.Excludes(selector.NativeId);
                var all = await cluster.SelectNamespacesAsync(string.Empty, cancellationToken).ConfigureAwait(false);
                text = KubernetesClusterScope.Describe(excludes);
                if (excludes.Contains(KubernetesClusterScope.PlatformToken))
                {
                    var platform = hypervisor is Backdafuckup.Kubernetes.IKubernetesPlatforms platforms
                        ? (await platforms.GetPlatformsAsync(cancellationToken).ConfigureAwait(false)).Set
                        : Backdafuckup.Kubernetes.KubernetesPlatformSet.Base;
                    var patterns = platform.NamespacePatterns;
                    var byPlatform = all
                        .Select(n => (Namespace: n, Profile: patterns.FirstOrDefault(p => KubernetesClusterScope.IsExcluded(n, [p.Pattern]) && n != "backdafuckup-system").Profile))
                        .Where(n => n.Profile is not null)
                        .GroupBy(n => n.Profile!)
                        .OrderBy(g => platform.Profiles.ToList().IndexOf(g.Key))
                        .Select(g => $"{g.Key.Name}: {string.Join(", ", g.Select(n => n.Namespace))}")
                        .ToList();
                    text += byPlatform.Count > 0 ? $" ({string.Join("; ", byPlatform)})" : " (none here)";
                    excludes = KubernetesClusterScope.Expand(excludes, patterns.Select(p => p.Pattern));
                }

                names = [.. all.Where(n => !KubernetesClusterScope.IsExcluded(n, excludes))];
                if (members.All(m => m.NativeId != KubernetesClusterScope.Member))
                {
                    members.Insert(0, new BackupJobObject
                    {
                        JobId = job.Id, NativeId = KubernetesClusterScope.Member, CachedName = "Cluster-scoped objects", Order = members.Count == 0 ? 0 : members.Min(m => m.Order) - 1,
                    });
                }
            }
            else
            {
                text = KubernetesLabelSelector.Of(selector.NativeId);
                names = await cluster.SelectNamespacesAsync(text, cancellationToken).ConfigureAwait(false);
            }

            selections.Add((text, names, KubernetesClusterScope.IsJobObject(selector.NativeId)));
            foreach (var name in names.Where(n => members.All(m => m.NativeId != n)))
            {
                members.Add(new BackupJobObject { JobId = job.Id, NativeId = name, CachedName = name, Order = order++ });
            }
        }

        return (members, selections);
    }

    /// <summary>
    /// Keeps the restore points of each VM the job's retention keeps (the newest N, plus weekly, monthly and yearly ones);
    /// deletes older ones and queues garbage collection.
    /// </summary>
    private async Task ApplyRetentionAsync(BackupJob job, ScaleOut.RepositoryScope scope, IHypervisorSession hypervisor, IOperationLog log, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var repositoryIds = scope.RepositoryIds.ToList();
        var points = await db.RestorePoints.Include(r => r.Disks)
            .Where(r => r.JobId == job.Id && repositoryIds.Contains(r.RepositoryId) && r.State == RestorePointState.Available)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var touched = await RestorePointRetention.ApplyAsync(
            db, repositories, points, p => p.VmNativeId, job.Retention(), ScheduleCalculator.FindZone(job.Schedule.TimeZoneId),
            (tokens, ct) => hypervisor.ReleaseChangeTokensAsync(tokens, log, ct), log, cancellationToken).ConfigureAwait(false);
        foreach (var repositoryId in touched)
        {
            var name = await db.Repositories.Where(r => r.Id == repositoryId).Select(r => r.Name).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) ?? job.Repository.Name;
            await queue.EnqueueMaintenanceAsync(repositoryId, name, "Retention", cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>Backs up one VM: snapshot, per-disk full or CBT-incremental read into the repository, commit.</summary>
internal sealed class VmBackupTask(
    IDbContextFactory<AppDbContext> dbFactory,
    SessionEventWriter events,
    SessionTracker tracker,
    GuestProcessingService guestProcessing,
    Telemetry.BackupMetrics metrics,
    bool checkpointWithVss,
    TimeProvider time,
    ILogger logger,
    BackupJob job,
    SessionEntity session,
    BackupJobObject vm,
    Guid taskId,
    int attempt,
    ChainTargets targets,
    IHypervisorSession hypervisor,
    ISnapshotLifecycleHook? arrayHook = null,
    int maxPeers = 1,
    int runVms = 0,
    VmPhases? phases = null,
    Core.Proxies.IProxyPool? proxies = null,
    DirectSourceMemory? directSources = null,
    Proxies.ProxyMovers? movers = null,
    DataPathRecorder? dataPath = null,
    CancellationToken serverStopping = default)
{
    /// <summary>The session's data path (spec 2026-11-27-1346): each disk's route is a flow, fed by its progress.</summary>
    private readonly DataPathRecorder _dataPath = dataPath ?? DataPathRecorder.None;

    /// <summary>What applies to this VM in its job: the job's settings with the VM's own on top.</summary>
    private readonly Contracts.EffectiveVmSettings _settings = job.SettingsFor(vm, checkpointWithVss);

    /// <summary>The flow of each disk being backed up, by disk key (under <see cref="_metricsLock"/>).</summary>
    private readonly Dictionary<string, DataFlow> _flows = new(StringComparer.Ordinal);

    /// <summary>Proxy to proxy (stage 5): the reading proxies connected to the repository's proxy for this VM's restore point.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, Lazy<Task<Proxies.ProxyMoverLease>>> _movers = new();

    /// <summary>When this VM may go on (its group's turn, a slot of the job); none: right away.</summary>
    private readonly VmPhases _phases = phases ?? new NoPhases();

    private readonly IOperationLog _log = events.CreateLog(session.Id, taskId, vm.CachedName);

    /// <summary>The disks are read from an array snapshot (backup from storage snapshots); null: from the VM snapshot.</summary>
    private ArrayReadLease? _arrayLease;

    // Set once the chain's extent is chosen (under the chain's lease).
    private IBackupRepository repository = null!;
    private Guid _repositoryId;
    private long _readBytes;
    private long _storedBytes;
    private long _totalBytes = 1;
    private DateTimeOffset? _transferStarted;
    private DateTimeOffset? _transferEnded;
    private DateTimeOffset _lastProgress = DateTimeOffset.MinValue;
    private readonly Lock _metricsLock = new();
    private readonly RateMeter _rate = new();
    private List<DiskMetricsDto> _diskMetrics = [];

    /// <summary>The pool label of this task's metrics: the connection's name.</summary>
    private string Pool => job.Connection.DisplayName;

    /// <summary>A namespace's disks are its volumes (PVCs).</summary>
    private string DiskNoun => job.Connection.Kind == HypervisorKind.Kubernetes ? "Volume" : "Disk";

    public async Task<SessionState> RunAsync(CancellationToken cancellationToken)
    {
        var state = await RunCoreAsync(cancellationToken).ConfigureAwait(false);
        metrics.RecordVmBackup(job.Name, state);
        return state;
    }

    private async Task<SessionState> RunCoreAsync(CancellationToken cancellationToken)
    {
        await _phases.EnterAsync(cancellationToken).ConfigureAwait(false);
        var restorePointId = Guid.CreateVersion7();
        await tracker.UpdateTaskAsync(taskId, t =>
        {
            t.State = SessionState.Running;
            t.Attempt = attempt;
            t.StartedUtc = time.GetUtcNow();
            t.Error = null;
            t.Progress = 0;
        }, CancellationToken.None).ConfigureAwait(false);

        IRestorePointPin? basePin = null;
        IRestorePointReader? baseReader = null;
        ChainTarget? chain = null;
        var restorePointCreated = false;
        var commitUnknown = false;
        try
        {
            // The chain's lease (a move switching this chain waits for this attempt, and the other way round), then its extent.
            chain = await targets.AcquireAsync(job, vm, _log, cancellationToken).ConfigureAwait(false);
            repository = chain.Repository;
            _repositoryId = chain.Target.RepositoryId;
            if (targets.Scope.IsScaleOut)
            {
                _log.Info($"Extent {chain.Target.Name} of {targets.Scope.Repository.Name}{(chain.Target.NewChain ? $" (new chain: {chain.Target.Reason})" : string.Empty)}.");
            }

            var previousHead = chain.Target.NewChain ? await FindHeadElsewhereAsync(cancellationToken).ConfigureAwait(false) : null;
            var baseline = session.RunMode == SessionRunMode.ActiveFull ? null : await FindBaseAsync(cancellationToken).ConfigureAwait(false);

            // An active full does not build on the previous point, but supersedes its change tokens all the same (a
            // reference point or a metadata snapshot on the platform would otherwise stay until retention removes it).
            var supersededByActiveFull = session.RunMode == SessionRunMode.ActiveFull ? await FindBaseAsync(cancellationToken).ConfigureAwait(false) : null;
            if (baseline is not null)
            {
                try
                {
                    basePin = await repository.PinAsync(baseline.Id, cancellationToken).ConfigureAwait(false);
                    baseReader = await repository.OpenRestorePointAsync(baseline.Id, cancellationToken).ConfigureAwait(false);
                }
                catch (KeyNotFoundException)
                {
                    _log.Warning("The previous restore point is missing in the repository; a full backup is made.");
                    baseline = null;
                }
            }

            await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
            {
                db.RestorePoints.Add(new RestorePointEntity
                {
                    Id = restorePointId,
                    RepositoryId = _repositoryId,
                    JobId = job.Id,
                    JobName = job.Name,
                    SessionId = session.Id,
                    ConnectionId = job.ConnectionId,
                    PlatformId = hypervisor.Platform.PlatformId,
                    VmNativeId = vm.NativeId,
                    VmName = vm.CachedName,
                    CreatedUtc = time.GetUtcNow(),
                    State = RestorePointState.Creating,
                });
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                restorePointCreated = true;
            }

            var guest = await PrepareGuestAsync(restorePointId, cancellationToken).ConfigureAwait(false);
            var ledger = new DbArtifactLedger(dbFactory, job.ConnectionId, session.Id, restorePointId, time);
            await using var writer = await repository.BeginWriteAsync(restorePointId, vm.NativeId, basePin, cancellationToken).ConfigureAwait(false);
            var snapshotName = $"{vm.CachedName} backdafuckup {time.GetUtcNow().ToLocalTime():yyyy-MM-dd HH:mm}";
            IVmBackupSession started;
            try
            {
                using (await _phases.SnapshotSlotAsync(cancellationToken).ConfigureAwait(false))
                {
                    started = await hypervisor.BeginBackupAsync(
                        new VmBackupRequest(vm.NativeId, job.Id, session.Id, restorePointId, snapshotName, guest?.Quiescer, metrics.ForPool(Pool), vm.WithMemory, job.KubernetesPodVolumes,
                            guest is { Quiescer: null, PlatformQuiesce: true }, HostProxy(writer), job.ProxyIds.Count > 0 ? job.ProxyIds : null, vm.DisksToRead()), _log, ledger, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                // The snapshot holds what the guest prepared for it (a domain controller's directory copy): it goes from the guest.
                guest?.Quiescer?.CleanupAfterSnapshot();
            }

            _phases.SnapshotTaken();
            var snapshotUtc = time.GetUtcNow();

            await using var backup = started;
            var (consistency, consistencyReason, consistencyWarning) = CheckConsistency(guest, backup.GuestFreeze);
            var guestReason = consistencyReason;
            consistencyReason = AcrossDisks(consistency, consistencyReason, backup, job.Connection.Kind == HypervisorKind.Kubernetes ? "volumes" : "disks");

            // Disks captured one after another are a warning too; a SQL Server snapshot's own note is not.
            var pointWarning = consistencyWarning || !string.Equals(consistencyReason, guestReason, StringComparison.Ordinal);
            if (backup.Snapshot is { } facts)
            {
                var sqlSuspended = guest?.Quiescer is { SqlSuspendedMs: > 0 } q ? TimeSpan.FromMilliseconds(q.SqlSuspendedMs) : (TimeSpan?)null;
                metrics.RecordSnapshot(Pool, vm.CachedName, facts, backup.GuestFreeze, sqlSuspended, consistency);
            }

            // Backup from storage snapshots: the disks come from an array snapshot, the VM snapshot goes before they are read.
            if (arrayHook is not null && backup.Memory is null && backup.FileTrees.Count == 0)
            {
                var previous = backup.Disks.ToDictionary(
                    d => d.Key,
                    d => baseline?.Disks.FirstOrDefault(b => b.SourceDiskId == d.SourceDiskId) is { ChangeTokenValue: not null } b ? new ChangeToken(b.ChangeTokenKind!, b.ChangeTokenValue) : null,
                    StringComparer.Ordinal);
                _phases.AtHook();
                _arrayLease = await arrayHook.OnVmSnapshotCreatedAsync(
                    new VmSnapshotContext(
                        session.Id, job.Id, job.ConnectionId, hypervisor, backup, previous, maxPeers, runVms, attempt, _phases.GroupId, _phases.GroupSize, job.FailoverToStandardBackup,
                        HostProxy(writer), job.ProxyIds.Count > 0 ? job.ProxyIds : null),
                    _log, cancellationToken).ConfigureAwait(false);
            }

            await using var arrayLease = _arrayLease;

            // A VM of a group reads in one of the job's slots once its VM snapshot is gone (one from the VM snapshot reads at once).
            await _phases.ReadAsync(_arrayLease is not null, _log, cancellationToken).ConfigureAwait(false);
            var images = backup.Memory is { } ram ? backup.Disks.Append(ram).ToList() : backup.Disks.ToList();

            // Volumes read file by file count with what the previous run found in them, else with their size.
            var treeBytes = backup.FileTrees.ToDictionary(
                t => t.Key, t => baseReader?.Manifest.FileTrees.FirstOrDefault(b => b.Key == t.Key)?.Stats.Bytes ?? t.EstimatedBytes ?? 0);
            _totalBytes = Math.Max(1, images.Sum(d => d.CapacityBytes) + treeBytes.Values.Sum());
            lock (_metricsLock)
            {
                _diskMetrics = images.Select(d => new DiskMetricsDto
                {
                    Key = d.Key,
                    Name = d.Name,
                    CapacityBytes = d.CapacityBytes,
                    Metrics = new TransferMetricsDto { TotalBytes = d.CapacityBytes },
                }).Concat(backup.FileTrees.Select(t => new DiskMetricsDto
                {
                    Key = t.Key,
                    Name = t.Name,
                    CapacityBytes = treeBytes[t.Key],
                    Mode = "Files",
                    Metrics = new TransferMetricsDto { TotalBytes = treeBytes[t.Key] },
                })).ToList();
            }

            await tracker.UpdateTaskAsync(taskId, t => t.Metrics = CurrentMetrics(), CancellationToken.None).ConfigureAwait(false);
            var (manifestDisks, warnings) = await BackupDisksAsync(backup, writer, baseline, baseReader, cancellationToken).ConfigureAwait(false);

            // Volumes without snapshots, read file by file; what waited for their files (post-hooks) runs when they are read.
            var fileTrees = new List<ManifestFileTree>();
            if (backup.FileTrees.Count > 0)
            {
                try
                {
                    var read = await BackupFileTreesAsync(backup, writer, baseline, baseReader, cancellationToken).ConfigureAwait(false);
                    fileTrees = read.Trees;
                    warnings |= read.Warnings;
                }
                finally
                {
                    await backup.FileTreesReadAsync(_log, CancellationToken.None).ConfigureAwait(false);
                }

                // Files read while in use are not one point in time; a file that changed while it was read may be torn.
                var changed = fileTrees.Sum(t => t.Stats.ChangedWhileRead);
                var note = $"{string.Join(", ", fileTrees.Select(t => t.Name))} read file by file while in use, not at one point in time" +
                           (changed > 0 ? $"; {changed} file(s) changed while they were read" : string.Empty);
                consistencyReason = consistencyReason is null ? note : $"{consistencyReason}; {note}";
                pointWarning |= changed > 0;
            }

            // Snapshot with memory: the RAM image (read in full) and the checkpoint's metadata, for a restore that resumes.
            ManifestDisk? memoryImage = null;
            ManifestBlob? memoryMetadata = null;
            if (backup.Memory is { } memory)
            {
                (memoryImage, _) = await BackupDiskAsync(backup, writer, memory, null, null, cancellationToken).ConfigureAwait(false);
                await ReleaseMoversAsync().ConfigureAwait(false);
                if (backup.MemoryMetadata is { } checkpointMetadata)
                {
                    memoryMetadata = await writer.WriteBlobAsync("vm-metadata-memory", checkpointMetadata.Format, new MemoryStream(checkpointMetadata.Content), cancellationToken).ConfigureAwait(false);
                }

                lock (_metricsLock)
                {
                    _transferEnded = time.GetUtcNow();
                }
            }

            warnings |= consistencyWarning || guest?.Warning == true || backup.Warned;
            ManifestBlob? guestBlob = null;
            ManifestBlob? vssBlob = null;
            ManifestBlob? sqlSnapshotBlob = null;
            int? sqlDatabases = null;
            var (sqlUser, sqlConsistent) = (0, 0);
            StoredAdDatabase? directory = null;
            StoredGuestMetadata? storedGuest = null;
            if (guest?.Quiescer is { Prepared: { } prepared } quiescer)
            {
                var stored = storedGuest = StoredGuestMetadata.Build(prepared, quiescer.Thawed, consistency, consistencyReason, quiescer.SqlSnapshot);
                stored.SnapshotUtc = snapshotUtc;
                sqlDatabases = stored.SqlDatabases.Count;
                (sqlUser, sqlConsistent) = stored.UserDatabaseConsistency();
                directory = stored.ActiveDirectory;
                if (directory is { Consistency: not "application" } && consistency == "application")
                {
                    _log.Warning($"The Active Directory database of domain {directory.DomainDns ?? "(unknown)"} is only crash-consistent: {directory.ConsistencyReason}.");
                    warnings = true;
                }

                if (directory is { IfmPath: not null, IfmError: null })
                {
                    _log.Info($"Active Directory: a consistent copy of the database ({VmBackupTask.Format(directory.IfmBytes ?? 0)}) was made with ntdsutil IFM " +
                        $"in {(directory.IfmSeconds ?? 0).ToString("0.0 s", CultureInfo.CurrentCulture)} before the snapshot; AD records it as a backup.");
                }
                else if (directory?.IfmError is { } ifmError)
                {
                    _log.Warning($"Active Directory: no consistent copy with ntdsutil IFM ({ifmError}); the directory is only as consistent as the snapshot.");
                    warnings = true;
                }

                if (directory?.Error is { } adError)
                {
                    _log.Warning($"Domain controller: some Active Directory facts could not be read in the VM ({adError}); object restores do not need them.");
                }

                guestBlob = await writer.WriteBlobAsync("guest-metadata", StoredGuestMetadata.FormatV2, new MemoryStream(stored.Serialize()), cancellationToken).ConfigureAwait(false);
                if (quiescer.SqlSnapshot is { Count: > 0 } snapshot)
                {
                    var blob = new StoredSqlSnapshot { Instances = [.. snapshot], SuspendedMs = quiescer.SqlSuspendedMs };
                    sqlSnapshotBlob = await writer.WriteBlobAsync("sql-snapshot", StoredSqlSnapshot.Format, new MemoryStream(blob.Serialize()), cancellationToken).ConfigureAwait(false);
                }

                if (StoredVssDocuments.From(prepared, quiescer.Thawed) is { } documents)
                {
                    vssBlob = await writer.WriteBlobAsync("vss-documents", StoredVssDocuments.Format, new MemoryStream(documents.Serialize()), cancellationToken).ConfigureAwait(false);
                }

                // A database on a volume VSS left out (an iSCSI disk of the guest) is not in the restore point at all.
                foreach (var database in stored.SqlDatabases.Where(d => d.LeftOutVolume is not null))
                {
                    _log.Warning($"SQL database {database.Instance}\\{database.Database} is not in the restore point: {database.ConsistencyReason}.");
                    warnings = true;
                }

                foreach (var database in stored.SqlDatabases.Where(d => d.LeftOutVolume is null && d.Consistency != "application" && consistency == "application"))
                {
                    _log.Warning($"SQL database {database.Instance}\\{database.Database} is only crash-consistent: {database.ConsistencyReason}.");
                    warnings = true;
                }
            }

            // Without a VM generation id Windows cannot tell a restored copy of this DC that it was restored. The hypervisor
            // gives a VM none after its creation (Xen: generation_id is read-only), so only a new VM from another template helps.
            if (directory is not null && !VmGenerationIds.IsSet(backup.Vm.GenerationId))
            {
                var check = job.Connection.Kind == HypervisorKind.XenServer
                    ? $" (XCP-ng's Windows templates have one; on the pool: xe vm-param-get uuid={vm.NativeId} param-name=generation_id)"
                    : string.Empty;
                _log.Warning($"Domain controller {backup.Vm.Name}: its VM has no VM generation id (created from a template without one), so Windows cannot tell that a VM restore of it was restored: " +
                    $"restoring it risks a USN rollback. Create domain controllers from a template with a VM generation id{check}. Single objects come back safely under Restore → Active Directory objects.");
                warnings = true;
            }

            var metadata = await writer.WriteBlobAsync("vm-metadata", backup.Metadata.Format, new MemoryStream(backup.Metadata.Content), cancellationToken).ConfigureAwait(false);
            // Incremental when every volume was read as its changes: disks by change tracking, file trees against the base's tree.
            var kind = manifestDisks.Count + fileTrees.Count > 0
                && manifestDisks.All(d => d.Stats.Mode is DiskBackupMode.Cbt or DiskBackupMode.HashCompare)
                && fileTrees.All(t => t.BaseRestorePointId is not null)
                ? RestorePointKind.Incremental : RestorePointKind.Full;
            var manifest = new RestorePointManifest
            {
                RestorePointId = restorePointId,
                RepositoryId = repository.Info.RepositoryId,
                CreatedUtc = time.GetUtcNow(),
                Kind = kind,
                BaseRestorePointId = baseline?.Id,
                Job = new ManifestJob(job.Id, job.Name),
                Source = new ManifestSource(job.Connection.Kind, hypervisor.Platform.PlatformId, vm.NativeId, backup.Vm.Name, backup.SnapshotId),
                Vm = backup.Vm,
                Metadata = metadata,
                Consistency = consistency,
                ConsistencyReason = consistencyReason,
                ConsistencyWarning = pointWarning,
                Guest = guestBlob,
                SqlDatabaseCount = guest?.Quiescer is { Prepared: not null } ? sqlDatabases : 0,
                SqlUserDatabaseCount = sqlUser,
                SqlConsistentCount = sqlConsistent,
                DomainController = guest?.Quiescer is { Prepared: not null } ? directory is not null : null,
                AdDomain = directory is null ? null : directory.DomainDns ?? string.Empty,
                VssDocuments = vssBlob,
                SqlSnapshot = sqlSnapshotBlob,
                Chunking = new ManifestChunking(repository.Info.ChunkSize, repository.Info.Hash, repository.Info.Compression),
                Disks = manifestDisks,
                ExcludedDisks = [.. backup.ExcludedDisks.Select(d => new ManifestExcludedDisk(d.Key, d.SourceDiskId, d.Name, d.CapacityBytes, d.Bootable, d.StorageId, d.StorageName, d.Exclusion))],
                Memory = memoryImage,
                MemoryMetadata = memoryMetadata,
                MemoryDiskIds = memoryImage is null ? null : backup.MemoryDiskIds,
                Kubernetes = backup.Kubernetes,
                FileTrees = fileTrees,
                ArraySnapshot = _arrayLease?.Info,
            };
            ManifestInfo committed;
            try
            {
                committed = await writer.CommitAsync(manifest, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException) when (repository is Backdafuckup.Storage.Remote.RemoteRepository)
            {
                // A repository on a proxy may have committed before the connection broke: the row stays "creating" and is
                // completed or removed when the proxy is back (ProxyRepositoryReconciler).
                commitUnknown = true;
                _log.Warning("The connection to the repository's proxy broke while the restore point was committed; it is checked when the proxy is back.");
                throw;
            }

            await using (var db = await dbFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false))
            {
                var entity = await db.RestorePoints.FirstAsync(r => r.Id == restorePointId, CancellationToken.None).ConfigureAwait(false);
                ApplyManifest(entity, manifest, committed.Path);
                entity.ImmutableUntilUtc = committed.Manifest.ImmutableUntilUtc;
                if (guest?.Quiescer?.SqlSnapshot is { Count: > 0 } recorded)
                {
                    await SqlBackupCatalog.RecordSnapshotAsync(db, entity, recorded, time.GetUtcNow(), CancellationToken.None).ConfigureAwait(false);
                }
                else if (storedGuest is not null)
                {
                    // Frozen by VSS: its consistent databases go into the SQL catalog as restorable at the snapshot's time.
                    await SqlBackupCatalog.RecordVssAsync(db, entity, storedGuest, snapshotUtc, time.GetUtcNow(), CancellationToken.None).ConfigureAwait(false);
                }

                await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            }

            try
            {
                await backup.CommitAsync(_log, CancellationToken.None).ConfigureAwait(false);
                if (backup.Snapshot is { } snapshotFacts && backup.ReleaseDuration is { } release)
                {
                    metrics.RecordRelease(Pool, snapshotFacts, release);
                }

                manifestDisks = await CommittedTokensAsync(backup, restorePointId, manifestDisks).ConfigureAwait(false);
                await ReleaseBaseTokensAsync(baseline ?? previousHead ?? supersededByActiveFull, manifestDisks).ConfigureAwait(false);
            }
            catch (SnapshotCleanupDeferredException ex)
            {
                warnings = true;
                _log.Warning(ex.Message);
                await ReleaseBaseTokensAsync(baseline ?? previousHead ?? supersededByActiveFull, manifestDisks).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                warnings = true;
                _log.Warning(
                    $"Reducing the snapshot to change tracking data failed ({ex.Message}). The restore point is complete; the snapshot is removed, " +
                    "so the next backup of this VM reads its disks in full.");
            }

            _log.Info($"Backup finished ({kind}): {MetricsText.Describe(CurrentMetrics())}.", "summary");

            // A chain that had to start anew on another extent (its own sealed, in maintenance or offline) is worth a look.
            warnings |= chain.Target.NewChain && previousHead is not null;
            await FinishTaskAsync(warnings ? SessionState.Warning : SessionState.Succeeded, null, restorePointId).ConfigureAwait(false);
            return warnings ? SessionState.Warning : SessionState.Succeeded;
        }
        catch (ScaleOut.ChainSkippedException ex)
        {
            _log.Warning(ex.Message);
            await FinishTaskAsync(SessionState.Warning, ex.Message, null).ConfigureAwait(false);
            return SessionState.Warning;
        }
        catch (Computers.ComputerOfflineException ex)
        {
            // Off, not broken: no retry now; the catch-up backs it up once it is online again.
            _log.Warning(ex.Message);
            await RemoveRestorePointAsync(restorePointId, restorePointCreated).ConfigureAwait(false);
            await FinishTaskAsync(SessionState.Warning, ex.Message, null, offline: true).ConfigureAwait(false);
            return SessionState.Warning;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            MarkRunningDisks("Failed");
            _log.Warning(serverStopping.IsCancellationRequested
                ? "Stopped: the backup server is shutting down. What this backup made so far is removed; the next run backs the VM up again."
                : "Stopped by user.");
            await RemoveRestorePointAsync(restorePointId, restorePointCreated).ConfigureAwait(false);
            await FinishTaskAsync(SessionState.Stopped, "Stopped", null).ConfigureAwait(false);
            return SessionState.Stopped;
        }
        catch (Exception ex)
        {
            MarkRunningDisks("Failed");
            logger.LogWarning(ex, "Backup of VM {Vm} failed", vm.CachedName);
            _log.Error($"Backup failed: {ex.Message}");
            await RemoveRestorePointAsync(restorePointId, restorePointCreated && !commitUnknown).ConfigureAwait(false);
            await FinishTaskAsync(SessionState.Failed, ex.Message, null).ConfigureAwait(false);
            return SessionState.Failed;
        }
        finally
        {
            lock (_metricsLock)
            {
                foreach (var flow in _flows.Values)
                {
                    flow.End();
                }

                _flows.Clear();
            }

            if (baseReader is not null)
            {
                await baseReader.DisposeAsync().ConfigureAwait(false);
            }

            basePin?.Dispose();
            if (chain is not null)
            {
                await chain.DisposeAsync().ConfigureAwait(false);
            }
        }
    }


    /// <summary>
    /// Guest processing before the snapshot: the agent of the VM (installed first if needed), or the reason why the backup
    /// will be crash-consistent. With the policy "fail the VM" a missing agent fails the VM before any snapshot.
    /// </summary>
    private async Task<GuestPreparation?> PrepareGuestAsync(Guid restorePointId, CancellationToken cancellationToken)
    {
        // A namespace has no guest: its consistency comes from its hooks.
        if (job.Connection.Kind is HypervisorKind.Kubernetes or HypervisorKind.Computers)
        {
            return null;
        }

        if (job.DeviationsOf(vm) is { Count: > 0 } deviations)
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            _log.Info($"Settings that differ from the job: {await JobVmSettings.DescribeAsync(deviations, db, cancellationToken).ConfigureAwait(false)}.");
        }

        if (_settings.SqlSnapshotBase && !_settings.SqlSnapshotCopyOnly && _settings.SqlExcludedDatabases.Count > 0)
        {
            _log.Info($"The databases the SQL Server log backups leave out ({string.Join(", ", _settings.SqlExcludedDatabases)}) are in the SQL Server snapshot all the same " +
                      "and get a full backup in their history; if another tool backs them up, turn on copy-only.");
        }

        if (!_settings.GuestProcessing)
        {
            if (_settings.GuestOff == Contracts.EffectiveVmSettings.OffForMemory)
            {
                _log.Info($"Guest processing is not used for {vm.CachedName}: it is backed up with memory, so the snapshot pauses the whole VM instead of freezing its writes with VSS. " +
                          "Its restore points have no SQL Server or Active Directory details.");
            }
            else if (_settings.GuestOff == Contracts.EffectiveVmSettings.OffForVm)
            {
                _log.Info($"Guest processing is turned off for {vm.CachedName}: its snapshot is crash-consistent, and its restore points have no SQL Server or Active Directory details.");
            }

            return null;
        }

        var guest = await guestProcessing.PrepareAsync(job, vm, _settings, _log, cancellationToken, $"backdafuckup restore point {restorePointId}").ConfigureAwait(false);
        if (guest is { Quiescer: null, PlatformQuiesce: true })
        {
            // The platform's guest tools quiesce the snapshot; whether that worked is reported with the snapshot.
            _log.Info(job.Connection.Kind == HypervisorKind.HyperV
                ? $"Guest processing: {guest.Reason} The Hyper-V backup integration service quiesces the checkpoint instead (VSS in the guest)."
                : $"Guest processing: {guest.Reason} VMware Tools quiesce the snapshot instead.");
            return guest;
        }

        if (guest.Quiescer is null)
        {
            if (_settings.FailsVm())
            {
                throw new InvalidOperationException($"Guest processing: {guest.Reason}");
            }

            // Reported before the snapshot, so the log reads in the order things happen.
            _log.Warning($"Guest processing: {guest.Reason} The VM is backed up crash-consistently.");
        }

        return guest;
    }

    /// <summary>
    /// A platform that snapshots the disks of a VM one after another (Xen: each disk is paused and captured on its own).
    /// Unless the guest held its writes for the whole snapshot (application-consistent), a VM with two or more disks is
    /// then not consistent across its disks, not even like a power failure: the reason says so, with the measured gap, and
    /// the restore point shows the warning. The session's result does not change.
    /// </summary>
    internal static string? AcrossDisks(string consistency, string? reason, IVmBackupSession backup, string disks)
    {
        if (consistency == "application" || backup.Snapshot is not { DiskCount: >= 2 } facts || facts.Method == SnapshotMethods.Checkpoint || facts.DisksAtOnce)
        {
            // A snapshot with memory pauses the whole VM, and some platforms capture all disks at one moment: they match.
            return reason;
        }

        var gap = facts.DiskSkew is { } skew ? $" over {skew.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)} s" : string.Empty;
        var scope = backup.GuestFreeze?.Sql is not null ? "Outside SQL Server, the" : "The";
        var text = $"{scope} {facts.DiskCount} {disks} were captured one after another{gap}, not at one moment: data that spans {disks} " +
                   $"({(disks == "disks" ? "a database and its log, a volume over several disks" : "an application whose data lies on several volumes")}) may not match after a restore.";
        return reason is null ? text : $"{reason} {text}";
    }

    /// <summary>
    /// "application" or "crash" plus the reason and whether it is a warning; with the policy "fail the VM" a failed freeze
    /// fails the VM. A SQL Server snapshot is "crash" for the guest's files without a warning when every database was
    /// recorded: that is what it promises.
    /// </summary>
    private (string Consistency, string? Reason, bool Warning) CheckConsistency(GuestPreparation? guest, GuestFreezeResult? freeze)
    {
        if (guest is null)
        {
            // Without guest processing, a platform's own quiescing decides (a namespace's hooks): failed hooks are a warning.
            return freeze switch
            {
                null => ("crash", null, false),
                { ApplicationConsistent: true } => ("application", null, false),
                _ => ("crash", freeze.Reason, true),
            };
        }

        if (freeze is { ApplicationConsistent: true })
        {
            return ("application", null, false);
        }

        if (freeze?.Sql is { } sql)
        {
            if (!sql.AllDatabasesConsistent && _settings.FailsVm())
            {
                throw new InvalidOperationException($"Guest processing: not every SQL Server database is consistent: {freeze.Reason ?? sql.Summary}");
            }

            return ("crash", sql.AllDatabasesConsistent
                ? RestorePointConsistency.SqlSnapshotNote
                : $"SQL Server snapshot: {freeze.Reason ?? sql.Summary} Files outside SQL Server are crash-consistent.",
                !sql.AllDatabasesConsistent || sql.Warnings is { Count: > 0 });
        }

        var reason = freeze?.Reason ?? guest.Reason ?? "the guest could not be frozen";
        if (_settings.FailsVm())
        {
            throw new InvalidOperationException($"Guest processing: the snapshot is not application-consistent: {reason}");
        }

        // A missing agent was reported before the snapshot, a failed freeze by the hypervisor provider.
        return ("crash", reason, true);
    }

    /// <summary>
    /// Backs up the disks of the VM, up to <see cref="BackupJob.MaxParallelDisks"/> at a time. If one disk fails, the
    /// others are stopped and that disk's error is reported (not the resulting cancellation of the others).
    /// </summary>
    private async Task<(List<ManifestDisk> Disks, bool Warnings)> BackupDisksAsync(
        IVmBackupSession backup,
        IRepositoryWriter writer,
        RestorePointEntity? baseline,
        IRestorePointReader? baseReader,
        CancellationToken cancellationToken)
    {
        // A computer's agent reads one disk after the other: handing it more at once would only count waiting as reading.
        var parallel = job.Connection.Kind == HypervisorKind.Computers ? 1 : Math.Clamp(job.MaxParallelDisks, 1, 8);
        if (parallel > 1 && backup.Disks.Count > 1)
        {
            _log.Info($"Processing up to {Math.Min(parallel, backup.Disks.Count)} of {backup.Disks.Count} disks in parallel.");
        }

        var results = new (ManifestDisk Disk, bool Warned)[backup.Disks.Count];
        using var gate = new SemaphoreSlim(parallel);
        using var failed = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var tasks = backup.Disks.Select(async (disk, index) =>
        {
            await gate.WaitAsync(failed.Token).ConfigureAwait(false);
            try
            {
                // A task slot of the target repository: its limit counts the disks written into it by every session.
                using var slot = await targets.TaskSlotAsync(_repositoryId, waiting => _log.Info($"{DiskNoun} {disk.Name}: {waiting}."), failed.Token).ConfigureAwait(false);
                results[index] = await BackupDiskAsync(backup, writer, disk, baseline, baseReader, failed.Token).ConfigureAwait(false);
            }
            catch
            {
                await failed.CancelAsync().ConfigureAwait(false);
                throw;
            }
            finally
            {
                gate.Release();
            }
        }).ToList();

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch when (!cancellationToken.IsCancellationRequested)
        {
            var cause = tasks.Where(t => t.IsFaulted).SelectMany(t => t.Exception!.InnerExceptions).FirstOrDefault(e => e is not OperationCanceledException);
            if (cause is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(cause);
            }

            throw;
        }
        finally
        {
            await ReleaseMoversAsync().ConfigureAwait(false);
            lock (_metricsLock)
            {
                _transferEnded = time.GetUtcNow();
            }
        }

        return (results.Select(r => r.Disk).ToList(), results.Any(r => r.Warned));
    }

    /// <summary>
    /// Reads each volume of <see cref="IVmBackupSession.FileTrees"/> file by file into a file tree, one after another; in an
    /// incremental run against its tree in the previous restore point, whose unchanged files are not read again.
    /// </summary>
    private async Task<(List<ManifestFileTree> Trees, bool Warnings)> BackupFileTreesAsync(
        IVmBackupSession backup, IRepositoryWriter writer, RestorePointEntity? baseline, IRestorePointReader? baseReader, CancellationToken cancellationToken)
    {
        var trees = new List<ManifestFileTree>();
        var warned = false;
        foreach (var tree in backup.FileTrees)
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var startedUtc = time.GetUtcNow();
            lock (_metricsLock)
            {
                _transferStarted ??= time.GetUtcNow();
            }

            var previous = await PreviousTreeAsync(tree, baseline, baseReader, cancellationToken).ConfigureAwait(false);
            await using var reader = await backup.OpenFileTreeAsync(tree, previous, cancellationToken).ConfigureAwait(false);
            BeginTreeFlow(backup, writer, tree, reader);

            // A mover that cuts the content itself offers its chunks to the ledger the builder checks the tree against.
            TreeChunkLedger? chunks = null;
            if (reader is IChunkingFileTreeReader { CutsChunks: true } chunking)
            {
                chunks = new TreeChunkLedger(writer, repository.Info.ChunkSize);
                chunking.Chunks = chunks;
            }
            else if (reader is IChunkingFileTreeReader && writer is IProxyHostedWriter hosted)
            {
                // An older computer agent sends the content as pieces: it cannot send them to the proxy (spec 2026-12-03-1937).
                _log.Info($"Volume {tree.Name}: the files go to {hosted.HostName} through the backup server, not directly: the computer's agent " +
                          "cannot send folder backups to the proxy directly; update it.");
            }

            var builder = new FileTreeBuilder(writer, repository.Info.ChunkSize) { Previous = previous, Chunks = chunks };
            FileTreeBuilder.Result? result = null;
            using (var reporting = new CancellationTokenSource())
            {
                var progress = ReportTreeProgressAsync(tree, builder, reader.TransportName, started, reporting.Token);
                try
                {
                    await reader.ReadAsync(async (stream, ct) => result = await builder.BuildAsync(stream, ct).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    await reporting.CancelAsync().ConfigureAwait(false);
                    await progress.ConfigureAwait(false);
                }
            }

            var built = result ?? throw new InvalidOperationException($"The files of {tree.Description} were not read.");
            var index = await writer.WriteFileTreeIndexAsync(tree.Key, built.Root, cancellationToken).ConfigureAwait(false);
            Interlocked.Add(ref _storedBytes, built.Stats.NewStoredBytes);
            var stats = built.Stats;
            lock (_metricsLock)
            {
                if (_flows.Remove(tree.Key, out var doneFlow))
                {
                    doneFlow.Report(stats.ReadBytes, stats.NewStoredBytes);
                    doneFlow.End();
                }
            }
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);
            UpdateDisk(tree.Key, d => d with
            {
                // The tree in the run's figures (the summary line, the task's metrics).
                CapacityBytes = stats.Bytes,
                State = "Done",
                Mode = "Files",
                Transport = reader.TransportName,
                Metrics = new TransferMetricsDto
                {
                    TotalBytes = stats.Bytes, ProcessedBytes = stats.Bytes, ReadBytes = stats.ReadBytes, UnchangedBytes = stats.UnchangedBytes, DedupedBytes = built.DedupedBytes,
                    NewDataBytes = built.NewBytes, StoredBytes = stats.NewStoredBytes, Seconds = Math.Round(elapsed.TotalSeconds, 3),
                },
            });
            lock (_metricsLock)
            {
                _transferEnded = time.GetUtcNow();
            }

            var read = previous is null
                ? $"{Format(stats.ReadBytes)} read"
                : stats.UnchangedFiles == 0
                    ? $"no file unchanged since the previous run, {Format(stats.ReadBytes)} read"
                    : $"{stats.UnchangedFiles:N0} file(s) unchanged since the previous run ({Format(stats.UnchangedBytes)} not read again), {Format(stats.ReadBytes)} read";
            _log.Info($"Volume {tree.Name}: {stats.Files:N0} file(s) in {stats.Directories:N0} folder(s), {Format(stats.Bytes)}, read file by file through {reader.TransportName} " +
                      $"in {elapsed:hh\\:mm\\:ss}; {read}; {Format(stats.NewStoredBytes)} new in the repository.", $"tree-{tree.Key}");
            if (built.ReadReasons.Count > 0 && previous is not null)
            {
                // Without a previous tree every file is read and the line above says why.
                _log.Info($"Volume {tree.Name}: {ReadReasonsText(built)}.");
            }

            if (built.ReadReasons.TryGetValue(TreeReadReason.Unstamped, out var unstamped) && unstamped > 0)
            {
                // A fallback is visible: these files were read in full because their file record could not be read.
                warned = true;
                _log.Warning($"Volume {tree.Name}: the file record of {unstamped:N0} file(s) could not be read; they were read in full (see the agent's log on the computer).");
            }

            if (built.ChangeDetection is { } detection)
            {
                if (detection.Note.Length > 0)
                {
                    _log.Info($"Volume {tree.Name}: {detection.Note}");
                }

                if (detection.Warning.Length > 0)
                {
                    warned = true;
                    _log.Warning($"Volume {tree.Name}: {detection.Warning}");
                }
            }

            if (stats.ChangedWhileRead > 0)
            {
                _log.Warning($"Volume {tree.Name}: {stats.ChangedWhileRead} file(s) changed while they were read; their copies may be torn (the next run reads them again).");
            }

            if (stats.Issues > 0)
            {
                warned = true;
                _log.Warning($"Volume {tree.Name}: {stats.Issues} entr{(stats.Issues == 1 ? "y" : "ies")} not read: {string.Join("; ", built.Issues.Take(5))}" +
                             (stats.Issues > 5 ? $"; and {stats.Issues - 5} more" : string.Empty) + ".");
            }

            trees.Add(new ManifestFileTree
            {
                Key = tree.Key, Name = tree.Name, Kind = tree.Kind, Reader = tree.Reader, Index = index, RootLength = built.Root.DiskSize, Root = built.RootMeta, Stats = stats,
                BaseRestorePointId = stats.UnchangedFiles > 0 ? previous?.RestorePointId : null,
                ChangeDetection = built.ChangeDetection is { } compared ? new ManifestChangeDetection(compared.Kind, compared.Identity) : null,
                AllReadUtc = stats.UnchangedFiles == 0 ? startedUtc : baseReader?.Manifest.FileTrees.FirstOrDefault(t => t.Key == tree.Key)?.AllReadUtc,
            });
        }

        return (trees, warned);
    }

    /// <summary>Why the files of a tree were read, from an agent that says so: "12 new, 3 with a changed file record only (e.g. …)".</summary>
    private static string ReadReasonsText(FileTreeBuilder.Result built)
    {
        var parts = new List<string>();
        foreach (var (reason, text) in new[]
                 {
                     (TreeReadReason.New, "new"), (TreeReadReason.Changed, "changed (size, times or id)"),
                     (TreeReadReason.Record, "changed with the same size and times (their file record changed)"),
                     (TreeReadReason.Always, "on the always-read list"), (TreeReadReason.Uncompared, "not comparable with the previous run"),
                     (TreeReadReason.Unstamped, "without a stamp now"),
                 })
        {
            if (built.ReadReasons.TryGetValue(reason, out var count) && count > 0)
            {
                parts.Add($"{count:N0} {text}" + (reason == TreeReadReason.Record && built.RecordChanged.Count > 0
                    ? $" ({string.Join(", ", built.RecordChanged.Take(5))}{(count > 5 ? ", …" : string.Empty)})"
                    : string.Empty));
            }
        }

        return $"file(s) read: {string.Join("; ", parts)}";
    }

    /// <summary>The volume's tree in the previous restore point, if this run is incremental and that restore point has it.</summary>
    private async Task<FileTreeBase?> PreviousTreeAsync(FileTreeSource tree, RestorePointEntity? baseline, IRestorePointReader? baseReader, CancellationToken cancellationToken)
    {
        if (session.RunMode == SessionRunMode.ActiveFull)
        {
            _log.Info($"Volume {tree.Name}: active full, every file is read.");
            return null;
        }

        if (baseline is null || baseReader?.Manifest.FileTrees.FirstOrDefault(t => t.Key == tree.Key) is not { } before)
        {
            _log.Info($"Volume {tree.Name}: no previous restore point of this job has it; every file is read.");
            return null;
        }

        if (job.Computer.Mode == "Folders" && PeriodicFullRead.Due(before.AllReadUtc, job.Computer.FullReadDays, time.GetUtcNow()) is { } due)
        {
            _log.Info($"Volume {tree.Name}: every file is read ({due}).");
            return null;
        }

        try
        {
            var root = await baseReader.ReadFileTreeIndexAsync(tree.Key, cancellationToken).ConfigureAwait(false);
            _log.Info($"Volume {tree.Name}: compared with the restore point of {baseline.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm} " +
                      $"({before.Stats.Files:N0} file(s), {Format(before.Stats.Bytes)}); files unchanged since then are not read again.");
            return new FileTreeBase(ChunkStreamRef.OfIds(root.DiskSize, root.Entries), baseReader.Chunks, repository.Info.ChunkSize, baseline.Id, before.ChangeDetection);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or KeyNotFoundException)
        {
            _log.Warning($"Volume {tree.Name}: the tree of the previous restore point {baseline.Id} cannot be read ({ex.Message}); every file is read.");
            return null;
        }
    }

    /// <summary>The volume's progress every few seconds while it is read: in the task's metrics, the overall progress and a log line.</summary>
    /// <summary>
    /// The data path of a volume read file by file (spec 2026-11-27-1346): its files come here and are stored, or a computer's
    /// agent sends the chunks straight to the proxy holding the repository (spec 2026-12-03-1937) and only the tree comes here.
    /// </summary>
    private void BeginTreeFlow(IVmBackupSession backup, IRepositoryWriter writer, FileTreeSource tree, IFileTreeReader reader)
    {
        if (backup is INetworkHostSession { NetworkHost: { } networkHost })
        {
            _dataPath.Remember(ComputerMachine, networkHost);
        }

        var origin = TreeSourceNode();
        var (repositoryNode, bucketNode) = RepositoryNodes(writer);
        DataPathRoute ToStore(DataPathRoute route, DataPathNode from, string transport)
        {
            route.Data(from, repositoryNode, transport, DataPathMeasure.Stored);
            return bucketNode is null ? route : route.Data(repositoryNode, bucketNode, "s3", DataPathMeasure.Stored);
        }

        // The reader's transport name is a phrase for the log ("the agent, from the shadow copy of C:"); the path takes a short one.
        var transport = job.Connection.Kind == HypervisorKind.Computers ? MachineProtocol.Transport : "file by file";
        var hereRoute = ToStore(new DataPathRoute().Data(origin, DataPathNode.Server, transport, DataPathMeasure.Read),
            DataPathNode.Server, HostProxy(writer) is null ? "local" : "repository lane");
        BeginFlow(tree.Key, hereRoute);
        if (reader is IDirectSendingSource sending)
        {
            sending.DirectChanged = path =>
            {
                if (path is null)
                {
                    ReplaceFlow(tree.Key, hereRoute);
                    return;
                }

                var proxy = DataPathNode.Proxy(path.ProxyId, path.ProxyName, path.Endpoint);
                ReplaceFlow(tree.Key, ToStore(new DataPathRoute().Data(origin, proxy, "data port", DataPathMeasure.Read), proxy, "local").Metadata(origin).Metadata(proxy));
            };
        }
    }

    /// <summary>Where a volume's files come from: the computer, or the cluster or pool of the job.</summary>
    private DataPathNode TreeSourceNode() => job.Connection.Kind == HypervisorKind.Computers
        ? DataPathNode.Source(vm.NativeId, vm.CachedName, "agent", ComputerMachine)
        : DataPathNode.Source($"{job.ConnectionId:N}", Pool);

    private async Task ReportTreeProgressAsync(FileTreeSource tree, FileTreeBuilder builder, string transport, long started, CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false))
            {
                var processed = builder.ProcessedBytes;
                var read = builder.Bytes;
                var seconds = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds;
                lock (_metricsLock)
                {
                    if (_flows.TryGetValue(tree.Key, out var flow))
                    {
                        flow.Report(read, builder.StoredBytes);
                    }
                }

                UpdateDisk(tree.Key, d => d with
                {
                    State = "Running",
                    Transport = transport,
                    CapacityBytes = Math.Max(d.CapacityBytes, processed),
                    Metrics = new TransferMetricsDto
                    {
                        TotalBytes = Math.Max(d.CapacityBytes, processed), ProcessedBytes = processed, ReadBytes = read, UnchangedBytes = builder.UnchangedBytes,
                        Seconds = Math.Round(seconds, 3),
                    },
                });
                var unchanged = builder.UnchangedFiles > 0 ? $" · {builder.UnchangedFiles:N0} unchanged" : string.Empty;
                var at = builder.LastHeartbeat is { Path.Length: > 0 } heartbeat ? $" · at {heartbeat.Path}" : string.Empty;
                _log.Info($"Volume {tree.Name}: {builder.Files:N0} file(s) · read {Format(read)} at {MetricsText.Rate(seconds > 0 ? read / seconds : 0)}{unchanged}{at}", $"tree-{tree.Key}");
                await UpdateProgressAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The volume is read (or failed).
        }
    }

    private async Task<(ManifestDisk Disk, bool Warned)> BackupDiskAsync(
        IVmBackupSession backup,
        IRepositoryWriter writer,
        SnapshotDisk disk,
        RestorePointEntity? baseline,
        IRestorePointReader? baseReader,
        CancellationToken cancellationToken)
    {
        var warned = false;
        var baseDisk = baseline?.Disks.FirstOrDefault(d => d.SourceDiskId == disk.SourceDiskId);
        ChangeToken? since = baseDisk is { ChangeTokenValue: not null } ? new ChangeToken(baseDisk.ChangeTokenKind!, baseDisk.ChangeTokenValue) : null;
        var changes = _arrayLease is { } lease ? lease.GetChangedExtents(disk) : await backup.GetChangedExtentsAsync(disk, since, _log, cancellationToken).ConfigureAwait(false);

        ChunkIndex? baseIndex = null;

        // A source that reads everything and offers chunks by their hash (computers) compares with the previous restore point.
        // An active full compares with the repository only.
        var hashCompare = changes.FullReasonCode == FullReadReasons.HashCompare && session.RunMode != SessionRunMode.ActiveFull;
        if ((!changes.IsFull || hashCompare) && baseDisk is not null && baseReader is not null)
        {
            if (baseDisk.CapacityBytes != disk.CapacityBytes)
            {
                changes = hashCompare ? ChangedExtents.Full("the disk size changed", FullReadReasons.HashCompare) : ChangedExtents.Full("the disk size changed", FullReadReasons.SizeChanged);
                if (hashCompare)
                {
                    _log.Warning($"{DiskNoun} {disk.Name}: its size changed ({Format(baseDisk.CapacityBytes)} → {Format(disk.CapacityBytes)}): every chunk is compared with the repository, not with the previous restore point.");
                }
            }
            else
            {
                try
                {
                    baseIndex = await baseReader.ReadDiskIndexAsync(baseDisk.DiskKey, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or KeyNotFoundException)
                {
                    changes = ChangedExtents.Full($"the index of the previous restore point is unreadable ({ex.Message})", FullReadReasons.IndexUnreadable);
                }
            }
        }

        // A disk the previous backup left out (the job's choice, [NOBAK]) has no chain yet: its full is expected, not a warning.
        var leftOutBefore = baseDisk is null ? baseReader?.Manifest.ExcludedDisks.FirstOrDefault(d => d.SourceDiskId == disk.SourceDiskId) : null;
        if (changes.IsFull && leftOutBefore is not null && session.RunMode != SessionRunMode.ActiveFull)
        {
            _log.Info($"{DiskNoun} {disk.Name}: full backup: the previous backup left it out.");
        }
        else if (changes.IsFull && baseline is not null && session.RunMode != SessionRunMode.ActiveFull && changes.FullReasonCode is not (FullReadReasons.NotTracked or FullReadReasons.HashCompare))
        {
            _log.Warning($"{DiskNoun} {disk.Name}: full backup because {changes.FullReason}.");
            warned = !string.IsNullOrEmpty(changes.FullReason);
        }
        else if (hashCompare && baseIndex is not null)
        {
            _log.Info($"{DiskNoun} {disk.Name}: read in full and compared by hash with the previous restore point; only changed chunks are sent.");
        }
        else if (changes.IsFull)
        {
            _log.Info($"{DiskNoun} {disk.Name}: full backup ({changes.FullReason}).");
        }

        var key = $"disk-{disk.Key}";
        lock (_metricsLock)
        {
            _transferStarted ??= time.GetUtcNow();
        }

        UpdateDisk(disk.Key, d => d with
        {
            State = "Running",
            Mode = hashCompare && baseIndex is not null ? nameof(DiskBackupMode.HashCompare) : changes.IsFull ? nameof(DiskBackupMode.Full) : nameof(DiskBackupMode.Cbt),
            FullReason = hashCompare && baseIndex is not null ? null : changes.FullReason,
        });
        // The proxy that holds the repository backs up disks open there (stage 3), and those it reads itself (stage 4: array
        // snapshot LUNs, NBD exports) when its agent can and the job's proxies include it.
        var holder = HostProxy(writer);
        var connected = proxies?.Connected() ?? [];
        bool Allowed(Guid id) => connected.FirstOrDefault(p => p.Id == id)?.UsableFor(job.ProxyIds) ?? (job.ProxyIds.Count == 0 || job.ProxyIds.Contains(id));
        bool Can(ProxyInfo p, string capability) => p.Capabilities.Contains(capability, StringComparer.Ordinal);
        var holderReads = holder is { } holderId && Allowed(holderId) && connected.Any(p => p.Id == holderId && Can(p, ProxyCapabilities.DirectSources));

        // The hypervisor's NBD exports (no array snapshot): the holder reads them itself unless it could not lately (each try
        // costs timeouts); other proxies that may read them send the disk to it (stage 5).
        var nbdHolder = holderReads;
        IReadOnlyList<ProxyInfo> nbdOthers = [];
        if (_arrayLease is null && holder is { } nbdTarget && directSources is not null && movers is not null)
        {
            if (nbdHolder && directSources.Failed(nbdTarget, job.ConnectionId) is { } failedLately)
            {
                nbdHolder = false;
                _log.Info($"{DiskNoun} {disk.Name}: {(writer as IProxyHostedWriter)?.HostName} could not reach the NBD exports at its last try " +
                          $"({failedLately.Reason.TrimEnd('.')}); it is asked again after {failedLately.Until.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC.");
            }

            nbdOthers = [.. connected.Where(p => p.Id != nbdTarget && Allowed(p.Id) && Can(p, ProxyCapabilities.DirectSources) && Can(p, ProxyCapabilities.ProxyToProxy) &&
                                                 directSources.Failed(p.Id, job.ConnectionId) is null && directSources.Failed(p.Id, nbdTarget) is null && movers.Refusal(p.Id, nbdTarget) is null)];
        }

        var readerOptions = new DiskReaderOptions(
            Math.Clamp(job.NbdConnectionsPerDisk, 1, 16), 4, job.TransportMode, holder, _arrayLease is null ? nbdHolder || nbdOthers.Count > 0 : holderReads);
        await using var reader = _arrayLease is { } arrayRead
            ? await arrayRead.OpenReaderAsync(disk, readerOptions, cancellationToken).ConfigureAwait(false)
            : await backup.OpenReaderAsync(disk, readerOptions, cancellationToken).ConfigureAwait(false);
        UpdateDisk(disk.Key, d => d with { Transport = reader.TransportName });

        // The data path (spec 2026-11-27-1346): the route each branch takes, as a flow of this disk.
        if (backup is INetworkHostSession { NetworkHost: { } networkHost })
        {
            _dataPath.Remember(ComputerMachine, networkHost);
        }

        var sourceNode = _arrayLease is { } arraySource ? ArraySourceNode(disk, arraySource) : SourceNode(disk);
        var (repositoryNode, bucketNode) = RepositoryNodes(writer);
        DataPathRoute ToStore(DataPathRoute route, DataPathNode from, string transport)
        {
            route.Data(from, repositoryNode, transport, DataPathMeasure.Stored);
            if (bucketNode is not null)
            {
                route.Data(repositoryNode, bucketNode, "s3", DataPathMeasure.Stored);
            }

            return route;
        }

        // A proxy reading the NBD export: the endpoints the platform offered (the resolver takes the one in the proxy's subnet).
        var nbdEndpoints = (reader as IProxyDiskSource)?.Direct is { Kind: DirectSourceKinds.Nbd, Endpoints: { Count: > 0 } offered }
            ? string.Join(",", offered.Select(e => e.Host).Distinct(StringComparer.OrdinalIgnoreCase))
            : null;

        DataFlow OnProxy(Guid proxyId, string proxyName, string transport, string storeTransport)
        {
            var proxy = DataPathNode.Proxy(proxyId, proxyName);
            var from = transport.StartsWith("nbd", StringComparison.Ordinal) && nbdEndpoints is not null ? sourceNode with { Machine = nbdEndpoints } : sourceNode;
            return BeginFlow(disk.Key, ToStore(new DataPathRoute().Data(from, proxy, transport, DataPathMeasure.Read), proxy, storeTransport).Metadata(proxy));
        }

        async Task<(ChunkIndex? Index, DiskBackupStats Stats, DiskBackupCounters Counters)> RunHereAsync(IDiskSource source)
        {
            // Read here; a reader on a proxy (HotAdd, a tunnelled NBD export) relays through its tunnel. A source read over the
            // network names the host it is read from (for the interfaces).
            var hereRoute = new DataPathRoute();
            var origin = source is INetworkDiskSource { RemoteHost: { Length: > 0 } remote } ? sourceNode with { Machine = remote } : sourceNode;
            if (source is IProxyDiskSource { Location: { } relay })
            {
                var proxy = DataPathNode.Proxy(relay.ProxyId, relay.ProxyName);
                hereRoute.Data(origin, proxy, source.TransportName, DataPathMeasure.Read).Data(proxy, DataPathNode.Server, "tunnel", DataPathMeasure.Read);
            }
            else
            {
                hereRoute.Data(origin, DataPathNode.Server, source.TransportName, DataPathMeasure.Read);
            }

            BeginFlow(disk.Key, ToStore(hereRoute, DataPathNode.Server, holder is null ? "local" : "repository lane"));

            // A computer's agent that sends its chunks straight to the proxy holding the repository (spec 2026-12-03-1937):
            // its hashes still come here, the chunks go to the proxy's data port.
            if (source is IDirectSendingSource sending)
            {
                sending.DirectChanged = path =>
                {
                    // The route given up goes from the view unless data went that way.
                    if (path is null)
                    {
                        ReplaceFlow(disk.Key, hereRoute);
                        return;
                    }

                    var proxy = DataPathNode.Proxy(path.ProxyId, path.ProxyName, path.Endpoint);
                    ReplaceFlow(disk.Key, ToStore(new DataPathRoute().Data(origin, proxy, "data port", DataPathMeasure.Read), proxy, "local").Metadata(origin).Metadata(proxy));
                };
            }

            // A disk on a proxy whose tunnel waited (it might have gone from proxy to proxy) is read through it now.
            if (source is IProxyDiskSource onAProxy)
            {
                source = await onAProxy.OpenHereAsync(cancellationToken).ConfigureAwait(false);
                UpdateDisk(disk.Key, d => d with { Transport = source.TransportName });
            }

            var pipeline = await DiskBackupPipeline.RunAsync(
                new DiskBackupJob
                {
                    Reader = source,
                    Writer = writer,
                    ChunkSize = repository.Info.ChunkSize,
                    Changes = changes,
                    BaseIndex = baseIndex,
                    Parallelism = 8,
                    Progress = new Progress(this, disk, key),
                },
                cancellationToken).ConfigureAwait(false);
            return (pipeline.Index, pipeline.Stats, pipeline.Counters);
        }

        // On the proxy that holds the repository: backed up there (direct); else read here.
        ManifestIndexRef? directIndex = null;
        DiskVerification? directVerification = null;
        var unchangedRegions = _arrayLease is not null && baseIndex is not null ? 32 : 0;
        (ChunkIndex? Index, DiskBackupStats Stats, DiskBackupCounters Counters) result;
        if (reader is IProxyDiskSource { Location: null, Direct: { Kind: DirectSourceKinds.Nbd } nbd } && writer is IProxyHostedWriter nbdHosted)
        {
            // The NBD export, read by the holder itself or by another proxy that sends the disk to it; else here.
            if (await NbdOnProxiesAsync(nbdHosted, nbd, nbdHolder, nbdOthers, disk, key, changes, baseline, baseIndex is null ? null : (baseline!.Id, baseDisk!.DiskKey), OnProxy, cancellationToken)
                    .ConfigureAwait(false) is { } answer)
            {
                directIndex = answer.Index;
                result = (null, answer.Stats, answer.Counters);
            }
            else
            {
                await using var here = await backup.OpenReaderAsync(disk, readerOptions with { DirectProxyId = null, DirectSources = false }, cancellationToken).ConfigureAwait(false);
                UpdateDisk(disk.Key, d => d with { Transport = here.TransportName });
                result = await RunHereAsync(here).ConfigureAwait(false);
            }
        }
        else if (reader is IProxyDiskSource onProxy && writer is IProxyHostedWriter hosted && (onProxy.Location?.ProxyId ?? readerOptions.DirectProxyId) == hosted.HostProxyId)
        {
            var where = onProxy.Location is { } at ? $"proxy {at.ProxyName}" : hosted.HostName;
            _log.Info(onProxy.Direct?.Kind switch
            {
                null => $"{DiskNoun} {disk.Name}: backed up on {where}, into the repository it holds: its data does not pass this server.",
                DirectSourceKinds.Nbd => $"{DiskNoun} {disk.Name}: backed up on {where}, which reads it over NBD itself, into the repository it holds: its data does not pass this server.",
                DirectSourceKinds.HyperVVhdx => $"{DiskNoun} {disk.Name}: backed up on {where}, which reads it from the checkpoint's files on its Hyper-V host itself, into the repository it holds: " +
                                                "its data does not pass this server.",
                _ => $"{DiskNoun} {disk.Name}: backed up on {where}, which reads it from the array snapshot LUN itself, into the repository it holds: its data does not pass this server.",
            });
            var holderFlow = OnProxy(hosted.HostProxyId, onProxy.Location?.ProxyName ?? ProxyName(hosted), onProxy.Direct?.Kind is { } directKind ? DirectTransport(directKind, onHolder: true) : reader.TransportName, "local");
            try
            {
                var answer = await RunOnProxyAsync(hosted, onProxy, where, disk, key, changes, baseIndex is null ? null : (baseline!.Id, baseDisk!.DiskKey), unchangedRegions, cancellationToken)
                    .ConfigureAwait(false);
                directIndex = answer.Index;
                directVerification = answer.Verification;
                result = (null, answer.Stats, answer.Counters);
            }
            catch (DirectSourceUnavailableException ex)
            {
                // Refused before anything was written: read here instead.
                _dataPath.Abandon(holderFlow);
                _log.Warning($"{DiskNoun} {disk.Name}: {where} cannot read it itself: {ex.Message.TrimEnd('.')}. It is read by this server instead, and its data passes this server.");
                result = await RunHereAsync(reader).ConfigureAwait(false);
            }
        }
        else if (reader is IProxyDiskSource { Location: { } readOn } fromProxy && writer is IProxyHostedWriter toHolder && movers is not null && directSources is not null)
        {
            // Read on one proxy, the repository on another: sent from proxy to proxy (stage 5), unless that cannot work.
            var refusal = directSources.Failed(readOn.ProxyId, toHolder.HostProxyId) is { } failed
                ? $"it could not reach it at its last try ({failed.Reason.TrimEnd('.')}); it is asked again after {failed.Until.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC"
                : movers.Refusal(readOn.ProxyId, toHolder.HostProxyId);
            if (refusal is not null)
            {
                _log.Info($"{DiskNoun} {disk.Name}: read on proxy {readOn.ProxyName} and sent through this server to {toHolder.HostName}: {refusal}.");
                result = await RunHereAsync(reader).ConfigureAwait(false);
            }
            else
            {
                _log.Info($"{DiskNoun} {disk.Name}: backed up on proxy {readOn.ProxyName}, which sends it to {toHolder.HostName} directly, into the repository held there: " +
                          "its data does not pass this server.");
                var moverFlow = OnProxy(readOn.ProxyId, readOn.ProxyName, fromProxy.Direct?.Kind is { } moverKind ? DirectTransport(moverKind, onHolder: false) : reader.TransportName, "data port");
                try
                {
                    var mover = await MoverAsync(readOn.ProxyId, toHolder, baseline?.Id, cancellationToken).ConfigureAwait(false);
                    var request = new DirectDiskRequest(
                        disk.Key, fromProxy.Direct is null ? readOn.Handle : string.Empty, disk.CapacityBytes, repository.Info.ChunkSize,
                        baseIndex is null ? null : baseline!.Id, baseIndex is null ? null : baseDisk!.DiskKey, 8)
                    {
                        Source = fromProxy.Direct,
                        UnchangedCheckRegions = unchangedRegions,
                    };
                    var bytes = await mover.BackupDiskAsync(request, JsonSerializer.SerializeToUtf8Bytes(changes, HostedDiskBackup.Json), new ProxyProgress(new Progress(this, disk, key)), cancellationToken)
                        .ConfigureAwait(false);
                    var answer = JsonSerializer.Deserialize<DirectDiskAnswer>(bytes.Span, HostedDiskBackup.Json)
                                 ?? throw new InvalidDataException($"Proxy {readOn.ProxyName} sent no result for {disk.Name}.");
                    directIndex = answer.Index;
                    directVerification = answer.Verification;
                    result = (null, answer.Stats, answer.Counters);
                }
                catch (DirectSourceUnavailableException ex) when (reader is IDiskReader)
                {
                    // Nothing was written: through the server instead, and the pair is not tried again for a while.
                    _dataPath.Abandon(moverFlow);
                    var until = directSources.Fail(readOn.ProxyId, toHolder.HostProxyId, ex.Message);
                    _log.Warning($"{DiskNoun} {disk.Name}: proxy {readOn.ProxyName} cannot send it to {toHolder.HostName} directly: {ex.Message.TrimEnd('.')}. " +
                                 $"It is sent through this server instead; until {until.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC, without trying again.");
                    result = await RunHereAsync(reader).ConfigureAwait(false);
                }
            }
        }
        else
        {
            result = await RunHereAsync(reader).ConfigureAwait(false);
        }

        Interlocked.Add(ref _readBytes, result.Stats.ReadBytes);
        Interlocked.Add(ref _storedBytes, result.Stats.NewStoredBytes);
        lock (_metricsLock)
        {
            if (_flows.Remove(disk.Key, out var doneFlow))
            {
                doneFlow.Report(result.Counters.ReadBytes, result.Counters.StoredBytes);
                doneFlow.ReportLoads(result.Counters.SourceLoad, result.Counters.ProcessingLoad, result.Counters.TargetLoad);
                doneFlow.End();
            }
        }

        var diskMetrics = ToMetrics(result.Counters);
        metrics.RecordDisk(Pool, disk.StorageName, result.Stats.Transport ?? reader.TransportName, result.Counters, disk.Key == SnapshotDisk.MemoryKey ? "memory" : "disk",
            !changes.IsFull || (hashCompare && baseIndex is not null) ? null : session.RunMode == SessionRunMode.ActiveFull ? FullReadReasons.ActiveFull : changes.FullReasonCode ?? FullReadReasons.Other);
        UpdateDisk(disk.Key, d => d with { State = "Done", Mode = result.Stats.Mode.ToString(), FullReason = result.Stats.FullReason, Transport = result.Stats.Transport, Metrics = diskMetrics });
        _log.Info($"{DiskNoun} {disk.Name}: {result.Stats.Mode} via {result.Stats.Transport}: {MetricsText.Describe(diskMetrics)}.", key);

        // An experimental reader is checked on every run: chunks unchanged since the previous restore point must read as stored then
        // (on the proxy when it backed the disk up).
        var stats = result.Stats;
        if (_arrayLease is not null && baseIndex is not null && (directIndex is not null || reader is IDiskReader))
        {
            var verification = directIndex is not null
                ? directVerification
                : await UnchangedRegionCheck.RunAsync((IDiskReader)reader, changes, baseIndex, unchangedRegions, cancellationToken).ConfigureAwait(false);
            if (verification is not null)
            {
                metrics.RecordArrayVerify(_arrayLease.Info.System, verification.Method, verification.Passed);
            }

            if (verification is { Passed: false })
            {
                var details = $"{verification.Mismatches} of {verification.Regions} regions that change tracking reports unchanged read differently from the previous restore point " +
                              $"through {_arrayLease.Description}";
                await _arrayLease.ReportMismatchAsync(disk, details, CancellationToken.None).ConfigureAwait(false);
                throw new InvalidDataException(
                    $"{DiskNoun} {disk.Name}: {details}. The restore point is not kept, and the {_arrayLease.Reader} reader is switched off for this storage system " +
                    "until it is turned back on under Storage systems; the next backup reads from the VM snapshot.");
            }

            if (verification is not null)
            {
                _log.Info($"{DiskNoun} {disk.Name}: {verification.Regions} unchanged region(s) read from the array snapshot match the previous restore point.");
                stats = stats with { Verification = verification };
            }
        }

        // Verify mode compared this disk with the VM snapshot before it was released; recorded with the unchanged check, if any.
        if (_arrayLease?.GetVerification(disk) is { } verified)
        {
            stats = stats with
            {
                Verification = stats.Verification is { } unchanged
                    ? new DiskVerification($"{verified.Method}+{unchanged.Method}", verified.Regions + unchanged.Regions, verified.Mismatches + unchanged.Mismatches)
                    : verified,
            };
        }

        var indexRef = directIndex ?? await writer.WriteDiskIndexAsync(disk.Key, result.Index!, cancellationToken).ConfigureAwait(false);
        return (new ManifestDisk
        {
            Key = disk.Key,
            SourceDiskId = disk.SourceDiskId,
            Name = disk.Name,
            CapacityBytes = disk.CapacityBytes,
            Bootable = disk.Bootable,
            StorageId = disk.StorageId,
            StorageName = disk.StorageName,
            Index = indexRef,
            ChangeToken = _arrayLease?.GetNewChangeToken(disk) ?? backup.GetNewChangeToken(disk),
            Stats = stats,
        }, warned);
    }

    /// <summary>
    /// The hypervisor's NBD export of the disk backed up on a proxy: by the holder of the repository itself (stage 4), else by
    /// another proxy that reads it and sends it to the holder (stage 5), in turn; a proxy that cannot is not asked again for an
    /// hour. Null: none could (nothing was written), the server reads the disk.
    /// </summary>
    private async Task<DirectDiskAnswer?> NbdOnProxiesAsync(
        IProxyHostedWriter hosted, DirectDiskSource source, bool holderFirst, IReadOnlyList<ProxyInfo> others, SnapshotDisk disk, string key, ChangedExtents changes,
        RestorePointEntity? baseline, (Guid RestorePoint, string DiskKey)? baseDisk, Func<Guid, string, string, string, DataFlow> onProxy, CancellationToken cancellationToken)
    {
        var request = new DirectDiskRequest(disk.Key, string.Empty, disk.CapacityBytes, repository.Info.ChunkSize, baseDisk?.RestorePoint, baseDisk?.DiskKey, 8) { Source = source };
        var changesJson = JsonSerializer.SerializeToUtf8Bytes(changes, HostedDiskBackup.Json);
        var progress = new ProxyProgress(new Progress(this, disk, key));
        string Until(DateTimeOffset until) => until.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        DirectDiskAnswer Parse(ReadOnlyMemory<byte> answer, string who) =>
            JsonSerializer.Deserialize<DirectDiskAnswer>(answer.Span, HostedDiskBackup.Json) ?? throw new InvalidDataException($"{who} sent no result for {disk.Name}.");

        if (holderFirst)
        {
            _log.Info($"{DiskNoun} {disk.Name}: backed up on {hosted.HostName}, which reads it over NBD itself, into the repository it holds: its data does not pass this server.");
            var holderFlow = onProxy(hosted.HostProxyId, ProxyName(hosted), "nbd-direct", "local");
            try
            {
                return Parse(await hosted.BackupDiskOnHostAsync(request, changesJson, progress, cancellationToken).ConfigureAwait(false), hosted.HostName);
            }
            catch (DirectSourceUnavailableException ex)
            {
                _dataPath.Abandon(holderFlow);
                var until = directSources!.Fail(hosted.HostProxyId, job.ConnectionId, ex.Message);
                _log.Warning($"{DiskNoun} {disk.Name}: {hosted.HostName} cannot read it itself: {ex.Message.TrimEnd('.')}. Until {Until(until)} UTC it is not asked again for disks of this pool.");
            }
        }

        foreach (var other in others)
        {
            // Another disk of the VM may have found out meanwhile that it cannot.
            if (directSources!.Failed(other.Id, job.ConnectionId) is not null || directSources.Failed(other.Id, hosted.HostProxyId) is not null)
            {
                continue;
            }

            _log.Info($"{DiskNoun} {disk.Name}: backed up on proxy {other.Name}, which reads it over NBD and sends it to {hosted.HostName} directly, " +
                      "into the repository held there: its data does not pass this server.");
            Proxies.ProxyMoverLease mover;
            try
            {
                mover = await MoverAsync(other.Id, hosted, baseline?.Id, cancellationToken).ConfigureAwait(false);
            }
            catch (DirectSourceUnavailableException ex)
            {
                var until = directSources.Fail(other.Id, hosted.HostProxyId, ex.Message);
                _log.Warning($"{DiskNoun} {disk.Name}: proxy {other.Name} cannot send it to {hosted.HostName} directly: {ex.Message.TrimEnd('.')}. Until {Until(until)} UTC, without trying again.");
                continue;
            }

            var otherFlow = onProxy(other.Id, other.Name, "nbd", "data port");
            try
            {
                return Parse(await mover.BackupDiskAsync(request, changesJson, progress, cancellationToken).ConfigureAwait(false), $"Proxy {other.Name}");
            }
            catch (DirectSourceUnavailableException ex)
            {
                _dataPath.Abandon(otherFlow);
                var until = directSources.Fail(other.Id, job.ConnectionId, ex.Message);
                _log.Warning($"{DiskNoun} {disk.Name}: proxy {other.Name} cannot read it over NBD: {ex.Message.TrimEnd('.')}. Until {Until(until)} UTC it is not asked again for disks of this pool.");
            }
        }

        _log.Info($"{DiskNoun} {disk.Name}: no proxy reads it over NBD for {hosted.HostName}: it is read by this server, and its data passes this server.");
        return null;
    }

    /// <summary>The reading proxy's connection to the repository's proxy for this VM's restore point, made once per reading proxy.</summary>
    private async Task<Proxies.ProxyMoverLease> MoverAsync(Guid reader, IProxyHostedWriter writer, Guid? baseRestorePointId, CancellationToken cancellationToken)
    {
        var lazy = _movers.GetOrAdd(reader, _ => new Lazy<Task<Proxies.ProxyMoverLease>>(
            () => movers!.AttachAsync(reader, writer, _repositoryId, ((IRepositoryWriter)writer).RestorePointId, baseRestorePointId, CancellationToken.None)));
        try
        {
            return await lazy.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch when (lazy.Value.IsFaulted)
        {
            _movers.TryRemove(KeyValuePair.Create(reader, lazy));
            throw;
        }
    }

    /// <summary>The reading proxies let go of the repository's proxy (after the disks, before the commit).</summary>
    private async Task ReleaseMoversAsync()
    {
        foreach (var (reader, lazy) in _movers)
        {
            if (_movers.TryRemove(KeyValuePair.Create(reader, lazy)) && lazy.IsValueCreated)
            {
                try
                {
                    await (await lazy.Value.ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or KeyNotFoundException or NotSupportedException)
                {
                    // It never connected.
                }
            }
        }
    }

    /// <summary>The proxy that holds the repository the writer writes to (its disks can be backed up there), or null.</summary>
    private static Guid? HostProxy(IRepositoryWriter writer) => writer is IProxyHostedWriter { HostProxyId: var id } && id != Guid.Empty ? id : null;

    /// <summary>The transport name of a source a proxy reads itself, as the disk metrics name it.</summary>
    private static string DirectTransport(string kind, bool onHolder) => (kind switch
    {
        DirectSourceKinds.Lvhd => "array-lvhd",
        DirectSourceKinds.Vmfs => "array-vmfs",
        DirectSourceKinds.HyperVVhdx => "vhdx",
        _ => kind,
    }) + (onHolder ? "-direct" : string.Empty);

    /// <summary>A computer on the data path: its cards are those its agent reported (<see cref="DataPathInterfaces.Remember"/>).</summary>
    private string ComputerMachine => $"computer:{vm.NativeId}";

    /// <summary>Where a disk comes from on the data path: the computer itself, else the pool's storage the disk is on.</summary>
    private DataPathNode SourceNode(SnapshotDisk disk) => job.Connection.Kind == HypervisorKind.Computers
        ? DataPathNode.Source(vm.NativeId, vm.CachedName, "agent", ComputerMachine)
        : string.IsNullOrEmpty(disk.StorageName)
            ? DataPathNode.Source($"{job.ConnectionId:N}", Pool)
            : DataPathNode.Source($"{job.ConnectionId:N}/{disk.StorageName}", disk.StorageName, Pool);

    /// <summary>
    /// A disk read from an array snapshot comes from the array: the storage's node with the array's name, at the iSCSI portals
    /// the reading proxy reaches (none known: Fibre Channel, or an agent that could not say).
    /// </summary>
    private DataPathNode ArraySourceNode(SnapshotDisk disk, ArrayReadLease array)
    {
        var plain = SourceNode(disk);
        var portals = array.Portals.Select(HostInterfaces.HostOf).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return plain with
        {
            Id = $"{plain.Id}/array",
            Detail = $"snapshot on {array.Info.System}",
            Machine = portals.Count > 0 ? string.Join(",", portals) : null,
        };
    }

    /// <summary>The chain's repository (or extent) on the data path, and its bucket on object storage.</summary>
    private (DataPathNode Repository, DataPathNode? Bucket) RepositoryNodes(IRepositoryWriter writer)
    {
        var entity = targets.Scope.Extent(_repositoryId) ?? targets.Scope.Repository;
        return DataPathNode.For(entity, writer is IProxyHostedWriter hosted ? ProxyName(hosted) : null);
    }

    /// <summary>The proxy's own name (the writer's host name says "proxy …").</summary>
    private string ProxyName(IProxyHostedWriter hosted) =>
        proxies?.Connected().FirstOrDefault(p => p.Id == hosted.HostProxyId)?.Name
        ?? (hosted.HostName.StartsWith("proxy ", StringComparison.Ordinal) ? hosted.HostName["proxy ".Length..] : hosted.HostName);

    /// <summary>The disk takes another route while it runs: the flow of the one given up goes from the path unless data went that way.</summary>
    private void ReplaceFlow(string diskKey, DataPathRoute route)
    {
        DataFlow? previous;
        lock (_metricsLock)
        {
            _flows.TryGetValue(diskKey, out previous);
        }

        var flow = BeginFlow(diskKey, route);
        if (previous is not null && !ReferenceEquals(previous, flow))
        {
            _dataPath.Abandon(previous);
        }
    }

    /// <summary>The disk's route is decided: its flow replaces one it had (a refused route abandoned before).</summary>
    private DataFlow BeginFlow(string diskKey, DataPathRoute route)
    {
        var flow = _dataPath.Begin(route);
        lock (_metricsLock)
        {
            if (_flows.Remove(diskKey, out var previous) && !ReferenceEquals(previous, flow))
            {
                previous.End();
            }

            _flows[diskKey] = flow;
        }

        return flow;
    }

    /// <summary>
    /// Backs the disk up on the proxy that holds the restore point (spec 2026-11-24-1246, stages 3 and 4): the proxy reads
    /// (the disk open there, or the source as <see cref="IProxyDiskSource.Direct"/> says), hashes, deduplicates, compresses
    /// and stores, writes the disk's index and checks unchanged regions if asked; its progress shows here.
    /// </summary>
    private async Task<DirectDiskAnswer> RunOnProxyAsync(
        IProxyHostedWriter hosted, IProxyDiskSource onProxy, string where, SnapshotDisk disk, string key, ChangedExtents changes, (Guid RestorePoint, string DiskKey)? baseDisk,
        int unchangedRegions, CancellationToken cancellationToken)
    {
        var progress = new Progress(this, disk, key);
        var handle = onProxy.Direct is null ? onProxy.Location?.Handle ?? throw new InvalidOperationException($"{disk.Name} is open nowhere on {where}.") : string.Empty;
        var request = new DirectDiskRequest(disk.Key, handle, disk.CapacityBytes, repository.Info.ChunkSize, baseDisk?.RestorePoint, baseDisk?.DiskKey, 8)
        {
            Source = onProxy.Direct,
            UnchangedCheckRegions = unchangedRegions,
        };
        var answer = await hosted.BackupDiskOnHostAsync(request, JsonSerializer.SerializeToUtf8Bytes(changes, HostedDiskBackup.Json), new ProxyProgress(progress), cancellationToken)
            .ConfigureAwait(false);
        return JsonSerializer.Deserialize<DirectDiskAnswer>(answer.Span, HostedDiskBackup.Json) ?? throw new InvalidDataException($"{where} sent no result for {disk.Name}.");
    }

    /// <summary>The proxy's progress (JSON) as the disk's progress here.</summary>
    private sealed class ProxyProgress(IProgress<DiskBackupProgress> target) : IProgress<string>
    {
        public void Report(string value)
        {
            try
            {
                target.Report(JsonSerializer.Deserialize<DiskBackupProgress>(value, HostedDiskBackup.Json));
            }
            catch (JsonException)
            {
                // A progress line of another kind: left out.
            }
        }
    }

    private async Task<RestorePointEntity?> FindBaseAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.RestorePoints.Include(r => r.Disks).AsNoTracking()
            .Where(r => r.JobId == job.Id && r.RepositoryId == _repositoryId && r.VmNativeId == vm.NativeId && r.State == RestorePointState.Available)
            .OrderByDescending(r => r.CreatedUtc)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>When a chain starts anew on another extent: its newest restore point elsewhere, whose change tokens the new full supersedes.</summary>
    private async Task<RestorePointEntity?> FindHeadElsewhereAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var others = targets.Scope.RepositoryIds.Where(id => id != _repositoryId).ToList();
        return await db.RestorePoints.Include(r => r.Disks).AsNoTracking()
            .Where(r => r.JobId == job.Id && others.Contains(r.RepositoryId) && r.VmNativeId == vm.NativeId && r.State == RestorePointState.Available)
            .OrderByDescending(r => r.CreatedUtc)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Change tokens that name what the commit made of the snapshot (Hyper-V: the reference point the checkpoint became),
    /// which the platform knows only now: the restore point's disks get them. Its manifest keeps the tokens of the backup,
    /// which the platform still understands.
    /// </summary>
    private async Task<List<ManifestDisk>> CommittedTokensAsync(IVmBackupSession backup, Guid restorePointId, List<ManifestDisk> disks)
    {
        var changed = new List<ManifestDisk>();
        var result = disks.Select(d =>
        {
            if (d.ChangeToken is null || backup.Disks.FirstOrDefault(s => s.Key == d.Key) is not { } snapshotDisk
                || (_arrayLease?.GetNewChangeToken(snapshotDisk) ?? backup.GetNewChangeToken(snapshotDisk)) is not { } now || now == d.ChangeToken)
            {
                return d;
            }

            var updated = d with { ChangeToken = now };
            changed.Add(updated);
            return updated;
        }).ToList();
        if (changed.Count == 0)
        {
            return disks;
        }

        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
            foreach (var disk in changed)
            {
                var token = disk.ChangeToken!;
                await db.RestorePointDisks.Where(r => r.RestorePointId == restorePointId && r.DiskKey == disk.Key)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.ChangeTokenKind, token.Kind).SetProperty(r => r.ChangeTokenValue, token.Value), CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            // The restore point keeps the tokens of the backup: they still work (a Hyper-V token then finds its reference point by its RCT ids).
            _log.Warning($"The change tokens of restore point {restorePointId} could not be completed in the database ({ex.Message.TrimEnd('.')}); " +
                         "it keeps those of the backup, which still work.");
        }

        return result;
    }

    /// <summary>The previous restore point's change tokens are superseded by the new ones and can be released.</summary>
    private async Task ReleaseBaseTokensAsync(RestorePointEntity? baseline, List<ManifestDisk> disks)
    {
        if (baseline is null)
        {
            return;
        }

        var superseded = baseline.Disks.Where(d => d.ChangeTokenValue is not null && disks.All(n => n.ChangeToken?.Value != d.ChangeTokenValue)).ToList();
        if (superseded.Count == 0)
        {
            return;
        }

        await hypervisor.ReleaseChangeTokensAsync(superseded.Select(d => new ChangeToken(d.ChangeTokenKind!, d.ChangeTokenValue!)), _log, CancellationToken.None).ConfigureAwait(false);
        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
        var ids = superseded.Select(d => d.Id).ToList();
        await db.RestorePointDisks.Where(d => ids.Contains(d.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.ChangeTokenValue, (string?)null).SetProperty(d => d.ChangeTokenKind, (string?)null), CancellationToken.None)
            .ConfigureAwait(false);
    }

    /// <param name="manifestPath">Where the manifest is in its repository; null for a restore point only on tape (whose lock is not here).</param>
    internal static void ApplyManifest(RestorePointEntity entity, RestorePointManifest manifest, string? manifestPath)
    {
        entity.State = RestorePointState.Available;
        entity.ImmutableUntilUtc = manifestPath is null ? null : manifest.ImmutableUntilUtc;
        entity.Kind = manifest.Kind;
        entity.CreatedUtc = manifest.CreatedUtc;
        entity.VmName = manifest.Vm.Name;
        entity.Vm = manifest.Vm;
        entity.ManifestPath = manifestPath;
        entity.Consistency = manifest.Consistency;
        entity.ConsistencyReason = manifest.ConsistencyReason;
        entity.ConsistencyWarning = manifest.ConsistencyWarning ?? RestorePointConsistency.IsWarning(manifest.ConsistencyReason);
        entity.ObjectKind = manifest.Kubernetes switch
        {
            null when manifest.Source.Provider == HypervisorKind.Computers => RestorePointObjectKinds.Computer,
            null => RestorePointObjectKinds.Vm,
            { ClusterScope: true } => RestorePointObjectKinds.KubernetesCluster,
            _ => RestorePointObjectKinds.KubernetesNamespace,
        };
        if (string.IsNullOrEmpty(entity.PlatformId) && !string.IsNullOrEmpty(manifest.Source.PlatformId))
        {
            // A cluster's session learns its platform id (kube-system's uid) only when the backup begins.
            entity.PlatformId = manifest.Source.PlatformId;
        }
        entity.SqlDatabaseCount = manifest.SqlDatabaseCount ?? (manifest.Guest is null ? 0 : null);
        entity.SqlUserDatabaseCount = manifest.SqlUserDatabaseCount ?? (manifest.Guest is null ? 0 : null);
        entity.SqlConsistentCount = manifest.SqlUserDatabaseCount is null ? entity.SqlUserDatabaseCount : manifest.SqlConsistentCount;
        entity.DomainController = manifest.DomainController ?? (manifest.Guest is null ? false : null);
        entity.AdDomain = manifest.AdDomain;
        entity.SqlBackupSetsRecorded = manifest.SqlSnapshot is null ? true : null;
        entity.LogicalBytes = manifest.Disks.Sum(d => d.CapacityBytes) + manifest.FileTrees.Sum(t => t.Stats.Bytes);
        entity.NewStoredBytes = manifest.AllImages.Sum(d => d.Stats.NewStoredBytes) + manifest.FileTrees.Sum(t => t.Stats.NewStoredBytes);
        entity.MemoryImageBytes = manifest.Memory?.CapacityBytes;
        entity.Disks = manifest.Disks.Select(d => new RestorePointDisk
        {
            RestorePointId = entity.Id,
            DiskKey = d.Key,
            SourceDiskId = d.SourceDiskId,
            Name = d.Name,
            CapacityBytes = d.CapacityBytes,
            StorageId = d.StorageId,
            StorageName = d.StorageName,
            Mode = d.Stats.Mode,
            FullReason = d.Stats.FullReason,
            ChangeTokenKind = d.ChangeToken?.Kind,
            ChangeTokenValue = d.ChangeToken?.Value,
            ReadBytes = d.Stats.ReadBytes,
            NewStoredBytes = d.Stats.NewStoredBytes,
        }).Concat(manifest.FileTrees.Select(t => new RestorePointDisk
        {
            RestorePointId = entity.Id,
            DiskKey = t.Key,
            SourceDiskId = t.Key,
            Name = t.Name,
            Kind = RestorePointDiskKinds.FileTree,
            CapacityBytes = t.Stats.Bytes,
            Mode = DiskBackupMode.Full,
            ReadBytes = t.Stats.ReadBytes,
            NewStoredBytes = t.Stats.NewStoredBytes,
            FileCount = t.Stats.Files,
            IssueCount = t.Stats.Issues,
        })).ToList();
    }

    private async Task RemoveRestorePointAsync(Guid restorePointId, bool created)
    {
        if (!created)
        {
            return;
        }

        await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
        await db.RestorePoints.Where(r => r.Id == restorePointId && r.State == RestorePointState.Creating).ExecuteDeleteAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private Task FinishTaskAsync(SessionState state, string? error, Guid? restorePointId, bool offline = false) =>
        tracker.UpdateTaskAsync(taskId, t =>
        {
            t.State = state;
            t.EndedUtc = time.GetUtcNow();
            t.Error = error;
            t.Offline = offline;
            t.RestorePointId = restorePointId;
            t.ReadBytes = Interlocked.Read(ref _readBytes);
            t.TransferredBytes = Interlocked.Read(ref _storedBytes);
            t.Metrics = CurrentMetrics() with { CurrentBytesPerSecond = 0 };
            if (state is SessionState.Succeeded or SessionState.Warning)
            {
                t.Progress = 100;
            }
        }, CancellationToken.None);

    private void ReportProgress(SnapshotDisk disk, string key, DiskBackupProgress progress)
    {
        var now = time.GetUtcNow();
        var fraction = progress.TotalChunks == 0 ? 1 : progress.ProcessedChunks / (double)progress.TotalChunks;
        var counters = progress.Counters;
        UpdateDisk(disk.Key, d => d with { State = "Running", Metrics = ToMetrics(counters) });
        lock (_metricsLock)
        {
            if (_flows.TryGetValue(disk.Key, out var flow))
            {
                flow.Report(counters.ReadBytes, counters.StoredBytes);
                flow.ReportLoads(counters.SourceLoad, counters.ProcessingLoad, counters.TargetLoad);
            }
        }

        _log.Info(
            $"{DiskNoun} {disk.Name}: {fraction:P0} · read {Format(counters.ReadBytes)} at {MetricsText.Rate(counters.Elapsed.TotalSeconds > 0 ? counters.ReadBytes / counters.Elapsed.TotalSeconds : 0)} · stored {Format(counters.StoredBytes)}",
            key);
        lock (_metricsLock)
        {
            if (now - _lastProgress < TimeSpan.FromSeconds(2) && progress.ProcessedChunks != progress.TotalChunks)
            {
                return;
            }

            _lastProgress = now;
        }

        _ = UpdateProgressAsync();
    }

    /// <summary>
    /// Statistics of the whole VM: the disks combined, rates over the wall time of the disk transfers (disks may run in
    /// parallel), plus the current read rate.
    /// </summary>
    private TransferMetricsDto CurrentMetrics()
    {
        lock (_metricsLock)
        {
            var disks = _diskMetrics.ToList();
            var seconds = _transferStarted is { } started ? ((_transferEnded ?? time.GetUtcNow()) - started).TotalSeconds : 0;
            var combined = TransferMetricsDto.Combine(disks.Select(d => d.Metrics), seconds);
            return combined with { Disks = disks, CurrentBytesPerSecond = _rate.Current };
        }
    }

    private void UpdateDisk(string key, Func<DiskMetricsDto, DiskMetricsDto> update)
    {
        lock (_metricsLock)
        {
            var index = _diskMetrics.FindIndex(d => d.Key == key);
            if (index >= 0)
            {
                _diskMetrics[index] = update(_diskMetrics[index]);
            }
        }
    }

    private void MarkRunningDisks(string state)
    {
        lock (_metricsLock)
        {
            _diskMetrics = _diskMetrics.Select(d => d.State == "Running" ? d with { State = state } : d).ToList();
        }
    }

    private static TransferMetricsDto ToMetrics(DiskBackupCounters c) => new()
    {
        TotalBytes = c.CapacityBytes,
        ProcessedBytes = c.ProcessedBytes,
        ReadBytes = c.ReadBytes,
        UnchangedBytes = c.UnchangedBytes,
        ZeroBytes = c.ZeroBytes,
        DedupedBytes = c.DedupedBytes,
        NewDataBytes = c.NewDataBytes,
        StoredBytes = c.StoredBytes,
        Seconds = Math.Round(c.Elapsed.TotalSeconds, 3),
        SourceLoad = c.SourceLoad,
        ProcessingLoad = c.ProcessingLoad,
        TargetLoad = c.TargetLoad,
    };

    private async Task UpdateProgressAsync()
    {
        try
        {
            var metrics = CurrentMetrics();
            _rate.Sample(time.GetUtcNow(), metrics.ReadBytes);
            metrics = metrics with { CurrentBytesPerSecond = _rate.Current };
            var overall = Math.Min(99.0, metrics.ProcessedBytes * 100.0 / _totalBytes);
            await tracker.UpdateTaskAsync(taskId, t =>
            {
                t.Progress = Math.Round(overall, 1);
                t.ReadBytes = metrics.ReadBytes;
                t.TransferredBytes = metrics.StoredBytes;
                t.Metrics = metrics;
            }).ConfigureAwait(false);
            await tracker.RollUpAsync(session.Id).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or Npgsql.NpgsqlException)
        {
            logger.LogDebug(ex, "Progress update failed");
        }
    }

    internal static string Format(long bytes) => bytes switch
    {
        >= 1L << 40 => (bytes / (double)(1L << 40)).ToString("0.0 TB", CultureInfo.CurrentCulture),
        >= 1L << 30 => (bytes / (double)(1L << 30)).ToString("0.0 GB", CultureInfo.CurrentCulture),
        >= 1L << 20 => (bytes / (double)(1L << 20)).ToString("0.0 MB", CultureInfo.CurrentCulture),
        _ => (bytes / 1024.0).ToString("0.0 KB", CultureInfo.CurrentCulture),
    };

    private sealed class Progress(VmBackupTask owner, SnapshotDisk disk, string key) : IProgress<DiskBackupProgress>
    {
        public void Report(DiskBackupProgress value) => owner.ReportProgress(disk, key, value);
    }
}

/// <summary>Picks the extent for each VM of a backup session (or the standalone repository), under the chain's lease.</summary>
internal sealed class ChainTargets(ScaleOut.RepositoryScope scope, ScaleOut.RepositoryPlacement placement, ScaleOut.ChainLocks locks, RepositoryManager repositories)
{
    public ScaleOut.RepositoryScope Scope => scope;

    /// <summary>A task slot of the repository a disk is written into (see <see cref="RepositoryManager.AcquireTaskSlotAsync"/>).</summary>
    public Task<IDisposable> TaskSlotAsync(Guid repositoryId, Action<string> waiting, CancellationToken cancellationToken) =>
        repositories.AcquireTaskSlotAsync(repositoryId, waiting, cancellationToken);

    public async Task<ChainTarget> AcquireAsync(BackupJob job, BackupJobObject vm, IOperationLog log, CancellationToken cancellationToken)
    {
        var lease = await locks.For(job.Id, vm.NativeId)
            .AcquireAsync($"Backup of {vm.CachedName}", holder => log.Info($"Waiting for '{holder}' of this chain to finish."), cancellationToken)
            .ConfigureAwait(false);
        try
        {
            var target = await placement.ForBackupAsync(scope, job, vm.NativeId, vm.CachedName, log, cancellationToken).ConfigureAwait(false);
            try
            {
                return new ChainTarget(target, await repositories.GetAsync(target.RepositoryId, cancellationToken).ConfigureAwait(false), lease);
            }
            catch
            {
                target.Reservation.Dispose();
                throw;
            }
        }
        catch
        {
            await lease.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}

/// <summary>The extent of a VM's backup attempt, its reservation and the chain's lease; disposing releases both.</summary>
internal sealed class ChainTarget(ScaleOut.PlacementTarget target, IBackupRepository repository, IAsyncDisposable lease) : IAsyncDisposable
{
    public ScaleOut.PlacementTarget Target => target;

    public IBackupRepository Repository => repository;

    public async ValueTask DisposeAsync()
    {
        target.Reservation.Dispose();
        await lease.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>A VM that waits for nothing (tests that run one VM task on its own).</summary>
internal sealed class NoPhases : VmPhases
{
    public override Task EnterAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override void Dispose()
    {
    }
}

