using System.Text.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Server.Agents;
using Backdafuckup.Server.Api;
using Backdafuckup.Server.Arrays;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;
using Backdafuckup.Server.InstantRecovery;
using Backdafuckup.Server.Proxies;
using Backdafuckup.Server.Tape;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Home;

/// <summary>
/// The home screen's data: one section per card, each computed only when its card is asked for. Everything comes from what
/// the other pages show (sessions, schedules, restore points, repositories, proxies, storage systems, tape, agents).
/// </summary>
public sealed class HomeService(
    IDbContextFactory<AppDbContext> dbFactory,
    RepositoryManager repositoryManager,
    ScaleOut.IVolumeSpace volumes,
    ProxyAgents proxies,
    StorageSystems storageSystems,
    TapeLibraries tapeLibraries,
    TapeOperatorRequests tapeRequests,
    AgentService agents,
    AgentPackages agentPackages,
    NfsServerHost nfs,
    InstantRecovery.InstantRecoveryControl instantControl,
    Hosting.KeyRingBackup keyRing,
    TimeProvider time)
{
    /// <summary>A proxy or agent away this long is reported.</summary>
    public static readonly TimeSpan OfflineGrace = TimeSpan.FromMinutes(10);

    /// <summary>Repositories with less free space than this share are reported (a twentieth of it: an error).</summary>
    public const double LowFreeRatio = 0.15;

    /// <summary>Repositories full within this many days at their growth are reported.</summary>
    public const double FewDaysLeft = 14;

    /// <param name="administrator">The viewer is an Administrator: "Needs attention" also lists what only they can do (the key ring's export).</param>
    public async Task<HomeDto> GetAsync(IReadOnlyCollection<string> cards, bool administrator, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cards);
        var now = time.GetUtcNow();
        var want = cards.ToHashSet(StringComparer.Ordinal);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var context = new Context(db, now) { Administrator = administrator };
        var dto = new HomeDto(now);

        if (want.Contains(HomeCards.Repositories) || want.Contains(HomeCards.Kpis) || want.Contains(HomeCards.Attention))
        {
            context.Repositories = await RepositoriesAsync(db, now, cancellationToken).ConfigureAwait(false);
        }

        if (want.Contains(HomeCards.Infrastructure) || want.Contains(HomeCards.Kpis) || want.Contains(HomeCards.Attention))
        {
            context.Infrastructure = await InfrastructureAsync(context, cancellationToken).ConfigureAwait(false);
        }

        if (want.Contains(HomeCards.Kpis) || want.Contains(HomeCards.RestorePointAge) || want.Contains(HomeCards.Attention))
        {
            context.Vms = await BackupVms.ListAsync(db, new BackupVms.Filter(), now, cancellationToken).ConfigureAwait(false);
        }

        if (want.Contains(HomeCards.Kpis))
        {
            dto = dto with { Kpis = await KpisAsync(context, cancellationToken).ConfigureAwait(false) };
        }

        if (want.Contains(HomeCards.Attention))
        {
            dto = dto with { Attention = await AttentionAsync(context, cancellationToken).ConfigureAwait(false) };
        }

        if (want.Contains(HomeCards.Running))
        {
            dto = dto with { Running = await RunningAsync(db, cancellationToken).ConfigureAwait(false) };
        }

        if (want.Contains(HomeCards.Timeline))
        {
            dto = dto with { Timeline = await TimelineAsync(db, now, cancellationToken).ConfigureAwait(false) };
        }

        if (want.Contains(HomeCards.Upcoming) || want.Contains(HomeCards.Tape))
        {
            context.Planned = await ScheduleOutlook.PlannedAsync(db, now, now.AddHours(24), cancellationToken).ConfigureAwait(false);
            if (want.Contains(HomeCards.Upcoming))
            {
                dto = dto with { Upcoming = context.Planned };
            }
        }

        if (want.Contains(HomeCards.Repositories))
        {
            dto = dto with { Repositories = context.Repositories };
        }

        if (want.Contains(HomeCards.Infrastructure))
        {
            dto = dto with { Infrastructure = context.Infrastructure!.Rows };
        }

        if (want.Contains(HomeCards.Sessions))
        {
            var latest = await db.Sessions.AsNoTracking()
                .OrderByDescending(s => s.Kind == SessionKind.SqlBackup && s.EndedUtc != null ? s.EndedUtc : s.CreatedUtc).Take(10).ToListAsync(cancellationToken).ConfigureAwait(false);
            dto = dto with { Sessions = [.. latest.Select(s => s.ToDto())] };
        }

        if (want.Contains(HomeCards.RestorePointAge))
        {
            dto = dto with { RestorePointAge = RestorePointAge([.. context.Vms!.Where(v => v.PlatformId is null)], now) };
        }

        if (want.Contains(HomeCards.InstantRecoveries))
        {
            dto = dto with { InstantRecoveries = await ActiveInstantRecoveriesAsync(db, cancellationToken).ConfigureAwait(false) };
        }

        if (want.Contains(HomeCards.StorageSnapshots))
        {
            dto = dto with { StorageSnapshots = context.StorageSystems ?? await storageSystems.ListAsync(cancellationToken).ConfigureAwait(false) };
        }

        if (want.Contains(HomeCards.Tape))
        {
            dto = dto with { Tape = await TapeAsync(db, context.Planned!, cancellationToken).ConfigureAwait(false) };
        }

        if (want.Contains(HomeCards.Sql))
        {
            dto = dto with { Sql = await SqlAsync(db, now, cancellationToken).ConfigureAwait(false) };
        }

        return dto;
    }

    /// <summary>What several sections share, read once per request.</summary>
    private sealed class Context(AppDbContext db, DateTimeOffset now)
    {
        public AppDbContext Db { get; } = db;

        public DateTimeOffset Now { get; } = now;

        public bool Administrator { get; init; }

        public List<HomeRepositoryDto>? Repositories { get; set; }

        public InfrastructureState? Infrastructure { get; set; }

        public List<BackupVmDto>? Vms { get; set; }

        public List<HomePlannedDto>? Planned { get; set; }

        public IReadOnlyList<StorageSystemDto>? StorageSystems { get; set; }
    }

    private sealed record InfrastructureState(
        List<HomeInfraRowDto> Rows,
        IReadOnlyList<HypervisorConnection> Connections,
        IReadOnlyList<ProxyDto> Proxies,
        IReadOnlyList<StorageSystemDto> StorageSystems,
        IReadOnlyList<TapeLibraryDto> Libraries,
        IReadOnlyList<(string Name, bool Online, bool UpToDate, DateTimeOffset LastContactUtc)> Agents);

    private async Task<HomeKpisDto> KpisAsync(Context context, CancellationToken cancellationToken)
    {
        var db = context.Db;
        var since = context.Now.AddHours(-24);

        // Each VM by its latest result in the backups of the last 24 hours, and the VMs of running backups.
        var tasks = await db.SessionTasks.AsNoTracking()
            .Where(t => db.Sessions.Any(s => s.Id == t.SessionId && s.Kind == SessionKind.Backup
                                              && (s.EndedUtc >= since || s.State == SessionState.Running || s.State == SessionState.Queued || s.State == SessionState.Stopping)))
            .Select(t => new { t.ObjectNativeId, t.State, t.StartedUtc, t.EndedUtc })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var latest = tasks.GroupBy(t => t.ObjectNativeId).Select(g => g.OrderByDescending(t => t.EndedUtc ?? DateTimeOffset.MaxValue).ThenByDescending(t => t.StartedUtc).First().State).ToList();
        var vms = await db.Inventory.AsNoTracking().Where(i => i.Kind == InventoryKind.Vm).Select(i => i.NativeId).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false);
        var protectedVms = (await db.RestorePoints.AsNoTracking().Where(r => r.State == RestorePointState.Available).Select(r => r.VmNativeId).Distinct()
            .ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);

        var withPoint = context.Vms!.Where(v => v.PlatformId is null && v.Latest is not null).ToList(); // VMs; namespaces have their own clusters
        var oldest = withPoint.MinBy(v => v.Latest!.CreatedUtc);
        var repositories = context.Repositories!;
        var fullest = repositories.Where(r => r.TotalBytes > 0).MaxBy(r => 1 - ((double)r.FreeBytes / r.TotalBytes));
        var infra = context.Infrastructure!.Rows;
        var down = infra.FirstOrDefault(r => r.State == "error") ?? infra.FirstOrDefault(r => r.State == "warning");
        return new HomeKpisDto(
            latest.Count(s => s == SessionState.Succeeded),
            latest.Count(s => s == SessionState.Warning),
            latest.Count(s => s is SessionState.Failed or SessionState.Stopped),
            latest.Count(s => s is SessionState.Running or SessionState.Queued),
            vms.Count(protectedVms.Contains),
            vms.Count(v => !protectedVms.Contains(v)),
            withPoint.Count(v => v.Latest!.CreatedUtc >= since && protectedVms.Contains(v.VmNativeId)),
            oldest?.VmName,
            oldest?.Latest?.CreatedUtc,
            repositories.Sum(r => r.TotalBytes),
            repositories.Sum(r => r.FreeBytes),
            fullest?.Name,
            fullest is null ? null : 1 - ((double)fullest.FreeBytes / fullest.TotalBytes),
            fullest?.DaysLeft,
            infra.Sum(r => r.Ok),
            infra.Sum(r => r.Total),
            down?.Problem);
    }

    /// <summary>Repositories (scale-out ones with their extents) with growth and days left from the space history.</summary>
    private async Task<List<HomeRepositoryDto>> RepositoriesAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var list = await InfrastructureEndpoints.ListRepositoriesAsync(db, repositoryManager, volumes, cancellationToken).ConfigureAwait(false);
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var from = today.AddDays(-8);
        var samples = (await db.RepositorySpaceSamples.AsNoTracking().Where(s => s.Day >= from).ToListAsync(cancellationToken).ConfigureAwait(false))
            .GroupBy(s => s.RepositoryId).ToDictionary(g => g.Key, g => (IReadOnlyList<SpaceGrowth.Sample>)[.. g.Select(s => new SpaceGrowth.Sample(s.Day, s.TotalBytes, s.FreeBytes))]);
        HomeRepositoryDto Map(RepositoryDto r, IReadOnlyList<HomeRepositoryDto> extents)
        {
            var total = r.TotalBytes ?? 0;
            var free = r.FreeBytes ?? 0;
            var growth = total > 0 ? SpaceGrowth.Compute(samples.GetValueOrDefault(r.Id) ?? [], total, free, today) : new SpaceGrowth.Result(null, null, 0);
            return new HomeRepositoryDto(r.Id, r.Name, r.ExtentState ?? r.State, total, free, growth.GrowthPerWeekBytes, growth.DaysLeft, growth.HistoryDays, r.LastError, extents);
        }

        return [.. list.Where(r => r.ScaleOutId is null).Select(r => Map(r, [.. list.Where(e => e.ScaleOutId == r.Id).Select(e => Map(e, []))]))];
    }

    private async Task<InfrastructureState> InfrastructureAsync(Context context, CancellationToken cancellationToken)
    {
        var db = context.Db;
        var now = context.Now;
        var rows = new List<HomeInfraRowDto>();
        var connections = await db.Connections.AsNoTracking().Where(c => c.Kind != HypervisorKind.Computers).OrderBy(c => c.DisplayName).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var group in connections.GroupBy(c => c.Kind).OrderBy(g => g.Key))
        {
            var failed = group.Where(c => c.Status == ConnectionStatus.Error).ToList();
            var name = group.Key switch { HypervisorKind.VSphere => "vCenter", HypervisorKind.Kubernetes => "Kubernetes", HypervisorKind.HyperV => "Hyper-V", _ => "XCP-ng" };
            var link = group.Key == HypervisorKind.Kubernetes ? "/infrastructure/kubernetes" : "/infrastructure/pools";
            rows.Add(new HomeInfraRowDto("connections", group.Count() == 1 ? $"{name} {group.First().DisplayName}" : $"{name} ({group.Count()})",
                group.Count() - failed.Count, group.Count(), failed.Count > 0 ? "error" : "ok",
                failed.Count > 0 ? $"{failed[0].DisplayName}: {failed[0].LastError ?? "not reachable"}" : null, link));
        }

        var proxyList = await proxies.ListAsync(cancellationToken).ConfigureAwait(false);
        var enrolled = proxyList.Where(p => p.Enrolled).ToList();
        if (enrolled.Count > 0)
        {
            var away = enrolled.Where(p => !p.Online).ToList();
            rows.Add(new HomeInfraRowDto("proxies", "Backup proxies", enrolled.Count - away.Count, enrolled.Count, away.Count > 0 ? "warning" : "ok",
                away.Count > 0 ? $"{string.Join(", ", away.Select(p => p.Name))} offline" : null, "/infrastructure/proxies"));
        }

        var systems = await storageSystems.ListAsync(cancellationToken).ConfigureAwait(false);
        context.StorageSystems = systems;
        if (systems.Count > 0)
        {
            var bad = systems.Where(s => s.Status == nameof(ConnectionStatus.Error) || s.Readers?.Any(r => r.TrippedUtc is not null) == true).ToList();
            rows.Add(new HomeInfraRowDto("storage", systems.Count == 1 ? $"Storage system {systems[0].Name}" : $"Storage systems ({systems.Count})",
                systems.Count - bad.Count, systems.Count, bad.Count > 0 ? "error" : "ok",
                bad.Count > 0 ? $"{bad[0].Name}: {(bad[0].Status == nameof(ConnectionStatus.Error) ? bad[0].LastError ?? "not reachable" : "a reader is switched off")}" : null,
                "/infrastructure/storage-systems"));
        }

        var libraries = await tapeLibraries.ListAsync(cancellationToken).ConfigureAwait(false);
        if (libraries.Count > 0)
        {
            var bad = libraries.Where(l => l.LastError is not null).ToList();
            rows.Add(new HomeInfraRowDto("tape", libraries.Count == 1 ? $"Tape library {libraries[0].Name}" : $"Tape libraries ({libraries.Count})",
                libraries.Count - bad.Count, libraries.Count, bad.Count > 0 ? "error" : "ok", bad.Count > 0 ? $"{bad[0].Name}: {bad[0].LastError}" : null, "/infrastructure/tape"));
        }

        var agentRows = (await db.Agents.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false))
            .Select(a => (a.HostName, Online: agents.IsOnline(a.Id), UpToDate: agentPackages.Get(a.Build)?.FilesHash is not { } hash || hash == a.FilesHash, a.LastContactUtc))
            .ToList();
        if (agentRows.Count > 0)
        {
            var current = agentRows.Count(a => a.Online && a.UpToDate);
            var away = agentRows.Count(a => !a.Online && now - a.LastContactUtc > OfflineGrace);
            var old = agentRows.Count(a => !a.UpToDate);
            rows.Add(new HomeInfraRowDto("agents", "Guest agents", current, agentRows.Count, away > 0 || old > 0 ? "warning" : "ok",
                away > 0 ? $"{away} offline" + (old > 0 ? $", {old} need an update" : string.Empty) : old > 0 ? $"{old} need an update" : null, "/infrastructure/agents"));
        }

        return new InfrastructureState(rows, connections, proxyList, systems, libraries, agentRows);
    }

    private async Task<List<HomeAttentionDto>> AttentionAsync(Context context, CancellationToken cancellationToken)
    {
        var db = context.Db;
        var now = context.Now;
        var items = new List<HomeAttentionDto>();

        // VMs whose latest backup in the last 24 hours failed (a later success clears it), with a retry of just them.
        var since = now.AddHours(-24);
        var failed = await (from t in db.SessionTasks.AsNoTracking()
                            join s in db.Sessions.AsNoTracking() on t.SessionId equals s.Id
                            where s.Kind == SessionKind.Backup && s.JobId != null && t.EndedUtc >= since
                            select new { s.JobId, SessionId = s.Id, t.ObjectNativeId, t.ObjectName, t.State, t.EndedUtc, t.Error, Job = s.Name })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var latestFailed = failed.GroupBy(t => (t.JobId, t.ObjectNativeId))
            .Select(g => g.OrderByDescending(t => t.EndedUtc).First())
            .Where(t => t.State == SessionState.Failed)
            .OrderByDescending(t => t.EndedUtc).ToList();
        var jobNames = await db.Jobs.AsNoTracking().ToDictionaryAsync(j => j.Id, j => j.Name, cancellationToken).ConfigureAwait(false);
        foreach (var task in latestFailed.Take(10))
        {
            var job = jobNames.GetValueOrDefault(task.JobId!.Value) ?? task.Job;
            var error = task.Error?.Split('\n', 2)[0];
            var body = JsonSerializer.Serialize(new RunJobDto(Objects: [task.ObjectNativeId]), JsonSerializerOptions.Web);
            items.Add(new HomeAttentionDto(HomeSeverities.Error, "vm-failed", $"{task.ObjectName} failed",
                $"{job} · {task.EndedUtc!.Value:u}{(error is null ? string.Empty : $" · {error}")}", $"/sessions/{task.SessionId}",
                jobNames.ContainsKey(task.JobId.Value) ? new HomeActionDto("Retry", $"api/jobs/{task.JobId}/run", body) : null));
        }

        if (latestFailed.Count > 10)
        {
            items.Add(new HomeAttentionDto(HomeSeverities.Error, "vm-failed", $"{latestFailed.Count - 10} more VMs failed", "in the last 24 hours", "/sessions"));
        }

        // VMs whose job missed a run.
        var stale = context.Vms!.Where(v => v.State == "stale").ToList();
        if (stale.Count > 0)
        {
            items.Add(new HomeAttentionDto(HomeSeverities.Warning, "vm-stale", stale.Count == 1 ? $"{stale[0].VmName} missed its backup" : $"{stale.Count} VMs missed their backup",
                Names(stale.Select(v => v.VmName)), "/backups"));
        }

        // Space.
        foreach (var repository in context.Repositories!.SelectMany(r => r.Extents.Prepend(r)))
        {
            if (repository.State is "Offline" or "Unavailable")
            {
                items.Add(new HomeAttentionDto(HomeSeverities.Error, "repository-offline", $"{repository.Name} is offline", repository.LastError, "/infrastructure/repositories"));
                continue;
            }

            if (repository.TotalBytes <= 0)
            {
                continue;
            }

            var free = (double)repository.FreeBytes / repository.TotalBytes;
            if (free < LowFreeRatio || repository.DaysLeft < FewDaysLeft)
            {
                var severity = free < LowFreeRatio / 3 || repository.DaysLeft < 3 ? HomeSeverities.Error : HomeSeverities.Warning;
                items.Add(new HomeAttentionDto(severity, "repository-space", $"{repository.Name} is {1 - free:P0} full",
                    repository.DaysLeft is { } days ? $"about {Math.Max(0, Math.Floor(days)):0} days left at this week's growth" : $"{Bytes(repository.FreeBytes)} free",
                    "/infrastructure/repositories"));
            }
        }

        // Infrastructure.
        var infra = context.Infrastructure!;
        foreach (var connection in infra.Connections.Where(c => c.Status == ConnectionStatus.Error))
        {
            items.Add(new HomeAttentionDto(HomeSeverities.Error, "connection", $"{connection.DisplayName} cannot be reached", connection.LastError,
                connection.Kind == HypervisorKind.Kubernetes ? "/infrastructure/kubernetes" : "/infrastructure/pools"));
        }

        foreach (var proxy in infra.Proxies.Where(p => p.Enrolled && !p.Online && (p.LastSeenUtc is null || now - p.LastSeenUtc > OfflineGrace)))
        {
            items.Add(new HomeAttentionDto(HomeSeverities.Warning, "proxy-offline", $"Proxy {proxy.Name} is offline",
                proxy.LastSeenUtc is { } seen ? $"since {seen:u}" : "never connected", "/infrastructure/proxies"));
        }

        foreach (var proxy in infra.Proxies.Where(p => p.Online && p.SanRefusal is not null))
        {
            items.Add(new HomeAttentionDto(HomeSeverities.Warning, "proxy-san", $"Proxy {proxy.Name} cannot read array snapshots", proxy.SanRefusal, "/infrastructure/proxies"));
        }

        foreach (var system in infra.StorageSystems)
        {
            if (system.Status == nameof(ConnectionStatus.Error))
            {
                items.Add(new HomeAttentionDto(HomeSeverities.Error, "storage-system", $"Storage system {system.Name} cannot be reached", system.LastError, "/infrastructure/storage-systems"));
            }

            foreach (var reader in system.Readers ?? [])
            {
                if (reader.TrippedUtc is not null)
                {
                    items.Add(new HomeAttentionDto(HomeSeverities.Error, "reader-tripped", $"{reader.Name} reader switched off on {system.Name}",
                        reader.TripReason, "/infrastructure/storage-systems"));
                }
                else if (system.Options.ExperimentalReaders && (reader.FormatVersion is not null || reader.VerifiedRuns > 0) && reader.VerifiedRuns < reader.ProbationRuns)
                {
                    var writers = reader.WriterRuns is { Count: > 0 } runs
                        ? string.Join(", ", runs.Where(w => w.Value < reader.ProbationRuns).Select(w => $"{w.Key}: {w.Value} of {reader.ProbationRuns} backups compared"))
                        : $"{reader.VerifiedRuns} of {reader.ProbationRuns} backups compared";
                    items.Add(new HomeAttentionDto(HomeSeverities.Info, "reader-verify", $"{reader.Name} reader in verify mode on {system.Name}", writers, "/infrastructure/storage-systems"));
                }
            }
        }

        var agentsAway = infra.Agents.Where(a => !a.Online && now - a.LastContactUtc > OfflineGrace).ToList();
        if (agentsAway.Count > 0)
        {
            items.Add(new HomeAttentionDto(HomeSeverities.Warning, "agents-offline", agentsAway.Count == 1 ? $"Guest agent on {agentsAway[0].Name} is offline" : $"{agentsAway.Count} guest agents are offline",
                Names(agentsAway.Select(a => a.Name)), "/infrastructure/agents"));
        }

        var agentsOld = infra.Agents.Where(a => !a.UpToDate).ToList();
        if (agentsOld.Count > 0)
        {
            items.Add(new HomeAttentionDto(HomeSeverities.Info, "agents-update", agentsOld.Count == 1 ? $"Guest agent update for {agentsOld[0].Name}" : $"Guest agent update for {agentsOld.Count} VMs",
                "installs at the next contact unless you update now", "/infrastructure/agents"));
        }

        // The key ring: without a current export, the stored secrets are lost with the server (on Windows even with a copy of its folder).
        if (context.Administrator && await keyRing.StatusAsync(cancellationToken).ConfigureAwait(false) is { Current: false, Keys: > 0 } ring)
        {
            items.Add(ring.ExportedUtc is null
                ? new HomeAttentionDto(HomeSeverities.Warning, "key-ring", "The server's key ring was never exported",
                    "without it, every stored password must be entered again after a loss of the server", "/administration/settings?tab=key-ring")
                : new HomeAttentionDto(HomeSeverities.Warning, "key-ring", "The key ring has a key that its last export lacks",
                    $"exported {ring.ExportedUtc:yyyy-MM-dd}; secrets stored since need a new export", "/administration/settings?tab=key-ring"));
        }

        // Tape.
        foreach (var library in infra.Libraries.Where(l => l.LastError is not null))
        {
            items.Add(new HomeAttentionDto(HomeSeverities.Error, "tape-library", $"Tape library {library.Name}: an error", library.LastError, "/infrastructure/tape"));
        }

        var requests = await tapeRequests.PendingAsync(cancellationToken).ConfigureAwait(false);
        if (requests.Count > 0)
        {
            items.Add(new HomeAttentionDto(HomeSeverities.Warning, "tape-request", requests.Count == 1 ? "A tape job waits for you" : $"{requests.Count} tape requests wait for you",
                requests[0].Message, "/infrastructure/tape"));
        }

        if (infra.Libraries.Count > 0)
        {
            foreach (var pool in (await TapeUsableMediaAsync(db, cancellationToken).ConfigureAwait(false)).Where(p => p.Usable == 0))
            {
                items.Add(new HomeAttentionDto(HomeSeverities.Warning, "tape-pool", $"Media pool {pool.Name} has no usable tape", $"in {pool.Library}", "/infrastructure/tape"));
            }
        }

        // Instant recoveries.
        foreach (var recovery in await ActiveInstantRecoveriesAsync(db, cancellationToken).ConfigureAwait(false))
        {
            var name = recovery.Vms.Count == 1 ? recovery.Vms[0].Name : $"{recovery.Vms.Count} VMs";
            if (recovery.OverlayBytes is { } used && recovery.OverlayLimitBytes is > 0 and var limit && used > limit * 0.8)
            {
                items.Add(new HomeAttentionDto(HomeSeverities.Warning, "ir-overlay", $"Instant recovery of {name}: its changes fill {(double)used / limit:P0}",
                    "migrate it or stop it before the space for its changes runs out", "/instant-recovery"));
            }
            else if (now - recovery.CreatedUtc > TimeSpan.FromHours(24))
            {
                items.Add(new HomeAttentionDto(HomeSeverities.Info, "ir-long", $"Instant recovery of {name} runs for {(int)(now - recovery.CreatedUtc).TotalHours} hours",
                    "migrate it to production storage when it should stay", "/instant-recovery"));
            }
        }

        // SQL Server log backups that are late.
        foreach (var server in (await SqlAsync(db, now, cancellationToken).ConfigureAwait(false)).Where(s => s.LogLate))
        {
            items.Add(new HomeAttentionDto(HomeSeverities.Warning, "sql-log-late", $"SQL log backups of {server.VmName} are late",
                $"{server.Job} · due {server.NextLogUtc:u}", "/sql/databases"));
        }

        // VMs without any restore point.
        var unprotected = context.Vms!.Count(v => v.State == "nopoint");
        if (unprotected > 0)
        {
            items.Add(new HomeAttentionDto(HomeSeverities.Info, "vm-nopoint", unprotected == 1 ? "1 VM in a job has no restore point yet" : $"{unprotected} VMs in jobs have no restore point yet",
                Names(context.Vms!.Where(v => v.State == "nopoint").Select(v => v.VmName)), "/backups"));
        }

        return [.. items.OrderBy(i => i.Severity switch { HomeSeverities.Error => 0, HomeSeverities.Warning => 1, _ => 2 })];
    }

    private static async Task<HomeRunningDto> RunningAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        var running = await db.Sessions.AsNoTracking()
            .Where(s => (s.State == SessionState.Running || s.State == SessionState.Stopping || s.State == SessionState.Queued) && s.Kind != SessionKind.InstantRecovery)
            .OrderBy(s => s.CreatedUtc).ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = running.Select(s => s.Id).ToList();
        var tasks = await db.SessionTasks.AsNoTracking().Where(t => ids.Contains(t.SessionId))
            .Select(t => new { t.SessionId, t.State, t.ObjectName }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var sessions = running.Select(s =>
        {
            var own = tasks.Where(t => t.SessionId == s.Id).ToList();
            var now = own.Where(t => t.State == SessionState.Running).Select(t => t.ObjectName).ToList();
            return new HomeRunningSessionDto(s.ToDto(), own.Count(t => t.State is not (SessionState.Running or SessionState.Queued)), own.Count, now.Count > 0 ? string.Join(", ", now) : null);
        }).ToList();
        return new HomeRunningDto(sessions, []);
    }

    private async Task<IReadOnlyList<InstantRecoveryDto>> ActiveInstantRecoveriesAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        var recoveries = await db.InstantRecoveries.AsNoTracking().Include(r => r.Vms).Where(r => InstantRecoveryCatalog.Active.Contains(r.State))
            .OrderByDescending(r => r.CreatedUtc).ToListAsync(cancellationToken).ConfigureAwait(false);
        return recoveries.Count == 0 ? [] : await InstantRecoveryEndpoints.ToDtosAsync(db, nfs, recoveries, cancellationToken, instantControl).ConfigureAwait(false);
    }

    /// <summary>The runs from a day ago and the plans for the next day, one lane per job (and one for maintenance).</summary>
    private static async Task<HomeTimelineDto> TimelineAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var from = now.AddHours(-24);
        var to = now.AddHours(24);
        var kinds = new[] { SessionKind.Backup, SessionKind.TapeBackup, SessionKind.Copy, SessionKind.RepositoryMaintenance, SessionKind.RepositoryMove };
        var sessions = await db.Sessions.AsNoTracking()
            .Where(s => kinds.Contains(s.Kind) && s.StartedUtc != null && s.StartedUtc < to && (s.EndedUtc == null || s.EndedUtc > from))
            .OrderBy(s => s.StartedUtc).ToListAsync(cancellationToken).ConfigureAwait(false);
        var planned = await ScheduleOutlook.PlannedAsync(db, now, to, cancellationToken).ConfigureAwait(false);
        var jobNames = await db.Jobs.AsNoTracking().ToDictionaryAsync(j => j.Id, j => j.Name, cancellationToken).ConfigureAwait(false);
        var tapeNames = await db.TapeJobs.AsNoTracking().ToDictionaryAsync(j => j.Id, j => j.Name, cancellationToken).ConfigureAwait(false);
        var copyNames = await db.CopyJobs.AsNoTracking().ToDictionaryAsync(j => j.Id, j => j.Name, cancellationToken).ConfigureAwait(false);

        var lanes = new Dictionary<string, (string Name, string Kind, Guid? JobId, List<HomeSpanDto> Spans, int? Repeat)>(StringComparer.Ordinal);
        List<HomeSpanDto> Lane(string key, string name, string kind, Guid? jobId, int? repeat = null)
        {
            if (!lanes.TryGetValue(key, out var lane))
            {
                lane = (name, kind, jobId, [], repeat);
                lanes[key] = lane;
            }

            return lane.Spans;
        }

        foreach (var session in sessions)
        {
            var state = session.State switch
            {
                SessionState.Succeeded => HomeSpanStates.Succeeded,
                SessionState.Warning => HomeSpanStates.Warning,
                SessionState.Running or SessionState.Queued or SessionState.Stopping => HomeSpanStates.Running,
                _ => HomeSpanStates.Failed,
            };
            var span = new HomeSpanDto(session.StartedUtc!.Value, session.EndedUtc, state, session.Id);
            if (session.Kind is SessionKind.RepositoryMaintenance or SessionKind.RepositoryMove)
            {
                Lane("maintenance", "Repository maintenance", "maintenance", null).Add(span);
            }
            else if (session.Kind == SessionKind.TapeBackup && session.JobId is { } tape)
            {
                Lane($"tape:{tape}", tapeNames.GetValueOrDefault(tape) ?? session.Name, "tape", tape).Add(span);
            }
            else if (session.Kind == SessionKind.Copy && session.CopyJobId is { } copy)
            {
                Lane($"copy:{copy}", copyNames.GetValueOrDefault(copy) ?? session.Name, "copy", copy).Add(span);
            }
            else if (session.Kind is SessionKind.TapeBackup or SessionKind.Copy)
            {
                // Tape runs from before their job was recorded on the session: no lane.
            }
            else if (session.JobId is { } job)
            {
                Lane($"backup:{job}", jobNames.GetValueOrDefault(job) ?? session.Name, "backup", job).Add(span);
            }
        }

        foreach (var plan in planned.Where(p => p.StartUtc is not null))
        {
            var span = new HomeSpanDto(plan.StartUtc!.Value, plan.EstimatedDuration is { } d ? plan.StartUtc + d : null, HomeSpanStates.Planned);
            switch (plan.Kind)
            {
                case "backup":
                    Lane($"backup:{plan.JobId}", plan.Name, "backup", plan.JobId).Add(span);
                    break;
                case "tape":
                    Lane($"tape:{plan.JobId}", plan.Name, "tape", plan.JobId).Add(span);
                    break;
                case "copy":
                    Lane($"copy:{plan.JobId}", plan.Name, "copy", plan.JobId).Add(span);
                    break;
                case "sql-log":
                    Lane($"sql-log:{plan.JobId}", plan.Name, "sql", plan.JobId, plan.RepeatMinutes);
                    break;
                case "sql-full" or "sql-system":
                    Lane($"sql:{plan.JobId}", $"SQL backups · {jobNames.GetValueOrDefault(plan.JobId ?? Guid.Empty) ?? plan.Name}", "sql", plan.JobId).Add(span);
                    break;
                case "rebalance":
                    Lane($"rebalance:{plan.JobId}", plan.Name, "maintenance", plan.JobId).Add(span);
                    break;
            }
        }

        // Each job's last finished run before the window: the shadow under its next plan.
        var jobIds = lanes.Values.Where(l => l.Kind is "backup" or "tape" && l.JobId is not null).Select(l => l.JobId!.Value).ToList();
        var previous = (await db.Sessions.AsNoTracking()
                .Where(s => s.JobId != null && jobIds.Contains(s.JobId.Value) && (s.Kind == SessionKind.Backup || s.Kind == SessionKind.TapeBackup)
                            && s.StartedUtc != null && s.EndedUtc != null && s.StartedUtc < from && s.State != SessionState.Stopped)
                .GroupBy(s => s.JobId)
                .Select(g => g.OrderByDescending(s => s.StartedUtc).First())
                .ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToDictionary(s => s.JobId!.Value);

        var result = lanes.Select(l => new HomeLaneDto(
                l.Key, l.Value.Name, l.Value.Kind, l.Value.JobId, [.. l.Value.Spans.OrderBy(s => s.StartUtc)],
                l.Value.JobId is { } id && previous.TryGetValue(id, out var last)
                    ? new HomeSpanDto(last.StartedUtc!.Value, last.EndedUtc, last.State == SessionState.Succeeded ? HomeSpanStates.Succeeded : last.State == SessionState.Warning ? HomeSpanStates.Warning : HomeSpanStates.Failed, last.Id)
                    : null,
                l.Value.Repeat))
            .OrderBy(l => l.Spans.Count > 0 ? l.Spans[0].StartUtc : DateTimeOffset.MaxValue)
            .ThenBy(l => l.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new HomeTimelineDto(from, to, result);
    }

    private static HomeRestorePointAgeDto RestorePointAge(IReadOnlyList<BackupVmDto> vms, DateTimeOffset now)
    {
        var ages = vms.Where(v => v.Latest is not null).Select(v => now - v.Latest!.CreatedUtc).ToList();
        return new HomeRestorePointAgeDto(
            ages.Count(a => a < TimeSpan.FromDays(1)),
            ages.Count(a => a >= TimeSpan.FromDays(1) && a < TimeSpan.FromDays(3)),
            ages.Count(a => a >= TimeSpan.FromDays(3) && a < TimeSpan.FromDays(7)),
            ages.Count(a => a >= TimeSpan.FromDays(7)),
            vms.Count(v => v.Latest is null),
            [.. vms.Where(v => v.Latest is not null).OrderBy(v => v.Latest!.CreatedUtc).Take(5).Select(v => new HomeVmAgeDto(v.VmNativeId, v.VmName, v.Latest!.CreatedUtc))]);
    }

    private async Task<HomeTapeDto> TapeAsync(AppDbContext db, IReadOnlyList<HomePlannedDto> planned, CancellationToken cancellationToken)
    {
        var libraries = await tapeLibraries.ListAsync(cancellationToken).ConfigureAwait(false);
        var pools = await TapeUsableMediaAsync(db, cancellationToken).ConfigureAwait(false);
        var requests = await tapeRequests.PendingAsync(cancellationToken).ConfigureAwait(false);
        return new HomeTapeDto(libraries, pools, requests.Count, planned.FirstOrDefault(p => p.Kind == "tape"));
    }

    /// <summary>How many tapes each media pool can write to now (as the metrics count them).</summary>
    internal static async Task<List<HomeTapePoolDto>> TapeUsableMediaAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        var pools = await db.MediaPools.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        if (pools.Count == 0)
        {
            return [];
        }

        var libraries = await db.TapeLibraries.AsNoTracking().ToDictionaryAsync(l => l.Id, l => l.Name, cancellationToken).ConfigureAwait(false);
        var media = await db.TapeMedia.AsNoTracking().Select(m => new { m.PoolId, m.SetId, m.LibraryId, m.State, m.Kind, m.Location }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var openSets = (await db.MediaSets.AsNoTracking().Where(s => s.State == MediaSetState.Open).Select(s => s.Id).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();
        return [.. pools.Select(p => new HomeTapePoolDto(p.Id, p.Name, libraries.GetValueOrDefault(p.LibraryId) ?? "?", media.Count(m =>
            m.LibraryId == p.LibraryId && m.Location is TapeLocation.Slot or TapeLocation.Drive && m.Kind == (p.WormOnly ? TapeMediumKind.Worm : TapeMediumKind.Data)
            && (m.State is TapeMediumState.Free or TapeMediumState.Blank or TapeMediumState.Unknown
                || (m.State == TapeMediumState.Expired && m.PoolId == p.Id)
                || (m.State == TapeMediumState.Appendable && m.SetId is { } set && openSets.Contains(set) && m.PoolId == p.Id)))))];
    }

    private static async Task<List<HomeSqlServerDto>> SqlAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var jobs = await db.Jobs.AsNoTracking().Include(j => j.Objects).Where(j => j.Enabled).ToListAsync(cancellationToken).ConfigureAwait(false);
        var sqlJobs = jobs.Where(j => j.AnySqlLogBackup()).ToDictionary(j => j.Id);
        if (sqlJobs.Count == 0)
        {
            return [];
        }

        var ids = sqlJobs.Keys.ToList();
        var schedules = await db.SqlBackupSchedules.AsNoTracking().Where(s => ids.Contains(s.JobId)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var vmIds = schedules.Select(s => s.VmNativeId).Distinct().ToList();
        var names = (await db.Inventory.AsNoTracking().Where(i => vmIds.Contains(i.NativeId)).Select(i => new { i.NativeId, i.Name }).ToListAsync(cancellationToken).ConfigureAwait(false))
            .GroupBy(i => i.NativeId).ToDictionary(g => g.Key, g => g.First().Name);
        return [.. schedules.Where(s => sqlJobs[s.JobId].HasSqlLogBackup(s.VmNativeId)).Select(s =>
            {
                var job = sqlJobs[s.JobId];
                var late = s.NextLogUtc is { } next && now - next > TimeSpan.FromMinutes(2 * job.SettingsFor(s.VmNativeId).SqlLogIntervalMinutes);
                return new HomeSqlServerDto(names.GetValueOrDefault(s.VmNativeId) ?? s.VmNativeId, job.Name, s.LastRunUtc, s.LastResult?.ToString(), s.NextLogUtc, s.NextFullUtc, late, s.LastMessage);
            })
            .OrderBy(s => s.VmName, StringComparer.OrdinalIgnoreCase)];
    }

    private static string Names(IEnumerable<string> names)
    {
        var list = names.ToList();
        return list.Count <= 4 ? string.Join(", ", list) : $"{string.Join(", ", list.Take(4))} and {list.Count - 4} more";
    }

    private static string Bytes(long bytes) => bytes >= 1L << 40 ? $"{bytes / (double)(1L << 40):0.0} TB" : bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" : $"{bytes / (double)(1L << 20):0} MB";
}
