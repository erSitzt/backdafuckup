using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Engine;

/// <summary>Creates queued sessions (the database is the queue) and wakes up the session runner.</summary>
public sealed class SessionQueue(IDbContextFactory<AppDbContext> dbFactory, RunningSessions running, ILiveNotifier notifier, TimeProvider time)
{
    private readonly Channel<bool> _signal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    public ChannelReader<bool> Signal => _signal.Reader;

    public void Wake() => _signal.Writer.TryWrite(true);

    /// <param name="objects">Back up only these of the job's objects (native ids), e.g. to retry the VMs that failed; null: all.</param>
    public async Task<Guid> EnqueueBackupAsync(Guid jobId, SessionRunMode runMode, string triggeredBy, CancellationToken cancellationToken, IReadOnlyCollection<string>? objects = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var job = await db.Jobs.FindAsync([jobId], cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Job {jobId} does not exist.");
        var active = await db.Sessions.AnyAsync(
            s => s.JobId == jobId && (s.State == SessionState.Queued || s.State == SessionState.Running || s.State == SessionState.Stopping),
            cancellationToken).ConfigureAwait(false);
        if (active)
        {
            throw new InvalidOperationException($"Job '{job.Name}' is already queued or running.");
        }

        var connectionKind = await db.Connections.Where(c => c.Id == job.ConnectionId).Select(c => (Core.Hypervisor.HypervisorKind?)c.Kind).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var cluster = connectionKind == Core.Hypervisor.HypervisorKind.Kubernetes;
        var computers = connectionKind == Core.Hypervisor.HypervisorKind.Computers;
        var session = new SessionEntity
        {
            Kind = SessionKind.Backup,
            ObjectKind = cluster ? RestorePointObjectKinds.KubernetesNamespace : computers ? RestorePointObjectKinds.Computer : RestorePointObjectKinds.Vm,
            JobId = jobId,
            RepositoryId = job.RepositoryId,
            Name = objects is { Count: > 0 }
                ? $"{job.Name} ({(triggeredBy == Computers.ComputerCatchUp.Trigger ? "catch-up" : "retry")} of {objects.Count} {(cluster ? "namespace" : computers ? "computer" : "VM")}{(objects.Count == 1 ? string.Empty : "s")})"
                : job.Name,
            TriggeredBy = triggeredBy,
            RunMode = runMode,
            State = SessionState.Queued,
            CreatedUtc = time.GetUtcNow(),
            Parameters = objects is { Count: > 0 } ? JsonSerializer.Serialize(new BackupRunParameters([.. objects])) : null,
        };
        return await AddAsync(db, session, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Guid> EnqueueRestoreAsync(RestoreRequestDto request, string vmName, string triggeredBy, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var session = new SessionEntity
        {
            Kind = SessionKind.Restore,
            ObjectKind = await ObjectKindAsync(db, request.RestorePointId, cancellationToken).ConfigureAwait(false),
            Name = $"Restore {vmName}",
            TriggeredBy = triggeredBy,
            State = SessionState.Queued,
            CreatedUtc = time.GetUtcNow(),
            Parameters = JsonSerializer.Serialize(request),
        };
        return await AddAsync(db, session, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Queues a SQL publish; its repository is recorded so that the repository cannot be removed meanwhile.</summary>
    public async Task<Guid> EnqueueSqlPublishAsync(SqlPublishRequestDto request, Guid repositoryId, string vmName, string triggeredBy, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var session = new SessionEntity
        {
            Kind = SessionKind.SqlPublish,
            Name = $"Publish SQL database {request.Database} ({vmName})",
            TriggeredBy = triggeredBy,
            RepositoryId = repositoryId,
            State = SessionState.Queued,
            CreatedUtc = time.GetUtcNow(),
            Parameters = JsonSerializer.Serialize(request),
        };
        return await AddAsync(db, session, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Queues a SQL database export as .bak; its repository is recorded like for a publish.</summary>
    public async Task<Guid> EnqueueSqlExportAsync(SqlExportRequestDto request, Guid repositoryId, string vmName, string triggeredBy, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var session = new SessionEntity
        {
            Kind = SessionKind.SqlExport,
            Name = $"Export SQL database {request.Database} ({vmName}) as .bak",
            TriggeredBy = triggeredBy,
            RepositoryId = repositoryId,
            State = SessionState.Queued,
            CreatedUtc = time.GetUtcNow(),
            Parameters = JsonSerializer.Serialize(request),
        };
        return await AddAsync(db, session, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Queues a SQL database restore; its repository is recorded like for a publish.</summary>
    public async Task<Guid> EnqueueSqlRestoreAsync(SqlRestoreRequestDto request, Guid repositoryId, string vmName, string triggeredBy, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var session = new SessionEntity
        {
            Kind = SessionKind.SqlRestore,
            Name = $"Restore SQL database {request.Database} ({vmName})",
            TriggeredBy = triggeredBy,
            RepositoryId = repositoryId,
            State = SessionState.Queued,
            CreatedUtc = time.GetUtcNow(),
            Parameters = JsonSerializer.Serialize(request),
        };
        return await AddAsync(db, session, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Queues a tape library action; it waits for its drive and the robot when it runs.</summary>
    public async Task<Guid> EnqueueTapeAsync(Tape.TapeSessionRequest request, string name, string triggeredBy, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var session = new SessionEntity
        {
            Kind = SessionKind.TapeMaintenance,
            Name = name,
            TriggeredBy = triggeredBy,
            State = SessionState.Queued,
            CreatedUtc = time.GetUtcNow(),
            Parameters = JsonSerializer.Serialize(request),
        };
        return await AddAsync(db, session, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Queues a run of a tape job; refused while one of it is queued or running.</summary>
    public async Task<Guid> EnqueueTapeBackupAsync(Guid jobId, string triggeredBy, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var job = await db.TapeJobs.FindAsync([jobId], cancellationToken).ConfigureAwait(false) ?? throw new KeyNotFoundException($"Tape job {jobId} does not exist.");
        var parameters = JsonSerializer.Serialize(new Tape.TapeBackupRequest(jobId));
        if (await db.Sessions.AnyAsync(
                s => s.Kind == SessionKind.TapeBackup && s.Parameters == parameters && (s.State == SessionState.Queued || s.State == SessionState.Running || s.State == SessionState.Stopping),
                cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"Tape job '{job.Name}' is already queued or running.");
        }

        var session = new SessionEntity
        {
            Kind = SessionKind.TapeBackup,
            JobId = jobId, // the tape job: its lane and duration estimate on the home screen
            Name = job.Name,
            TriggeredBy = triggeredBy,
            State = SessionState.Queued,
            CreatedUtc = time.GetUtcNow(),
            Parameters = parameters,
        };
        return await AddAsync(db, session, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Queues a run of a backup copy job; refused while one of it is queued or running.</summary>
    public async Task<Guid> EnqueueCopyAsync(Guid copyJobId, string triggeredBy, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var job = await db.CopyJobs.FindAsync([copyJobId], cancellationToken).ConfigureAwait(false) ?? throw new KeyNotFoundException($"Copy job {copyJobId} does not exist.");
        if (await db.Sessions.AnyAsync(
                s => s.Kind == SessionKind.Copy && s.CopyJobId == copyJobId && (s.State == SessionState.Queued || s.State == SessionState.Running || s.State == SessionState.Stopping),
                cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException($"Copy job '{job.Name}' is already queued or running.");
        }

        var session = new SessionEntity
        {
            Kind = SessionKind.Copy,
            CopyJobId = copyJobId,
            RepositoryId = job.TargetRepositoryId,
            Name = job.Name,
            TriggeredBy = triggeredBy,
            State = SessionState.Queued,
            CreatedUtc = time.GetUtcNow(),
            Parameters = JsonSerializer.Serialize(new Copy.CopyRunRequest(copyJobId)),
        };
        return await AddAsync(db, session, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Queues bringing a tape copy back into a repository (recorded, so that the repository cannot be removed meanwhile).</summary>
    /// <summary>Queues a direct VM restore from a tape copy (through a cache, without a repository).</summary>
    public async Task<Guid> EnqueueTapeVmRestoreAsync(Guid copyId, RestoreRequestDto restore, string vmName, string triggeredBy, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var session = new SessionEntity
        {
            Kind = SessionKind.TapeRestore,
            Name = $"Restore {vmName} directly from tape",
            TriggeredBy = triggeredBy,
            State = SessionState.Queued,
            CreatedUtc = time.GetUtcNow(),
            Parameters = JsonSerializer.Serialize(new Tape.TapeRestoreRequest(copyId, Guid.Empty, IncludeSql: false, Vm: restore)),
        };
        return await AddAsync(db, session, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Guid> EnqueueTapeRestoreAsync(Guid copyId, Guid repositoryId, string vmName, string triggeredBy, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var session = new SessionEntity
        {
            Kind = SessionKind.TapeRestore,
            Name = $"Restore {vmName} from tape",
            TriggeredBy = triggeredBy,
            RepositoryId = repositoryId,
            State = SessionState.Queued,
            CreatedUtc = time.GetUtcNow(),
            Parameters = JsonSerializer.Serialize(new Tape.TapeRestoreRequest(copyId, repositoryId)),
        };
        return await AddAsync(db, session, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Queues a file-level restore (files and folders of one restore point to a target).</summary>
    public async Task<Guid> EnqueueFileRestoreAsync(FileRestoreRequestDto request, string vmName, string triggeredBy, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var session = new SessionEntity
        {
            Kind = SessionKind.FileRestore,
            ObjectKind = await ObjectKindAsync(db, request.RestorePointId, cancellationToken).ConfigureAwait(false),
            Name = $"Restore files {vmName}",
            TriggeredBy = triggeredBy,
            State = SessionState.Queued,
            CreatedUtc = time.GetUtcNow(),
            Parameters = JsonSerializer.Serialize(request),
        };
        return await AddAsync(db, session, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Queues a push installation of the guest agent into the given VMs.</summary>
    public async Task<Guid> EnqueueAgentDeploymentAsync(InstallAgentsDto request, string triggeredBy, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var session = new SessionEntity
        {
            Kind = SessionKind.AgentDeployment,
            Name = request.HyperVHosts is { Count: > 0 } hyperV ? $"Install host agent {string.Join(", ", hyperV.Select(h => h.Trim()))}" : (request.Vms.Count, request.Hosts?.Count ?? 0) switch
            {
                (1, 0) => $"Install agent {request.Vms[0].Name}",
                (0, 1) => $"Install agent {request.Hosts![0].Trim()}",
                (var vms, 0) => $"Install agent ({vms} VMs)",
                (0, var hosts) => $"Install agent ({hosts} computers)",
                var (vms, hosts) => $"Install agent ({vms} VMs, {hosts} computers)",
            },
            TriggeredBy = triggeredBy,
            State = SessionState.Queued,
            CreatedUtc = time.GetUtcNow(),
            Parameters = JsonSerializer.Serialize(request),
        };
        return await AddAsync(db, session, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Queues garbage collection of a repository unless one is already waiting; <paramref name="request"/> adds the
    /// conversion to pack files or restore points to delete first (also to a session that is already waiting: the
    /// requests are merged).
    /// </summary>
    public async Task<Guid> EnqueueMaintenanceAsync(Guid repositoryId, string repositoryName, string triggeredBy, CancellationToken cancellationToken, MaintenanceRequest? request = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var queued = await db.Sessions.AsNoTracking().FirstOrDefaultAsync(
                s => s.Kind == SessionKind.RepositoryMaintenance && s.RepositoryId == repositoryId && s.State == SessionState.Queued,
                cancellationToken).ConfigureAwait(false);
            if (queued is null)
            {
                break;
            }

            if (request is null)
            {
                return queued.Id;
            }

            // Compare-and-set: the session may start, be stopped or take in another request meanwhile. Only a session
            // that is still waiting with what was read gets these backups, or they would be marked for nothing.
            var before = queued.Parameters;
            var merged = MaintenanceRequest.Merge(before is { Length: > 0 } json ? JsonSerializer.Deserialize<MaintenanceRequest>(json) : null, request);
            var parameters = JsonSerializer.Serialize(merged);
            var name = merged.SessionName(repositoryName);
            if (await db.Sessions.Where(s => s.Id == queued.Id && s.State == SessionState.Queued && s.Parameters == before).ExecuteUpdateAsync(u => u
                    .SetProperty(s => s.Parameters, parameters)
                    .SetProperty(s => s.Name, name), cancellationToken).ConfigureAwait(false) == 1)
            {
                return queued.Id;
            }
        }

        var session = new SessionEntity
        {
            Kind = SessionKind.RepositoryMaintenance,
            RepositoryId = repositoryId,
            Name = request?.SessionName(repositoryName) ?? $"Maintenance {repositoryName}",
            TriggeredBy = triggeredBy,
            State = SessionState.Queued,
            CreatedUtc = time.GetUtcNow(),
            Parameters = request is null ? null : JsonSerializer.Serialize(request),
        };
        return await AddAsync(db, session, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Queues a move between the extents of a scale-out repository; one queued or running at a time per scale-out.</summary>
    public async Task<Guid> EnqueueMoveAsync(ScaleOut.RepositoryMoveRequest request, string name, string triggeredBy, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        if (await db.Sessions.AnyAsync(s => s.Kind == SessionKind.RepositoryMove && s.RepositoryId == request.ScaleOutId
                && (s.State == SessionState.Queued || s.State == SessionState.Running || s.State == SessionState.Stopping), cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("A move of this scale-out repository is queued or running already.");
        }

        var session = new SessionEntity
        {
            Kind = SessionKind.RepositoryMove,
            RepositoryId = request.ScaleOutId,
            Name = name,
            TriggeredBy = triggeredBy,
            State = SessionState.Queued,
            CreatedUtc = time.GetUtcNow(),
            Parameters = ScaleOut.RepositoryMoveRunner.Serialize(request),
        };
        return await AddAsync(db, session, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string?> ObjectKindAsync(AppDbContext db, Guid restorePointId, CancellationToken cancellationToken) =>
        await db.RestorePoints.Where(r => r.Id == restorePointId).Select(r => r.ObjectKind).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

    public async Task<bool> RequestStopAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var session = await db.Sessions.FindAsync([sessionId], cancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            return false;
        }

        if (session.State == SessionState.Queued)
        {
            // Compare-and-set: the dispatcher may be starting it right now; then it is stopped as a running session.
            var now = time.GetUtcNow();
            if (await db.Sessions.Where(s => s.Id == sessionId && s.State == SessionState.Queued).ExecuteUpdateAsync(u => u
                    .SetProperty(s => s.State, SessionState.Stopped)
                    .SetProperty(s => s.EndedUtc, now)
                    .SetProperty(s => s.Summary, "Stopped before it started."), cancellationToken).ConfigureAwait(false) == 0)
            {
                return await RequestStopAsync(sessionId, cancellationToken).ConfigureAwait(false);
            }

            // Read again: a waiting maintenance may have taken in more backups to delete until the stop.
            await db.Entry(session).ReloadAsync(cancellationToken).ConfigureAwait(false);
            if (session.Kind == SessionKind.RepositoryMaintenance
                && session.Parameters is { Length: > 0 } json
                && JsonSerializer.Deserialize<MaintenanceRequest>(json) is { } request
                && await request.ReleaseAsync(db, cancellationToken).ConfigureAwait(false) is { } released)
            {
                // The backups it was to delete were marked for it alone.
                session.Summary = $"Stopped before it started; {released}.";
            }

            if (session.Kind == SessionKind.InstantRecovery)
            {
                // Nothing was made yet; the instant recovery ends with its session (and no longer holds its restore points).
                await db.InstantRecoveries.Where(r => r.SessionId == sessionId && r.State == InstantRecoveryState.Starting)
                    .ExecuteUpdateAsync(u => u.SetProperty(r => r.State, InstantRecoveryState.Stopped).SetProperty(r => r.Message, "Stopped before it started."), cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        else if (session.State == SessionState.Running && running.RequestStop(sessionId))
        {
            session.State = SessionState.Stopping;
        }
        else
        {
            return false;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await notifier.SessionUpdatedAsync(session.ToDto()).ConfigureAwait(false);
        return true;
    }

    /// <summary>Queues an instant recovery: its session and its catalog row (state Starting) together.</summary>
    public async Task<Guid> EnqueueInstantRecoveryAsync(SessionEntity session, InstantRecoveryEntity recovery, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(recovery);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        recovery.SessionId = session.Id;
        db.InstantRecoveries.Add(recovery);
        return await AddAsync(db, session, cancellationToken).ConfigureAwait(false);
    }

    private async Task<Guid> AddAsync(AppDbContext db, SessionEntity session, CancellationToken cancellationToken)
    {
        db.Sessions.Add(session);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await notifier.SessionUpdatedAsync(session.ToDto()).ConfigureAwait(false);
        Wake();
        return session.Id;
    }
}

/// <summary>Updates session and task rows and pushes the changes to live clients.</summary>
public sealed class SessionTracker(IDbContextFactory<AppDbContext> dbFactory, ILiveNotifier notifier, TimeProvider time)
{
    /// <summary>Seconds between two samples of a running session's counters (the points of its throughput chart).</summary>
    public const int SampleSeconds = 10;

    // The second of each running session's last sample. Roll-ups of parallel VMs race for the next one: whoever swaps it in writes it.
    private readonly ConcurrentDictionary<Guid, int> _lastSample = new();

    public async Task UpdateSessionAsync(Guid sessionId, Action<SessionEntity> update, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var session = await db.Sessions.FindAsync([sessionId], cancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            return;
        }

        update(session);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        if (session.EndedUtc is not null)
        {
            _lastSample.TryRemove(sessionId, out _);
        }

        await notifier.SessionUpdatedAsync(session.ToDto()).ConfigureAwait(false);
    }

    public async Task<SessionTaskEntity> AddTaskAsync(Guid sessionId, string objectNativeId, string objectName, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var task = new SessionTaskEntity { SessionId = sessionId, ObjectNativeId = objectNativeId, ObjectName = objectName, State = SessionState.Queued };
        db.SessionTasks.Add(task);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await notifier.TaskUpdatedAsync(task.ToDto()).ConfigureAwait(false);
        return task;
    }

    public async Task UpdateTaskAsync(Guid taskId, Action<SessionTaskEntity> update, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var task = await db.SessionTasks.FindAsync([taskId], cancellationToken).ConfigureAwait(false);
        if (task is null)
        {
            return;
        }

        update(task);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await notifier.TaskUpdatedAsync(task.ToDto()).ConfigureAwait(false);
    }

    /// <summary>Recomputes session progress and byte counters from its tasks.</summary>
    public async Task RollUpAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var session = await db.Sessions.FindAsync([sessionId], cancellationToken).ConfigureAwait(false);
        if (session is null)
        {
            return;
        }

        var tasks = await db.SessionTasks.Where(t => t.SessionId == sessionId).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (tasks.Count > 0)
        {
            session.Progress = tasks.Average(t => t.Progress);
            session.ReadBytes = tasks.Sum(t => t.ReadBytes);
            session.TransferredBytes = tasks.Sum(t => t.TransferredBytes);
            if (tasks.Any(t => t.Metrics is not null))
            {
                // Session rates refer to the run time of the session (VMs may run in parallel).
                var started = session.StartedUtc ?? session.CreatedUtc;
                var seconds = Math.Max(0, ((session.EndedUtc ?? time.GetUtcNow()) - started).TotalSeconds);
                var running = tasks.Where(t => t.State == SessionState.Running).Select(t => t.Metrics);
                session.Metrics = TransferMetricsDto.Combine(tasks.Select(t => t.Metrics), seconds) with
                {
                    CurrentBytesPerSecond = running.Sum(m => m?.CurrentBytesPerSecond ?? 0),
                };
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await SampleAsync(db, session, cancellationToken).ConfigureAwait(false);
        await notifier.SessionUpdatedAsync(session.ToDto()).ConfigureAwait(false);
    }

    /// <summary>Records a running session's counters for its throughput chart, at most every <see cref="SampleSeconds"/>.</summary>
    private async Task SampleAsync(AppDbContext db, SessionEntity session, CancellationToken cancellationToken)
    {
        if (session.StartedUtc is not { } started || session.EndedUtc is not null || session.Metrics is not { } metrics)
        {
            return;
        }

        var second = (int)Math.Max(0, (time.GetUtcNow() - started).TotalSeconds);
        if (!_lastSample.TryGetValue(session.Id, out var last))
        {
            // After a server restart the samples written before it count.
            var written = await db.SessionSamples.Where(s => s.SessionId == session.Id).MaxAsync(s => (int?)s.Second, cancellationToken).ConfigureAwait(false);
            last = _lastSample.GetOrAdd(session.Id, written ?? -SampleSeconds);
        }

        if (second - last < SampleSeconds || !_lastSample.TryUpdate(session.Id, second, last))
        {
            return;
        }

        db.SessionSamples.Add(new SessionSampleEntity
        {
            SessionId = session.Id,
            Second = second,
            ProcessedBytes = metrics.ProcessedBytes,
            ReadBytes = metrics.ReadBytes,
            StoredBytes = metrics.StoredBytes,
        });
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            // A sample of this second exists already (written before a restart): the chart has its point.
        }
    }
}

/// <summary>What a backup session backs up of its job, when not all of it (a retry of the VMs that failed).</summary>
public sealed record BackupRunParameters(IReadOnlyList<string> Objects);
