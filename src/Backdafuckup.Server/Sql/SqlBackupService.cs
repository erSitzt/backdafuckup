using System.Collections.Concurrent;
using System.Globalization;
using Backdafuckup.Agent.Protocol;
using Backdafuckup.Contracts;
using Backdafuckup.Core.Operations;
using Backdafuckup.Core.Repository;
using Backdafuckup.Server.Agents;
using Backdafuckup.Server.Api;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Backdafuckup.Server.Sql;

public sealed class SqlBackupOptions
{
    public TimeSpan TickInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>VMs whose SQL Server backups run at the same time (over all jobs).</summary>
    public int MaxParallelVms { get; set; } = 8;

    /// <summary>How long a log or full backup waits in the agent for the instance (the snapshot suspend holds it).</summary>
    public TimeSpan LaneLockWait { get; set; } = TimeSpan.FromMinutes(2);

    public TimeSpan LogJobTimeout { get; set; } = TimeSpan.FromHours(2);

    public TimeSpan FullJobTimeout { get; set; } = TimeSpan.FromHours(24);

    /// <summary>A scheduled full or system backup missed by more than this (server down) waits for its next time.</summary>
    public TimeSpan MisfireGrace { get; set; } = TimeSpan.FromHours(12);

    /// <summary>
    /// After the server starts, a due run waits this long for its VM's agent to connect again before it reports the agent
    /// offline (the agents reconnect within seconds; the run that catches up should not find them all "offline").
    /// </summary>
    public TimeSpan AgentReconnectGrace { get; set; } = TimeSpan.FromMinutes(2);
}

/// <summary>
/// Runs the SQL Server backups of jobs with <see cref="SqlBackupSettings.Enabled"/> in their VMs: log backups every
/// interval, native and system fulls on their schedules, a native full at once for a database whose chain broke or
/// never started. One session per job and day collects the runs. After each run the chain watch updates the SQL
/// catalog's chain state and warns about gaps, other tools' backups, SIMPLE recovery and the RPO.
/// </summary>
public sealed class SqlBackupService(
    IDbContextFactory<AppDbContext> dbFactory,
    AgentService agents,
    AgentRegistry registry,
    SqlJobs jobs,
    RepositoryManager repositories,
    CredentialProtector protector,
    SessionTracker tracker,
    SessionEventWriter events,
    SessionQueue queue,
    IOptions<SqlBackupOptions> options,
    IOptions<EngineOptions> engine,
    TimeProvider time,
    ILogger<SqlBackupService> logger,
    ScaleOut.RepositoryPlacement placement) : BackgroundService
{
    private readonly ConcurrentDictionary<(Guid Job, string Vm), Task> _running = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _sessionLocks = new();

    /// <summary>Per day session: the runs of all its VMs that started in the same minute, summed for the summary.</summary>
    private readonly ConcurrentDictionary<Guid, (string Slot, int Vms, int Logs, int Fulls, long Bytes)> _slotTotals = new();
    private readonly ConcurrentDictionary<(Guid Job, string Vm), DateOnly> _retained = new();
    private readonly DateTimeOffset _startedUtc = time.GetUtcNow();
    private SemaphoreSlim? _slots;

    /// <summary>The worst of the states (Failed over Warning over Succeeded); Running while one still runs.</summary>
    public static SessionState Worst(IEnumerable<SessionState> states)
    {
        var all = states.ToList();
        return all.Contains(SessionState.Running) ? SessionState.Running
            : all.Contains(SessionState.Failed) ? SessionState.Failed
            : all.Contains(SessionState.Warning) || all.Contains(SessionState.Stopped) ? SessionState.Warning
            : SessionState.Succeeded;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _slots = new SemaphoreSlim(Math.Max(1, options.Value.MaxParallelVms));
        using var timer = new PeriodicTimer(options.Value.TickInterval, time);
        try
        {
            do
            {
                try
                {
                    await TickAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Scheduling the SQL Server backups failed; tried again at the next tick.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }

        await Task.WhenAll(_running.Values).ConfigureAwait(false);
    }

    /// <summary>Waits until the runs started so far have finished (tests).</summary>
    public Task WaitIdleAsync() => Task.WhenAll(_running.Values);

    /// <summary>The SQL Server backup run of a VM of a job in progress, if any (a scale-out move waits for it before moving what it wrote).</summary>
    public Task? RunningFor(Guid jobId, string vmNativeId) => _running.TryGetValue((jobId, vmNativeId), out var run) ? run : null;

    /// <summary>Starts the runs that are due (also called by tests).</summary>
    public async Task TickAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var due = await db.Jobs.AsNoTracking().Include(j => j.Objects).Include(j => j.Connection)
            .Where(j => j.Enabled).Where(JobVmSettings.MayHaveSqlLogBackups)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var states = await db.SqlBackupSchedules.ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var job in due)
        {
            foreach (var vm in job.SqlLogBackupVms())
            {
                var state = states.FirstOrDefault(s => s.JobId == job.Id && s.VmNativeId == vm.NativeId);
                if (state is null)
                {
                    // First contact: the log backups start at once (a database without chain gets its full then).
                    state = new SqlBackupScheduleEntity
                    {
                        JobId = job.Id,
                        VmNativeId = vm.NativeId,
                        NextLogUtc = now,
                        NextFullUtc = ScheduleCalculator.Next(job.SqlBackup.FullSchedule, now),
                        NextSystemUtc = ScheduleCalculator.Next(job.SqlBackup.SystemSchedule, now),
                    };
                    db.SqlBackupSchedules.Add(state);
                    states.Add(state);
                }

                var work = new Work(
                    Log: state.NextLogUtc is { } log && log <= now,
                    Full: state.NextFullUtc is { } full && full <= now && now - full <= options.Value.MisfireGrace,
                    System: state.NextSystemUtc is { } system && system <= now && now - system <= options.Value.MisfireGrace);
                SkipMissed(job, state, now);
                if (!work.Any || _running.ContainsKey((job.Id, vm.NativeId)))
                {
                    continue;
                }

                if (now - _startedUtc < options.Value.AgentReconnectGrace && !await AgentOnlineAsync(vm.NativeId, cancellationToken).ConfigureAwait(false))
                {
                    // The server has just started and the agent has not connected again yet: the run stays due.
                    continue;
                }

                var key = (job.Id, vm.NativeId);
                var run = RunGuardedAsync(job, vm, work, cancellationToken);
                _running[key] = run;
                _ = run.ContinueWith(_ => _running.TryRemove(key, out var _), TaskScheduler.Default);
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> AgentOnlineAsync(string vmNativeId, CancellationToken cancellationToken) =>
        await agents.FindForVmAsync(vmNativeId, cancellationToken).ConfigureAwait(false) is { } agent && agents.IsOnline(agent.Id);

    /// <summary>A full or system backup missed by more than the grace waits for its next time.</summary>
    private void SkipMissed(BackupJob job, SqlBackupScheduleEntity state, DateTimeOffset now)
    {
        if (state.NextFullUtc is { } full && now - full > options.Value.MisfireGrace)
        {
            state.NextFullUtc = ScheduleCalculator.Next(job.SqlBackup.FullSchedule, now);
        }

        if (state.NextSystemUtc is { } system && now - system > options.Value.MisfireGrace)
        {
            state.NextSystemUtc = ScheduleCalculator.Next(job.SqlBackup.SystemSchedule, now);
        }
    }

    private async Task RunGuardedAsync(BackupJob job, BackupJobObject vm, Work work, CancellationToken cancellationToken)
    {
        await Task.Yield();
        await _slots!.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RunAsync(job, vm, work, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The SQL Server backups of {Vm} in job {Job} failed unexpectedly.", vm.CachedName, job.Name);
        }
        finally
        {
            _slots.Release();
        }
    }

    /// <summary>One run for one VM: log backups, then the fulls that are due or needed.</summary>
    public async Task RunAsync(BackupJob job, BackupJobObject vm, Work work, CancellationToken cancellationToken)
    {
        var started = time.GetUtcNow();
        var (sessionId, taskId, previous) = await OpenDayAsync(job, vm, started, cancellationToken).ConfigureAwait(false);
        var log = events.CreateLog(sessionId, taskId, vm.CachedName);
        var run = new RunOutcome();
        try
        {
            await RunCoreAsync(job, vm, work, sessionId, log, run, cancellationToken).ConfigureAwait(false);
        }
        catch (SqlJobLostException ex)
        {
            run.Warn($"The agent in {run.Host ?? vm.CachedName} restarted during the {ex.Kind} job (service restart, crash or VM reboot). " +
                "Backup files it finished stay queued in the VM and are sent first with the next run; a backup it was writing is checked against msdb then.");
        }
        catch (TimeoutException)
        {
            run.Fail("The agent did not finish the SQL Server backups in time; files it wrote stay queued in the VM.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            run.Fail(ex.Message);
        }
        finally
        {
            // The session log gets one line per run and its warnings; all lines go to the run (the run list shows them).
            if (run.Compact() is { } line)
            {
                log.Write(LogSeverity.Info, line);
            }

            foreach (var (severity, message) in run.Lines.Where(l => l.Severity != LogSeverity.Info))
            {
                log.Write(severity, message);
            }

            await events.FlushAsync().ConfigureAwait(false);
            await SaveRunAsync(job, vm, sessionId, started, run).ConfigureAwait(false);
            await ScheduleNextAsync(job, vm, work, started, run, CancellationToken.None).ConfigureAwait(false);
            await CloseDayAsync(job, sessionId, taskId, previous, started, run, CancellationToken.None).ConfigureAwait(false);

            // New SQL Server backups: immediate copy jobs that copy them run next.
            if (run.Logs + run.Fulls > 0)
            {
                await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
                await Copy.CopyTriggers.SqlBackupsCommittedAsync(db, job.Id, DateTimeOffset.UtcNow, CancellationToken.None).ConfigureAwait(false);
            }
        }

        if (_retained.TryGetValue((job.Id, vm.NativeId), out var day) && day == DateOnly.FromDateTime(started.UtcDateTime))
        {
            return;
        }

        try
        {
            await ApplyRetentionAsync(job.Id, vm.NativeId, CancellationToken.None).ConfigureAwait(false);
            _retained[(job.Id, vm.NativeId)] = DateOnly.FromDateTime(started.UtcDateTime);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or DbUpdateException)
        {
            logger.LogWarning(ex, "Removing old SQL Server backups of {Vm} failed; tried again with the next run.", vm.CachedName);
        }
    }

    private async Task RunCoreAsync(BackupJob job, BackupJobObject vm, Work work, Guid sessionId, IOperationLog log, RunOutcome run, CancellationToken cancellationToken)
    {
        var agent = await agents.FindForVmAsync(vm.NativeId, cancellationToken).ConfigureAwait(false);
        if (agent is null)
        {
            run.Warn($"No agent runs in {vm.CachedName}: SQL Server backups need the agent in the VM. Install it (Agents) or turn on guest processing with an account to install it.");
            return;
        }

        var host = $"{agent.HostName} ({agent.IpAddresses ?? agent.RemoteAddress ?? "address unknown"})";
        run.Host = host;
        if (!agents.IsOnline(agent.Id))
        {
            run.Warn($"The agent in {host} is offline (last contact {agent.LastContactUtc:yyyy-MM-dd HH:mm} UTC): no SQL Server backups now. The log chain stays intact; the next run catches up.");
            return;
        }

        if (!registry.HasCapability(agent.Id, AgentProtocol.CapabilitySqlBackupChain))
        {
            run.Warn($"The agent in {host} is too old for SQL Server log backups; it updates itself when it is idle.");
            return;
        }

        var settings = job.SettingsFor(vm, engine.Value.CheckpointWithVss);
        var account = await SqlEndpoints.AccountAsync(settings.SqlCredentialId, dbFactory, protector, cancellationToken).ConfigureAwait(false);
        if (account is null)
        {
            run.Fail("Neither the job nor the VM has a SQL Server account for the backups (the job's guest processing settings, or the VM's settings in the job).");
            return;
        }

        // The VM's chain's extent of a scale-out repository (or the repository itself).
        var scope = await placement.ScopeAsync(job.RepositoryId, cancellationToken).ConfigureAwait(false);
        var (repositoryId, _) = await placement.ForSqlAsync(scope, job, vm.NativeId, cancellationToken).ConfigureAwait(false);
        var repository = await repositories.GetAsync(repositoryId, cancellationToken).ConfigureAwait(false);
        var source = new ManifestSource(job.Connection.Kind, job.Connection.PlatformId ?? job.ConnectionId.ToString(), vm.NativeId, vm.CachedName, null);
        var context = new RunContext(job, vm, settings, agent.Id, host, account, repository, repositoryId, source, sessionId, log, run);

        if (work.Log)
        {
            await LogBackupsAsync(context, cancellationToken).ConfigureAwait(false);
        }

        if (work.Full)
        {
            var databases = await ScheduledFullDatabasesAsync(context, cancellationToken).ConfigureAwait(false);
            if (databases.Count == 0)
            {
                run.Info("Scheduled full backup: no database needs one (their base is the SQL Server snapshot of the image backup).");
            }
            else
            {
                await FullBackupsAsync(context, databases, system: false, "scheduled", cancellationToken).ConfigureAwait(false);
            }
        }

        if (work.System)
        {
            await FullBackupsAsync(context, [], system: true, "scheduled", cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task LogBackupsAsync(RunContext context, CancellationToken cancellationToken)
    {
        var settings = context.Job.SqlBackup;
        DateTimeOffset since;
        List<string>? withBase = null;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            since = await db.SqlBackupSchedules.Where(s => s.JobId == context.Job.Id && s.VmNativeId == context.Vm.NativeId)
                .Select(s => s.ForeignCheckedUtc).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) ?? time.GetUtcNow().AddDays(-1);

            // The databases we hold a full backup of: one with a log chain that is not among them (a restored copy) gets its
            // full backup first instead of a log backup that nothing restorable continues.
            if (settings.FullOnChainBreak)
            {
                withBase = await db.SqlDatabases
                    .Where(d => d.PlatformId == context.Source.PlatformId && d.VmNativeId == context.Vm.NativeId)
                    .Where(d => db.SqlBackupSets.Any(s => s.SqlDatabaseId == d.Id && s.CopyJobId == null && (s.Kind == SqlBackupSetKind.SnapshotFull || s.Kind == SqlBackupSetKind.NativeFull)))
                    .Select(d => d.Instance + "\\" + d.Name)
                    .Distinct()
                    .ToListAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        var request = new SqlJobRequest
        {
            Kind = SqlJobKinds.LogBackup,
            Account = context.Account,
            BackupJobId = context.Job.Id,
            SessionId = context.SessionId,
            ExcludedDatabases = [.. context.Settings.SqlExcludedDatabases],
            FullWithoutChain = settings.FullOnChainBreak,
            DatabasesWithBase = withBase,
            ForeignSinceUtc = since.UtcDateTime,
            Folder = settings.StagingFolder,
            LockWaitMs = (int)options.Value.LaneLockWait.TotalMilliseconds,
        };
        var (result, receiver) = await RunJobAsync(context, request, options.Value.LogJobTimeout, cancellationToken).ConfigureAwait(false);
        await using (receiver)
        {
            Report(context, result, receiver, "log");
            if (result.Success)
            {
                context.Run.ForeignChecked = true;
            }

            var (broken, unbased) = await WatchChainAsync(context, result, cancellationToken).ConfigureAwait(false);
            if (broken.Count > 0 && settings.FullOnChainBreak)
            {
                await FullBackupsAsync(context, broken, system: false, "to restart the log chain", cancellationToken).ConfigureAwait(false);
            }

            if (unbased.Count > 0 && settings.FullOnChainBreak)
            {
                await FullBackupsAsync(context, unbased, system: false, "to start the log chain", cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task FullBackupsAsync(RunContext context, List<string> databases, bool system, string why, CancellationToken cancellationToken)
    {
        var request = new SqlJobRequest
        {
            Kind = SqlJobKinds.FullBackup,
            Account = context.Account,
            BackupJobId = context.Job.Id,
            SessionId = context.SessionId,
            Databases = system ? null : databases,
            SystemDatabases = system,
            Folder = context.Job.SqlBackup.StagingFolder,
            LockWaitMs = (int)options.Value.LaneLockWait.TotalMilliseconds,
        };
        context.Run.Info(system
            ? "Full backup of the system databases (master, msdb, model)."
            : $"Full backup {why}: {string.Join(", ", databases.Select(d => $"[{d}]"))}.");
        var (result, receiver) = await RunJobAsync(context, request, options.Value.FullJobTimeout, cancellationToken).ConfigureAwait(false);
        await using (receiver)
        {
            Report(context, result, receiver, system ? "system" : "full");
            if (!system && result.Success)
            {
                await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
                foreach (var outcome in result.BackupDatabases?.Where(d => d.Action == SqlBackupActions.Full) ?? [])
                {
                    var row = await DatabaseRowAsync(db, context, outcome, cancellationToken).ConfigureAwait(false);
                    SetChain(row, SqlChainState.Ok, null);
                }

                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<(SqlJobResult Result, SqlBackupReceiver Receiver)> RunJobAsync(RunContext context, SqlJobRequest request, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var receiver = new SqlBackupReceiver(
            context.Repository, context.RepositoryId, context.Source, new ManifestJob(context.Job.Id, context.Job.Name), context.SessionId, dbFactory, time);
        try
        {
            var result = await jobs.RunAsync(context.AgentId, request, timeout, cancellationToken, receiver).ConfigureAwait(false);
            return (result, receiver);
        }
        catch
        {
            await receiver.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Why the newest log backup does not continue the chain, from it and the log backup before it: a restore over the
    /// database (a new recovery fork, or a log that starts before the previous one ended), or log backups missing in
    /// between (another tool's, or a switch to SIMPLE and back).
    /// </summary>
    internal static string BreakReason(IReadOnlyList<SqlBackupSetEntity> sets, SqlBackupSetEntity newest, TimeZoneInfo zone)
    {
        string At(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        var previous = sets.Where(s => s.Kind == SqlBackupSetKind.Log && s.Id != newest.Id && s.FinishUtc <= newest.FinishUtc).MaxBy(s => s.FinishUtc);
        if (previous is null)
        {
            return "no full backup is continued by the log backups";
        }

        var newFork = newest.ForkPointLsn is not null
            || (previous.LastRecoveryForkGuid is { } before && newest.FirstRecoveryForkGuid is { } after && before != after)
            || newest.FirstLsn < previous.LastLsn;
        return newFork
            ? $"the database was restored over after the log backup of {At(previous.FinishUtc)} (a new recovery fork, e.g. an overwrite); the full backup taken now starts a new chain"
            : $"log backups are missing between {At(previous.FinishUtc)} and {At(newest.StartUtc)} (another tool took a log backup, or the database was switched to SIMPLE and back); the full backup taken now starts a new chain";
    }

    /// <summary>Keeps the run for the run list of its day session (a failure here costs the list entry, not the run).</summary>
    private async Task SaveRunAsync(BackupJob job, BackupJobObject vm, Guid sessionId, DateTimeOffset started, RunOutcome run)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
            db.SqlBackupRuns.Add(new SqlBackupRunEntity
            {
                SessionId = sessionId,
                JobId = job.Id,
                VmNativeId = vm.NativeId,
                VmName = vm.CachedName,
                StartedUtc = started,
                EndedUtc = time.GetUtcNow(),
                State = run.State,
                Logs = run.Logs,
                Fulls = run.Fulls,
                Bytes = run.Bytes,
                NewStoredBytes = run.NewStoredBytes,
                Message = run.Lines.LastOrDefault(l => l.Severity != LogSeverity.Info).Message,
                Lines = [.. run.Lines.Select(l => new SqlBackupRunLine(l.Severity, l.Message))],
            });
            await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or Npgsql.NpgsqlException)
        {
            logger.LogWarning(ex, "The run of the SQL Server backups of {Vm} in job {Job} could not be kept for its run list.", vm.CachedName, job.Name);
        }
    }

    /// <summary>The job's result as log lines: what was backed up, skipped or failed, and what waits in the VM.</summary>
    private static void Report(RunContext context, SqlJobResult result, SqlBackupReceiver receiver, string kind)
    {
        var run = context.Run;
        foreach (var line in result.Log)
        {
            run.Info(line);
        }

        if (!result.Success)
        {
            run.Fail($"The {(kind == "log" ? "log" : kind == "system" ? "system database" : "full")} backups in {context.Host} failed: {result.Error}");
            return;
        }

        foreach (var failed in result.BackupDatabases?.Where(d => d.Action == SqlBackupActions.Failed) ?? [])
        {
            run.Fail($"{failed.Instance}\\{failed.Database}: {failed.Reason}");
        }

        foreach (var skipped in result.BackupDatabases?.Where(d => d.Action == SqlBackupActions.Skipped && d.Database.Length == 0) ?? [])
        {
            run.Warn($"{skipped.Instance}: {skipped.Reason}.");
        }

        var (bytes, stored) = receiver.Totals;
        run.Logs += receiver.Committed.Count(c => c.Kind == SqlBackupActions.Log);
        run.Fulls += receiver.Committed.Count(c => c.Kind != SqlBackupActions.Log);
        run.Bytes += bytes;
        run.NewStoredBytes += stored;
        run.Backups.AddRange(receiver.Committed.Select(c => (c.Kind == SqlBackupActions.Log, $"{c.Instance}\\{c.Database}")));
        if (receiver.Committed.Count > 0)
        {
            var names = receiver.Committed.GroupBy(c => c.Kind).Select(g => $"{g.Count()} {(g.Key == SqlBackupActions.Log ? "log" : g.Key == "system" ? "system database" : "full")} backup(s)");
            run.Info($"Stored {string.Join(", ", names)}: {bytes:N0} bytes, {stored:N0} bytes new in the repository.");
        }

        if (result.QueuedFiles > 0)
        {
            run.Warn($"{result.QueuedFiles} backup file(s) wait in {context.Host} for the next run (the upload or its confirmation failed).");
        }
    }

    /// <summary>
    /// Updates the chain state of every database the log job saw; returns the databases whose chain broke (they need a
    /// full backup to restart it) and those new to the backups whose log was backed up before any full of theirs (an
    /// older agent, or a restored copy that appeared meanwhile; their full backup starts the chain).
    /// </summary>
    private async Task<(List<string> Broken, List<string> Unbased)> WatchChainAsync(RunContext context, SqlJobResult result, CancellationToken cancellationToken)
    {
        var broken = new List<string>();
        var unbased = new List<string>();
        if (!result.Success || result.BackupDatabases is null)
        {
            return (broken, unbased);
        }

        var now = time.GetUtcNow();
        var interval = TimeSpan.FromMinutes(context.Settings.SqlLogIntervalMinutes);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        foreach (var outcome in result.BackupDatabases.Where(d => d.Database.Length > 0 && !IsSystem(d.Database)))
        {
            var row = await DatabaseRowAsync(db, context, outcome, cancellationToken).ConfigureAwait(false);
            row.RecoveryModel = outcome.RecoveryModel ?? row.RecoveryModel;
            var name = $"{outcome.Instance}\\{outcome.Database}";
            var foreign = (result.ForeignBackups ?? []).Where(f => f.Instance == outcome.Instance && f.Database == outcome.Database && !f.BackupSet.IsCopyOnly).ToList();
            foreach (var other in foreign.Where(f => f.BackupSet.Type != "L"))
            {
                context.Run.Warn($"{name}: another tool took a {(other.BackupSet.Type == "I" ? "differential" : "full")} backup at {Local(other.BackupSet.Finish)} to {other.BackupSet.Device ?? "an unknown device"} (backup set '{other.BackupSet.Name}'). The log chain continues; switch that backup to COPY_ONLY.");
            }

            var foreignLogs = foreign.Where(f => f.BackupSet.Type == "L").ToList();
            switch (outcome.Action)
            {
                case SqlBackupActions.Skipped when outcome.Reason?.StartsWith("SIMPLE", StringComparison.Ordinal) == true:
                    if (row.ChainState is SqlChainState.Ok or SqlChainState.Broken or SqlChainState.NoBase)
                    {
                        // It had a log chain (FULL or BULK_LOGGED): from now on there is no point-in-time restore.
                        context.Run.Warn($"{name}: switched to SIMPLE recovery; no more log backups, so it can be restored to a point in time only up to " +
                            $"{(row.LastLogUtc is { } lastLog ? TimeZoneInfo.ConvertTime(lastLog, ScheduleCalculator.FindZone(context.Job.Schedule.TimeZoneId)).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "its last log backup")}. Switch it back to FULL and the next run takes a full backup to start a new chain.");
                    }

                    SetChain(row, SqlChainState.Simple, "SIMPLE recovery: no log backups; it can be restored to the times of its full backups only.");
                    break;
                case SqlBackupActions.Skipped when outcome.Reason?.StartsWith("no log chain", StringComparison.Ordinal) == true:
                    SetChain(row, SqlChainState.NoBase, "No log chain: a full backup has to start it (turned off in the job).");
                    context.Run.Warn($"{name}: {row.ChainReason}");
                    break;
                case SqlBackupActions.Full:
                    // A new database, a restored copy or one back from SIMPLE recovery: its first full starts the chain.
                    SetChain(row, SqlChainState.Ok, null);
                    context.Run.Info($"{name}: {outcome.Reason}.");
                    break;
                case SqlBackupActions.Log:
                {
                    var sets = await db.SqlBackupSets.AsNoTracking().Where(s => s.SqlDatabaseId == row.Id && s.CopyJobId == null).ToListAsync(cancellationToken).ConfigureAwait(false);
                    var chain = new SqlChain(sets.Select(SqlChainSet.From));
                    var newest = sets.Where(s => s.Kind == SqlBackupSetKind.Log).OrderByDescending(s => s.FinishUtc).FirstOrDefault();
                    if (newest is not null && chain.Latest is { } latest && latest >= newest.FinishUtc)
                    {
                        SetChain(row, SqlChainState.Ok, null);

                        // Log backups that were too far apart (server or agent away): the chain is intact, the RPO was not met.
                        if (sets.Where(s => s.FinishUtc < newest.FinishUtc).MaxBy(s => s.FinishUtc) is { Kind: SqlBackupSetKind.Log } before
                            && newest.FinishUtc - before.FinishUtc > 2 * interval)
                        {
                            var zone = ScheduleCalculator.FindZone(context.Job.Schedule.TimeZoneId);
                            context.Run.Warn(
                                $"{name}: {(newest.FinishUtc - before.FinishUtc).TotalMinutes:0} minutes without a log backup " +
                                $"({TimeZoneInfo.ConvertTime(before.FinishUtc, zone):HH:mm} to {TimeZoneInfo.ConvertTime(newest.FinishUtc, zone):HH:mm}), more than twice the interval " +
                                $"({interval.TotalMinutes:0} min). The log chain is intact; changes in that time were only in the VM.");
                        }

                        break;
                    }

                    // New to the backups: the first log backup of a database we hold no full of and no log before (a
                    // restored copy continues the chain of the backups it came from). Not a break: its full starts the chain.
                    if (foreignLogs.Count == 0 && newest is not null && !sets.Any(s => s.Kind is SqlBackupSetKind.SnapshotFull or SqlBackupSetKind.NativeFull)
                        && !sets.Any(s => s.Kind == SqlBackupSetKind.Log && s.Id != newest.Id))
                    {
                        if (context.Job.SqlBackup.FullOnChainBreak)
                        {
                            SetChain(row, SqlChainState.NoBase, "New to the backups: its first full backup starts the chain.");
                            context.Run.Info($"{name}: new to the backups (no full backup of it is held yet): a full backup starts its chain.");
                            unbased.Add(outcome.Database);
                        }
                        else
                        {
                            SetChain(row, SqlChainState.NoBase, "No full backup of it is held: a full backup has to start its chain (turned off in the job).");
                            context.Run.Warn($"{name}: {row.ChainReason}");
                        }

                        break;
                    }

                    var reason = foreignLogs.Count > 0
                        ? $"another tool took log backup(s): {string.Join("; ", foreignLogs.Select(f => $"{Local(f.BackupSet.Finish)} to {f.BackupSet.Device ?? "an unknown device"}"))}. Turn those log backups off; only backdafuckup may back up the log"
                        : newest is null ? "no full backup is continued by the log backups" : BreakReason(sets, newest, ScheduleCalculator.FindZone(context.Job.Schedule.TimeZoneId));
                    SetChain(row, SqlChainState.Broken, $"The log chain broke: {reason}.");
                    context.Run.Warn($"{name}: {row.ChainReason}");
                    broken.Add(outcome.Database);
                    break;
                }
            }

            if (row.ChainState == SqlChainState.Ok && row.LastLogUtc is { } last && now - last > 2 * interval && outcome.Action != SqlBackupActions.Full)
            {
                context.Run.Warn($"{name}: the last log backup is from {last:yyyy-MM-dd HH:mm} UTC, more than twice the interval ({interval.TotalMinutes:0} min) ago.");
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return (broken, unbased);
    }

    /// <summary>The user databases a scheduled native full covers: all with FullForAllDatabases, else those without a snapshot base.</summary>
    private async Task<List<string>> ScheduledFullDatabasesAsync(RunContext context, CancellationToken cancellationToken)
    {
        var job = context.Job;

        // A VM backed up with memory has no SQL Server snapshot in its image backups, whatever the job's mode.
        var snapshotBase = context.Settings.SqlSnapshotBase;
        var recent = time.GetUtcNow().AddDays(-7);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var rows = await db.SqlDatabases.AsNoTracking()
            .Where(d => d.VmNativeId == context.Vm.NativeId && d.LastSeenUtc >= recent)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows
            .Where(d => !IsSystem(d.Name) && !context.Settings.SqlExcludedDatabases.Contains(d.Name, StringComparer.OrdinalIgnoreCase))
            .Where(d => job.SqlBackup.FullForAllDatabases || !snapshotBase || Major(d.ProductVersion) < 16)
            .Select(d => d.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task<SqlDatabaseEntity> DatabaseRowAsync(AppDbContext db, RunContext context, SqlBackupDatabaseOutcome outcome, CancellationToken cancellationToken) =>
        await SqlBackupCatalog.DatabaseAsync(
            db, context.Source.PlatformId, context.Vm.NativeId, context.Vm.CachedName, outcome.Instance, outcome.Database,
            Guid.TryParse(outcome.FamilyGuid, out var family) ? family : Guid.Empty, context.Job.Id, time.GetUtcNow(), cancellationToken).ConfigureAwait(false);

    private void SetChain(SqlDatabaseEntity row, SqlChainState state, string? reason)
    {
        if (row.ChainState != state)
        {
            row.ChainChangedUtc = time.GetUtcNow();
        }

        row.ChainState = state;
        row.ChainReason = reason;
        row.LastSeenUtc = time.GetUtcNow();
    }

    private async Task ScheduleNextAsync(BackupJob job, BackupJobObject vm, Work work, DateTimeOffset started, RunOutcome run, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var state = await db.SqlBackupSchedules.FirstOrDefaultAsync(s => s.JobId == job.Id && s.VmNativeId == vm.NativeId, cancellationToken).ConfigureAwait(false);
        if (state is null)
        {
            return;
        }

        var now = time.GetUtcNow();
        if (work.Log)
        {
            state.NextLogUtc = ScheduleCalculator.NextInterval(job.SettingsFor(vm).SqlLogIntervalMinutes, job.Schedule.TimeZoneId, now);
        }

        if (work.Full)
        {
            state.NextFullUtc = ScheduleCalculator.Next(job.SqlBackup.FullSchedule, now);
        }

        if (work.System)
        {
            state.NextSystemUtc = ScheduleCalculator.Next(job.SqlBackup.SystemSchedule, now);
        }

        if (run.ForeignChecked)
        {
            state.ForeignCheckedUtc = started;
        }

        state.LastRunUtc = started;
        state.LastResult = run.State switch
        {
            SessionState.Failed => SessionResult.Failed,
            SessionState.Warning => SessionResult.Warning,
            _ => SessionResult.Success,
        };
        state.LastMessage = run.Lines.LastOrDefault(l => l.Severity != LogSeverity.Info).Message;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The job's session of the day (created on the first run) and the VM's task in it, both set running.</summary>
    private async Task<(Guid SessionId, Guid TaskId, SessionState? Previous)> OpenDayAsync(BackupJob job, BackupJobObject vm, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var gate = _sessionLocks.GetOrAdd(job.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, ScheduleCalculator.FindZone(job.Schedule.TimeZoneId)).DateTime);
            var name = $"SQL Server backups – {job.Name} – {day:yyyy-MM-dd}";
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var session = await db.Sessions.Include(s => s.Tasks)
                .FirstOrDefaultAsync(s => s.Kind == SessionKind.SqlBackup && s.JobId == job.Id && s.Name == name, cancellationToken).ConfigureAwait(false);
            if (session is null)
            {
                session = new SessionEntity
                {
                    Kind = SessionKind.SqlBackup,
                    JobId = job.Id,
                    RepositoryId = job.RepositoryId,
                    Name = name,
                    TriggeredBy = "Schedule",
                    CreatedUtc = now,
                    StartedUtc = now,
                };
                db.Sessions.Add(session);
            }

            var task = session.Tasks.FirstOrDefault(t => t.ObjectNativeId == vm.NativeId);
            if (task is null)
            {
                task = new SessionTaskEntity { SessionId = session.Id, ObjectNativeId = vm.NativeId, ObjectName = vm.CachedName, State = SessionState.Queued };
                session.Tasks.Add(task);
            }

            var previous = task.State is SessionState.Queued or SessionState.Running ? (SessionState?)null : task.State;
            task.State = SessionState.Running;
            task.StartedUtc ??= now;
            task.EndedUtc = null;
            session.State = SessionState.Running;
            session.EndedUtc = null;
            session.ServerInstanceId = engine.Value.ServerInstanceId;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await tracker.UpdateSessionAsync(session.Id, _ => { }, cancellationToken).ConfigureAwait(false);
            return (session.Id, task.Id, previous);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task CloseDayAsync(BackupJob job, Guid sessionId, Guid taskId, SessionState? previous, DateTimeOffset started, RunOutcome run, CancellationToken cancellationToken)
    {
        var gate = _sessionLocks.GetOrAdd(job.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = time.GetUtcNow();
            await tracker.UpdateTaskAsync(taskId, t =>
            {
                t.State = Worst(previous is { } p ? [p, run.State] : [run.State]);
                t.EndedUtc = now;
                t.Progress = 100;
                t.TransferredBytes += run.Bytes;
                t.Error = run.State == SessionState.Succeeded ? t.Error : run.Lines.LastOrDefault(l => l.Severity != LogSeverity.Info).Message;
            }, cancellationToken).ConfigureAwait(false);

            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var states = await db.SessionTasks.Where(t => t.SessionId == sessionId).Select(t => t.State).ToListAsync(cancellationToken).ConfigureAwait(false);
            // The job's time zone, as its schedule and the console's log times. The VMs of one run (started in the same
            // minute) are summed, so the summary covers all of them, not only the VM that finished last.
            var local = TimeZoneInfo.ConvertTime(started, ScheduleCalculator.FindZone(job.Schedule.TimeZoneId)).ToString("HH:mm", CultureInfo.InvariantCulture);
            (string Slot, int Vms, int Logs, int Fulls, long Bytes) totals = _slotTotals.TryGetValue(sessionId, out var slot) && slot.Slot == local
                ? (local, slot.Vms + 1, slot.Logs + run.Logs, slot.Fulls + run.Fulls, slot.Bytes + run.Bytes)
                : (local, 1, run.Logs, run.Fulls, run.Bytes);
            _slotTotals[sessionId] = totals;
            await tracker.UpdateSessionAsync(sessionId, s =>
            {
                s.State = Worst(states);
                s.EndedUtc = s.State == SessionState.Running ? null : now;
                s.TransferredBytes += run.Bytes;
                s.Progress = 100;
                s.Summary = $"Last run {local}: {totals.Logs} log backup(s), {totals.Fulls} full backup(s), {totals.Bytes:N0} bytes" +
                    (totals.Vms > 1 ? $" ({totals.Vms} VMs)" : string.Empty) +
                    (run.State == SessionState.Succeeded ? "." : $"; {run.Lines.LastOrDefault(l => l.Severity != LogSeverity.Info).Message}");
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Removes SQL backups the VM's point-in-time window no longer needs. The window is that of its newest restore points
    /// (the job's count, not its weekly, monthly or yearly points): native and system fulls back to the oldest of them
    /// (plus the newest one before it), log backups back to the oldest kept base.
    /// </summary>
    public async Task<int> ApplyRetentionAsync(Guid jobId, string vmNativeId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var job = await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken).ConfigureAwait(false);
        if (job is null)
        {
            return 0;
        }

        var backups = await db.SqlBackups.Where(b => b.JobId == jobId && b.VmNativeId == vmNativeId && b.State == SqlBackupState.Available)
            .OrderBy(b => b.CreatedUtc).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (backups.Count == 0)
        {
            return 0;
        }

        // The newest N restore points set the window; weekly, monthly and yearly points keep only the snapshot fulls in them.
        var pointTimes = await db.RestorePoints.Where(r => r.JobId == jobId && r.VmNativeId == vmNativeId && r.State == RestorePointState.Available)
            .Select(r => r.CreatedUtc).ToListAsync(cancellationToken).ConfigureAwait(false);
        var oldestPoint = RetentionPlanner.CountWindowStart(pointTimes, job.RetentionPoints);
        var fulls = backups.Where(b => b.Kind == SqlBackupKind.Full).ToList();

        // Without restore points the newest native full is the start of the window.
        var window = oldestPoint ?? fulls.LastOrDefault()?.CreatedUtc;
        if (window is null)
        {
            return 0;
        }

        var keep = SqlRetentionWindow.Keep(backups, window.Value);

        var removed = 0;
        var touched = new HashSet<Guid>();
        // A backup that is immutable (S3 Object Lock) is removed by a run after its time.
        foreach (var backup in backups.Where(b => !keep.Contains(b.Id) && (b.ImmutableUntilUtc is not { } until || until <= DateTimeOffset.UtcNow)))
        {
            // Marked first (compare-and-set): a scale-out move cannot switch it meanwhile, and its repository is fixed.
            if (await CatalogDeletes.MarkSqlBackupAsync(db, backup.Id, cancellationToken).ConfigureAwait(false) is not { } repositoryId)
            {
                continue; // moved or deleted meanwhile: the next run decides again
            }

            try
            {
                var repository = await repositories.GetAsync(repositoryId, cancellationToken).ConfigureAwait(false);
                await repository.DeleteSqlBackupAsync(backup.Id, cancellationToken).ConfigureAwait(false);
                db.SqlBackups.Remove(backup);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                touched.Add(repositoryId);
                removed++;
            }
            catch (Exception ex) when (ex is SqlBackupPinnedException or ImmutableObjectException or IOException or UnauthorizedAccessException)
            {
                // In use by a restore, still immutable, or its repository unreachable now: removed with a later run.
                await CatalogDeletes.UnmarkSqlBackupAsync(db, backup.Id, cancellationToken).ConfigureAwait(false);
            }
        }

        foreach (var repositoryId in touched)
        {
            var name = await db.Repositories.Where(r => r.Id == repositoryId).Select(r => r.Name).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false) ?? "repository";
            try
            {
                await queue.EnqueueMaintenanceAsync(repositoryId, name, "SQL backup retention", cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                // Maintenance is queued already.
            }
        }

        return removed;
    }

    private static bool IsSystem(string database) => database is "master" or "msdb" or "model" or "tempdb";

    private static int Major(string? version) =>
        version is not null && int.TryParse(version.Split('.')[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var major) ? major : 0;

    private static string Local(string time) => $"{time.Replace('T', ' ')} (server time)";

    /// <summary>What is due for a VM.</summary>
    public sealed record Work(bool Log, bool Full, bool System)
    {
        public bool Any => Log || Full || System;
    }

    private sealed record RunContext(
        BackupJob Job, BackupJobObject Vm, Contracts.EffectiveVmSettings Settings, Guid AgentId, string Host, SqlAccount Account, IBackupRepository Repository, Guid RepositoryId, ManifestSource Source,
        Guid SessionId, IOperationLog Log, RunOutcome Run);

    /// <summary>A run's result, collected while it runs and written to the session at its end.</summary>
    private sealed class RunOutcome
    {
        public List<(LogSeverity Severity, string Message)> Lines { get; } = [];

        public SessionState State { get; private set; } = SessionState.Succeeded;

        public int Logs { get; set; }

        public int Fulls { get; set; }

        public long Bytes { get; set; }

        public long NewStoredBytes { get; set; }

        /// <summary>What was stored: log backup or not, and instance\database.</summary>
        public List<(bool Log, string Name)> Backups { get; } = [];

        public bool ForeignChecked { get; set; }

        /// <summary>The agent's host and address once known, for messages.</summary>
        public string? Host { get; set; }

        public void Info(string message) => Lines.Add((LogSeverity.Info, message));

        /// <summary>The run in one line for the session log, e.g. "4 log backup(s) (SQLEXPRESS\shop, …): 350.208 bytes, 8.453 bytes new".</summary>
        public string? Compact()
        {
            static string Names(IEnumerable<string> names)
            {
                var all = names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                return all.Count <= 8 ? string.Join(", ", all) : $"{string.Join(", ", all.Take(8))} and {all.Count - 8} more";
            }

            var parts = new List<string>();
            if (Backups.Where(b => b.Log).Select(b => b.Name).ToList() is { Count: > 0 } logs)
            {
                parts.Add($"{logs.Count} log backup(s) ({Names(logs)})");
            }

            if (Backups.Where(b => !b.Log).Select(b => b.Name).ToList() is { Count: > 0 } fulls)
            {
                parts.Add($"{fulls.Count} full backup(s) ({Names(fulls)})");
            }

            if (parts.Count > 0)
            {
                return $"{string.Join(", ", parts)}: {Bytes:N0} bytes, {NewStoredBytes:N0} bytes new in the repository.";
            }

            return State == SessionState.Succeeded ? "No database needed a backup in this run." : null;
        }

        public void Warn(string message)
        {
            Lines.Add((LogSeverity.Warning, message));
            if (State == SessionState.Succeeded)
            {
                State = SessionState.Warning;
            }
        }

        public void Fail(string message)
        {
            Lines.Add((LogSeverity.Error, message));
            State = SessionState.Failed;
        }
    }
}
