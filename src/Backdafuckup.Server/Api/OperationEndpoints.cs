using Backdafuckup.Contracts;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Repository;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;
using Backdafuckup.Server.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Api;

public static class OperationEndpoints
{
    /// <summary>Per job, the next SQL Server backup of any of its VMs (log, native full or system full).</summary>
    private static async Task<Dictionary<Guid, DateTimeOffset?>> SqlNextRunsAsync(AppDbContext db, Guid? jobId, CancellationToken ct)
    {
        var schedules = await db.SqlBackupSchedules.AsNoTracking().Where(s => jobId == null || s.JobId == jobId)
            .Select(s => new { s.JobId, s.NextLogUtc, s.NextFullUtc, s.NextSystemUtc }).ToListAsync(ct);
        return schedules.GroupBy(s => s.JobId).ToDictionary(
            g => g.Key,
            g => g.SelectMany(s => new[] { s.NextLogUtc, s.NextFullUtc, s.NextSystemUtc }).Where(t => t is not null).Min());
    }

    public static void MapOperationEndpoints(this IEndpointRouteBuilder app)
    {
        MapJobs(app.MapGroup("/api/jobs"));
        MapSessions(app.MapGroup("/api/sessions"));
        MapRestorePoints(app.MapGroup("/api/restore-points"));

        app.MapGet("/api/settings/updates", (Hosting.ReleaseCheck check, CancellationToken ct) => check.SettingsAsync(ct))
            .WithDescription("The update check's settings: whether the server looks for new versions on GitHub, and the repository.");
        app.MapPut("/api/settings/updates", async (UpdateSettingsDto request, Hosting.ReleaseCheck check, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await check.SetSettingsAsync(request, ct));
            }
            catch (ArgumentException ex)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["repository"] = [ex.Message.Split(" (Parameter", 2)[0]] });
            }
        }).WithDescription("Stores the update check's settings.");
        app.MapGet("/api/about/update", (Hosting.ReleaseCheck check, CancellationToken ct) => check.StatusAsync(ct))
            .WithDescription("The newest published release and whether it is newer than this server; the server only shows it.");
        app.MapPost("/api/about/update/check", (Hosting.ReleaseCheck check, CancellationToken ct) => check.CheckAsync(force: true, ct))
            .WithDescription("Looks for the newest release now.");
        app.MapGet("/api/settings/data-path", async (DataPathSettings settings, CancellationToken ct) => Results.Ok(new DataPathSettingsDto(await settings.RecordingAsync(ct))))
            .WithSummary("Whether sessions record the numbers of their data path");
        app.MapPut("/api/settings/data-path", async (DataPathSettingsDto request, DataPathSettings settings, CancellationToken ct) =>
        {
            await settings.SetRecordingAsync(request.Recording, ct);
            return Results.Ok(new DataPathSettingsDto(request.Recording));
        }).WithDescription("Switches the recording of data path numbers on or off for sessions that start from now on; off, sessions show their path without numbers.");

        app.MapGet("/api/settings/key-ring", async (Hosting.KeyRingBackup keyRing, CancellationToken ct) => Results.Ok(await keyRing.StatusAsync(ct)))
            .WithSummary("The server's key ring: its keys and whether the last export still holds all of them");
        app.MapPost("/api/settings/key-ring/export", async (KeyRingExportDto request, Hosting.KeyRingBackup keyRing, HttpContext http, CancellationToken ct) =>
        {
            try
            {
                var exported = await keyRing.ExportAsync(request.Passphrase, http.User.Identity?.Name ?? "unknown", ct);
                return Results.File(exported.File, "application/json", keyRing.FileName());
            }
            catch (ArgumentException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
            }
        }).WithDescription("The key ring as a file encrypted with the passphrase (Argon2id, AES-256-GCM), for a new server: backdafuckup import-keys <file> on its host.");

        app.MapPost("/api/restores", async (RestoreRequestDto request, AppDbContext db, SessionQueue queue, HttpContext http, CancellationToken ct) =>
        {
            var point = await db.RestorePoints.FindAsync([request.RestorePointId], ct);
            if (point is not { State: RestorePointState.Available })
            {
                return Results.Problem("The restore point does not exist or is not available.", statusCode: StatusCodes.Status404NotFound);
            }

            if ((await http.ScopeAsync()).RestoreRefusal(point, request.TargetConnectionId) is { } refusal)
            {
                return ObjectScopeExtensions.Forbidden(refusal);
            }

            if (request.Mode == RestoreModeDto.OriginalLocation && request.TargetConnectionId is { } target && target != point.ConnectionId)
            {
                return Results.Problem("Restoring to the original location requires the connection it was backed up from (its pool or vCenter).", statusCode: StatusCodes.Status400BadRequest);
            }

            // A computer comes back as a new VM on XCP-ng, vSphere or Hyper-V (or as files, or to bare metal).
            if (point.ObjectKind == RestorePointObjectKinds.Computer)
            {
                if (request.Mode != RestoreModeDto.AlternateLocation || request.TargetConnectionId is not { } vmTarget
                    || await db.Connections.FindAsync([vmTarget], ct) is not { Kind: Core.Hypervisor.HypervisorKind.XenServer or Core.Hypervisor.HypervisorKind.VSphere or Core.Hypervisor.HypervisorKind.HyperV })
                {
                    return Results.Problem($"{point.VmName} is a physical computer: it is restored as a new VM into an XCP-ng pool, a vCenter or onto Hyper-V (choose it as the target), as files, or to bare metal.",
                        statusCode: StatusCodes.Status400BadRequest);
                }

                if (!await db.RestorePoints.Where(r => r.Id == point.Id).SelectMany(r => r.Disks).AnyAsync(d => d.Kind == RestorePointDiskKinds.Disk, ct))
                {
                    return Results.Problem($"The restore point of {point.VmName} is a folder backup: its files come back through File-level restore, not as a VM.",
                        statusCode: StatusCodes.Status400BadRequest);
                }

                if (request.Machine is { } machine && (!Core.Hypervisor.MachineDiskControllers.All.Contains(machine.Controller) || !Core.Hypervisor.MachineNicModels.All.Contains(machine.NicModel)
                    || machine.Cpus is < 1 or > 768 || machine.MemoryBytes is < 256L << 20))
                {
                    return Results.Problem($"Controller {machine.Controller} (one of {string.Join(", ", Core.Hypervisor.MachineDiskControllers.All)}), NIC model {machine.NicModel} " +
                                           $"(one of {string.Join(", ", Core.Hypervisor.MachineNicModels.All)}), 1 to 768 CPUs and at least 256 MiB of memory.", statusCode: StatusCodes.Status400BadRequest);
                }
            }
            // A VM goes back to the kind of platform it came from (the runner checks the manifest too, also for deleted connections).
            else if (request.TargetConnectionId is { } chosen && chosen != point.ConnectionId && point.ConnectionId is { } source
                && await db.Connections.FindAsync([source], ct) is { } from && await db.Connections.FindAsync([chosen], ct) is { } to && from.Kind != to.Kind)
            {
                return Results.Problem($"{point.VmName} was backed up from {Engine.ConnectionKinds.Platform(from.Kind)} ('{from.DisplayName}'): it cannot be restored to '{to.DisplayName}', a {Engine.ConnectionKinds.Platform(to.Kind)} {Engine.ConnectionKinds.Noun(to.Kind)}.",
                    statusCode: StatusCodes.Status400BadRequest);
            }

            if (point.ObjectKind == RestorePointObjectKinds.KubernetesCluster && request.KubernetesCluster is null)
            {
                return Results.Problem("This restore point holds the cluster-scoped objects of a whole-cluster run: restore it with the cluster restore (POST /api/kubernetes/cluster-restores).",
                    statusCode: StatusCodes.Status400BadRequest);
            }

            // A namespace goes into a cluster: its own, or another one (alternate location) with its StorageClasses mapped.
            if (point.ObjectKind == RestorePointObjectKinds.KubernetesNamespace
                && (request.TargetConnectionId ?? point.ConnectionId) is { } cluster
                && await db.Connections.FindAsync([cluster], ct) is not { Kind: Core.Hypervisor.HypervisorKind.Kubernetes })
            {
                return Results.Problem("A namespace can only be restored into a Kubernetes cluster: the target connection is none (or no longer exists).", statusCode: StatusCodes.Status400BadRequest);
            }

            var id = await queue.EnqueueRestoreAsync(request, point.VmName, http.User.Identity?.Name ?? "user", ct);
            return Results.Ok(new StartedDto(id));
        });

        app.MapGet("/api/kubernetes/cluster-runs/{sessionId:guid}", async (Guid sessionId, AppDbContext db, RestorePointAccess access, CancellationToken ct) =>
        {
            if (await ClusterRuns.LoadAsync(db, sessionId, ct) is not { } run)
            {
                return Results.Problem("The session is no run of a whole-cluster job with an available restore point of its cluster-scoped objects.", statusCode: StatusCodes.Status404NotFound);
            }

            var namespaces = new List<ClusterRunNamespaceDto>();
            foreach (var (name, point, fromRun) in run.Namespaces)
            {
                await using var opened = await access.OpenRestorePointAsync(point, ct);
                var volumes = opened.Reader.Manifest.Kubernetes?.Volumes ?? [];
                namespaces.Add(new ClusterRunNamespaceDto(
                    name, point.Id, fromRun, point.CreatedUtc, volumes.Count, volumes.Count(v => v.HasData),
                    [.. volumes.Select(v => v.StorageClass).OfType<string>().Where(c => c.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]));
            }

            var cluster = run.ClusterPoint;
            var objects = 0;
            {
                await using var opened = await access.OpenRestorePointAsync(cluster, ct);
                objects = opened.Reader.Manifest.Kubernetes?.ObjectCount ?? 0;
            }

            var clusterName = cluster.ConnectionId is { } connectionId
                ? await db.Connections.Where(c => c.Id == connectionId).Select(c => c.DisplayName).FirstOrDefaultAsync(ct) ?? cluster.PlatformId
                : cluster.PlatformId;
            return Results.Ok(new ClusterRunDto(sessionId, cluster.JobName ?? string.Empty, cluster.ConnectionId, clusterName, cluster.CreatedUtc, cluster.Id, objects, namespaces));
        }).WithDescription("A run of a whole-cluster job as the cluster restore offers it: the restore point of its cluster-scoped objects and its namespaces (a namespace that failed in the run with its newest older point).");

        app.MapPost("/api/kubernetes/cluster-restores", async (ClusterRestoreRequestDto request, AppDbContext db, SessionQueue queue, HttpContext http, CancellationToken ct) =>
        {
            if (await ClusterRuns.LoadAsync(db, request.BackupSessionId, ct) is not { } run)
            {
                return Results.Problem("The session is no run of a whole-cluster job with an available restore point of its cluster-scoped objects.", statusCode: StatusCodes.Status404NotFound);
            }

            var target = request.TargetConnectionId ?? run.ClusterPoint.ConnectionId;
            if (target is not { } targetId || await db.Connections.FindAsync([targetId], ct) is not { Kind: Core.Hypervisor.HypervisorKind.Kubernetes } connection)
            {
                return Results.Problem("A cluster can only be restored into a Kubernetes cluster: the target connection is none (or no longer exists).", statusCode: StatusCodes.Status400BadRequest);
            }

            if (request.Namespaces is { } names && names.FirstOrDefault(n => run.Namespaces.All(r => r.Namespace != n)) is { } unknown)
            {
                return Results.Problem($"The run has no namespace {unknown}.", statusCode: StatusCodes.Status400BadRequest);
            }

            var restore = new RestoreRequestDto
            {
                RestorePointId = run.ClusterPoint.Id,
                TargetConnectionId = targetId,
                Mode = targetId == run.ClusterPoint.ConnectionId ? RestoreModeDto.OriginalLocation : RestoreModeDto.AlternateLocation,
                KubernetesCluster = new KubernetesClusterRestoreDto
                {
                    Namespaces = request.Namespaces, StorageClassMap = request.StorageClassMap, ReplaceExisting = request.ReplaceExisting,
                },
            };
            var id = await queue.EnqueueRestoreAsync(restore, $"cluster into {connection.DisplayName}", http.User.Identity?.Name ?? "user", ct);
            return Results.Ok(new StartedDto(id));
        }).WithDescription("Restores a whole-cluster job's run into a cluster (its own or another, with StorageClasses mapped): the cluster-scoped objects first (CRDs, ClusterRoles and bindings, classes; webhooks are only listed), then the chosen namespaces, each as a task.");

        app.MapGet("/api/dashboard", async (AppDbContext db, TimeProvider time, RepositoryManager repositories, ScaleOut.IVolumeSpace volumes, CancellationToken ct) =>
        {
            var since = time.GetUtcNow().AddHours(-24);
            var recent = await db.Sessions.Where(s => s.Kind == SessionKind.Backup && s.EndedUtc >= since).ToListAsync(ct);
            var running = await db.Sessions.Where(s => s.State == SessionState.Running || s.State == SessionState.Stopping || s.State == SessionState.Queued)
                .OrderBy(s => s.CreatedUtc).ToListAsync(ct);
            var latest = await db.Sessions.OrderByDescending(s => s.Kind == SessionKind.SqlBackup && s.EndedUtc != null ? s.EndedUtc : s.CreatedUtc).Take(10).ToListAsync(ct);
            var vms = await db.Inventory.Where(i => i.Kind == InventoryKind.Vm).Select(i => i.NativeId).Distinct().ToListAsync(ct);
            var protectedVms = await db.RestorePoints.Where(r => r.State == RestorePointState.Available).Select(r => r.VmNativeId).Distinct().ToListAsync(ct);
            return new DashboardDto(
                recent.Count(s => s.State == SessionState.Succeeded),
                recent.Count(s => s.State == SessionState.Warning),
                recent.Count(s => s.State is SessionState.Failed or SessionState.Stopped),
                vms.Count(protectedVms.Contains),
                vms.Count(v => !protectedVms.Contains(v)),
                running.Select(s => s.ToDto()).ToList(),
                latest.Select(s => s.ToDto()).ToList(),
                await InfrastructureEndpoints.ListRepositoriesAsync(db, repositories, volumes, ct));
        });
    }

    private static void MapJobs(RouteGroupBuilder jobs)
    {
        jobs.MapGet("/", async (AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            var running = await RunningJobIdsAsync(db, ct);
            var sqlNext = await SqlNextRunsAsync(db, null, ct);
            var scope = await http.ScopeAsync();
            return (await JobQuery(db).OrderBy(j => j.Name).ToListAsync(ct)).Select(j => Shape(scope, j.ToDto(running.Contains(j.Id), sqlNext.GetValueOrDefault(j.Id)))).OfType<JobDto>();
        });

        jobs.MapGet("/{id:guid}", async (Guid id, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            if (await JobQuery(db).FirstOrDefaultAsync(j => j.Id == id, ct) is not { } job)
            {
                return Results.NotFound();
            }

            var scope = await http.ScopeAsync();
            return Shape(scope, job.ToDto((await RunningJobIdsAsync(db, ct)).Contains(id), (await SqlNextRunsAsync(db, id, ct)).GetValueOrDefault(id))) is { } dto
                ? Results.Ok(dto)
                : ObjectScopeExtensions.Forbidden(scope.Refusal(UserRoles.ReadOnly, $"see the job {job.Name}"));
        });

        jobs.MapPost("/", async (SaveJobDto request, AppDbContext db, TimeProvider time, CancellationToken ct) =>
        {
            if (MissingParts(request) is { } missing)
            {
                return missing;
            }

            var settings = request.Objects.Select(o => o.Settings).ToList();
            var problem = await ValidateAsync(request, null, settings, db, ct);
            if (problem is not null)
            {
                return problem;
            }

            var job = new BackupJob { Name = request.Name };
            Apply(job, request, settings, time);
            db.Jobs.Add(job);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/jobs/{job.Id}", new { job.Id });
        });

        jobs.MapPut("/{id:guid}", async (Guid id, SaveJobDto request, AppDbContext db, TimeProvider time, CancellationToken ct) =>
        {
            var job = await db.Jobs.Include(j => j.Objects).FirstOrDefaultAsync(j => j.Id == id, ct);
            if (job is null)
            {
                return Results.NotFound();
            }

            if (MissingParts(request) is { } missing)
            {
                return missing;
            }

            // A VM sent without settings keeps its own (consoles that do not know them); an empty object clears them.
            var kept = job.Objects.GroupBy(o => o.NativeId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Settings.ToDto(), StringComparer.Ordinal);
            var settings = request.Objects.Select(o => o.Settings ?? kept.GetValueOrDefault(o.NativeId)).ToList();
            var problem = await ValidateAsync(request, id, settings, db, ct);
            if (problem is not null)
            {
                return problem;
            }

            if (job.RepositoryId != request.RepositoryId && (await RunningJobIdsAsync(db, ct)).Contains(id))
            {
                return Results.Problem("The repository cannot be changed while the job is running.", statusCode: StatusCodes.Status409Conflict);
            }

            if (job.RepositoryId != request.RepositoryId)
            {
                // Its chains start anew in the other repository; the placements of the old one no longer apply.
                await db.ChainPlacements.Where(p => p.JobId == id).ExecuteDeleteAsync(ct);
            }

            db.JobObjects.RemoveRange(job.Objects);
            job.Objects = [];
            Apply(job, request, settings, time);
            await AlignSqlSchedulesAsync(db, job, time, ct);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });

        jobs.MapDelete("/{id:guid}", async (Guid id, AppDbContext db, CancellationToken ct) =>
        {
            if ((await RunningJobIdsAsync(db, ct)).Contains(id))
            {
                return Results.Problem("Stop the job before deleting it.", statusCode: StatusCodes.Status409Conflict);
            }

            // Restore points stay available for restores; they just lose the link to the job.
            await db.RestorePoints.Where(r => r.JobId == id).ExecuteUpdateAsync(s => s.SetProperty(r => r.JobId, (Guid?)null), ct);
            await db.Jobs.Where(j => j.Id == id).ExecuteDeleteAsync(ct);
            return Results.NoContent();
        });

        jobs.MapPost("/{id:guid}/run", async (Guid id, RunJobDto request, SessionQueue queue, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            if (await OperateRefusalAsync(db, await http.ScopeAsync(), id, "run", ct) is { } refusal)
            {
                return refusal;
            }

            try
            {
                var sessionId = await queue.EnqueueBackupAsync(id, request.ActiveFull ? SessionRunMode.ActiveFull : SessionRunMode.Incremental, http.User.Identity?.Name ?? "user", ct,
                    request.Objects is { Count: > 0 } only ? [.. only.Distinct(StringComparer.Ordinal)] : null);
                return Results.Ok(new StartedDto(sessionId));
            }
            catch (InvalidOperationException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound();
            }
        });

        jobs.MapPost("/{id:guid}/enabled/{enabled:bool}", async (Guid id, bool enabled, AppDbContext db, TimeProvider time, HttpContext http, CancellationToken ct) =>
        {
            var job = await db.Jobs.FindAsync([id], ct);
            if (job is null)
            {
                return Results.NotFound();
            }

            if (await OperateRefusalAsync(db, await http.ScopeAsync(), id, enabled ? "resume" : "pause", ct) is { } refusal)
            {
                return refusal;
            }

            job.Enabled = enabled;
            job.NextRunUtc = enabled ? ScheduleCalculator.Next(job.Schedule, time.GetUtcNow()) : null;
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });
    }

    /// <summary>
    /// A job as the user may see it: whole with a global role; with roles on object groups only if one of its objects is in
    /// a group, and with only those objects listed (<see cref="JobDto.HiddenObjects"/> counts the others); else null.
    /// </summary>
    internal static JobDto? Shape(UserScope scope, JobDto job)
    {
        if (scope.ReadsAll)
        {
            return job;
        }

        var visible = job.Objects.Where(o => scope.Sees(o.NativeId)).ToList();
        return visible.Count == 0 ? null : job with { Objects = visible, HiddenObjects = job.Objects.Count - visible.Count };
    }

    /// <summary>A 404 or 403 when the user may not run, pause or resume the job: Operator, or Operator on groups that hold every object of the job.</summary>
    private static async Task<IResult?> OperateRefusalAsync(AppDbContext db, UserScope scope, Guid jobId, string action, CancellationToken ct)
    {
        if (scope.Unlimited(UserRoles.Operator))
        {
            return null;
        }

        if (await db.Jobs.AsNoTracking().Include(j => j.Objects).FirstOrDefaultAsync(j => j.Id == jobId, ct) is not { } job)
        {
            return Results.NotFound();
        }

        return scope.AllowsAll(UserRoles.Operator, job.Objects.Select(o => o.NativeId))
            ? null
            : ObjectScopeExtensions.Forbidden(scope.Refusal(UserRoles.Operator, $"{action} the job {job.Name}"));
    }

    private static void MapSessions(RouteGroupBuilder sessions)
    {
        // Without a global role a user sees the sessions it started and, with a role on an object group, the sessions of
        // the groups' VMs and computers (SessionScope).
        sessions.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            if (http.Request.RouteValues.TryGetValue("id", out var raw) && Guid.TryParse(raw?.ToString(), out var sessionId))
            {
                var scope = await http.ScopeAsync();
                var db = http.RequestServices.GetRequiredService<AppDbContext>();
                if (!scope.ReadsAll && !await SessionScope.SeesAsync(db, scope, http.User.Identity?.Name, sessionId, http.RequestAborted))
                {
                    return scope.HasScoped(UserRoles.ReadOnly)
                        ? ObjectScopeExtensions.Forbidden("This session is not one of the VMs and computers of your groups, nor one you started.")
                        : Results.Problem($"Your role {Security.AppRoles.Display(UserRoles.SqlPublisher)} shows only the sessions you started.", statusCode: StatusCodes.Status403Forbidden);
                }
            }

            return await next(context);
        });

        sessions.MapGet("/", async (AppDbContext db, int? limit, string? kind, Guid? jobId, HttpContext http, CancellationToken ct) =>
        {
            var query = await SessionScope.VisibleAsync(db, await http.ScopeAsync(), http.User.Identity?.Name, ct);

            if (Enum.TryParse<SessionKind>(kind, true, out var k))
            {
                query = query.Where(s => s.Kind == k);
            }

            if (jobId is { } job)
            {
                query = query.Where(s => s.JobId == job);
            }

            // A day session of SQL Server backups counts from its last run (it is reopened by every run of the day).
            return (await query.OrderByDescending(s => s.Kind == SessionKind.SqlBackup && s.EndedUtc != null ? s.EndedUtc : s.CreatedUtc)
                .Take(Math.Clamp(limit ?? 100, 1, 1000)).ToListAsync(ct)).Select(s => s.ToDto());
        });

        sessions.MapGet("/{id:guid}", async (Guid id, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            if (await db.Sessions.Include(s => s.Tasks).FirstOrDefaultAsync(s => s.Id == id, ct) is not { } session)
            {
                return Results.NotFound();
            }

            // A job of several teams: the tasks of the user's VMs only.
            var scope = await http.ScopeAsync();
            var tasks = SessionScope.Trims(scope, session, http.User.Identity?.Name) ? session.Tasks.Where(t => scope.Sees(t.ObjectNativeId)) : session.Tasks;
            return Results.Ok(new SessionDetailDto(session.ToDto(), tasks.OrderBy(t => t.ObjectName).Select(t => t.ToDto()).ToList()));
        });

        sessions.MapGet("/{id:guid}/throughput", async (Guid id, AppDbContext db, TimeProvider time, CancellationToken ct) =>
        {
            if (await db.Sessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct) is not { } session)
            {
                return Results.NotFound();
            }

            if (session.StartedUtc is not { } started)
            {
                return Results.Ok(new SessionThroughputDto(session.CreatedUtc, 0, SessionTracker.SampleSeconds, []));
            }

            var seconds = Math.Max(0, ((session.EndedUtc ?? time.GetUtcNow()) - started).TotalSeconds);
            var samples = await db.SessionSamples.AsNoTracking().Where(s => s.SessionId == id).OrderBy(s => s.Second).ToListAsync(ct);

            // The last point is the session's final count (its samples stop up to 10 s before the end).
            if (samples.Count > 0 && session.EndedUtc is not null && session.Metrics is { } final && samples[^1].Second < (int)seconds)
            {
                samples.Add(new SessionSampleEntity { Second = (int)seconds, ProcessedBytes = final.ProcessedBytes, ReadBytes = final.ReadBytes, StoredBytes = final.StoredBytes });
            }

            var (bucket, points) = SessionThroughput.Compute(samples, seconds);
            return Results.Ok(new SessionThroughputDto(started, seconds, bucket, points));
        }).WithDescription("The session's throughput over its run time (bytes per second processed, read and stored), from counters sampled every 10 s while it ran.");

        sessions.MapGet("/{id:guid}/data-path", async (Guid id, AppDbContext db, DataPaths paths, CancellationToken ct) =>
        {
            if (await db.Sessions.AsNoTracking().Where(s => s.Id == id).Select(s => new { s.EndedUtc, s.DataPath }).FirstOrDefaultAsync(ct) is not { } session)
            {
                return Results.NotFound();
            }

            // Running: the recorder's numbers of its last update; else what was written with the session (null: none).
            var recorder = paths.Get(id);
            var path = session.EndedUtc is null && recorder.HasPath ? recorder.Current() : session.DataPath;
            return path is null ? Results.NoContent() : Results.Ok(path);
        }).WithDescription("The way of the session's data and metadata: machines, stores and hops with the bytes each carried and its Ø throughput (since start, last 15 minutes, per 15 minutes).");

        sessions.MapGet("/{id:guid}/log", async (Guid id, long? afterId, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            var lines = await db.SessionLog.Where(l => l.SessionId == id && l.Id > (afterId ?? 0)).OrderBy(l => l.Id).Take(5000).ToListAsync(ct);
            var scope = await http.ScopeAsync();
            if (await db.Sessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct) is { } session && SessionScope.Trims(scope, session, http.User.Identity?.Name))
            {
                // The session's own lines, and the lines of the tasks of the user's VMs.
                var visible = (await db.SessionTasks.AsNoTracking().Where(t => t.SessionId == id).Select(t => new { t.Id, t.ObjectNativeId }).ToListAsync(ct))
                    .Where(t => scope.Sees(t.ObjectNativeId)).Select(t => t.Id).ToHashSet();
                lines = [.. lines.Where(l => l.TaskId is not { } task || visible.Contains(task))];
            }

            return lines.Select(l => l.ToDto());
        });

        sessions.MapPost("/{id:guid}/stop", async (Guid id, SessionQueue queue, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            if (await db.Sessions.AsNoTracking().Include(s => s.Tasks).FirstOrDefaultAsync(s => s.Id == id, ct) is not { } session)
            {
                return Results.NotFound();
            }

            var scope = await http.ScopeAsync();
            if (StopRefusal(scope, session, http.User.Identity?.Name,
                    session.JobId is { } jobId ? await db.JobObjects.AsNoTracking().Where(o => o.JobId == jobId).Select(o => o.NativeId).ToListAsync(ct) : []) is { } refusal)
            {
                return ObjectScopeExtensions.Forbidden(refusal);
            }

            return await queue.RequestStopAsync(id, ct) ? Results.NoContent() : Results.Problem("The session is not running.", statusCode: StatusCodes.Status409Conflict);
        });
    }

    /// <summary>
    /// Why the user may not stop the session, or null. Operator stops everything; Restore operator restores of every kind; a
    /// role on an object group restores of the group's VMs (and its own) as Restore operator, backups of jobs whose VMs are all
    /// in its groups as Operator; a SQL publisher its own publishes and exports.
    /// </summary>
    internal static string? StopRefusal(UserScope scope, SessionEntity session, string? me, IReadOnlyList<string> jobObjects)
    {
        if (scope.Unlimited(UserRoles.Operator))
        {
            return null;
        }

        var own = string.Equals(session.TriggeredBy, me, StringComparison.Ordinal);
        var ownPublish = own && session.Kind is SessionKind.SqlPublish or SessionKind.SqlExport;

        // A SQL publisher (with no other role reaching restores) stops its own publishes and exports only.
        if (!scope.Unlimited(UserRoles.RestoreOperator) && !scope.HasScoped(UserRoles.ReadOnly))
        {
            return ownPublish ? null : $"Your role {Security.AppRoles.Display(UserRoles.SqlPublisher)} stops only the publishes and exports you started.";
        }

        if (IsRestoreKind(session.Kind))
        {
            return scope.Unlimited(UserRoles.RestoreOperator) || ownPublish
                   || (scope.HasScoped(UserRoles.RestoreOperator) && (own || scope.AllowsAll(UserRoles.RestoreOperator, session.Tasks.Select(t => t.ObjectNativeId))))
                ? null
                : scope.Refusal(UserRoles.RestoreOperator, $"stop {session.Name}");
        }

        if (scope.HasScoped(UserRoles.Operator))
        {
            return scope.AllowsAll(UserRoles.Operator, jobObjects) ? null : scope.Refusal(UserRoles.Operator, $"stop {session.Name}");
        }

        return $"{(scope.Global is { } global ? $"Your role {Security.AppRoles.Display(global)} stops" : "Your roles on object groups stop")} restore sessions only; " +
               $"this is a {session.Kind} session, which needs Operator.";
    }

    /// <summary>The kinds of session a restore operator may stop: restores of every kind, file and directory browsing, instant recovery.</summary>
    internal static bool IsRestoreKind(SessionKind kind) => kind is SessionKind.Restore or SessionKind.FileBrowse or SessionKind.FileRestore or SessionKind.SqlPublish
        or SessionKind.SqlRestore or SessionKind.SqlExport or SessionKind.AdExplore or SessionKind.AdRestore or SessionKind.TapeRestore or SessionKind.InstantRecovery;

    /// <summary>A namespace's restore point: the entity, its Kubernetes descriptor and its objects; or the problem why not.</summary>
    private static async Task<(RestorePointEntity? Point, KubernetesNamespaceDescriptor? Space, byte[]? Content, IResult? Problem)> NamespaceAsync(
        Guid id, AppDbContext db, RestorePointAccess access, CancellationToken ct)
    {
        var point = await db.RestorePoints.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id && r.State == RestorePointState.Available, ct);
        if (point is null)
        {
            return (null, null, null, Results.Problem("The restore point does not exist or is not available.", statusCode: StatusCodes.Status404NotFound));
        }

        await using var opened = await access.OpenRestorePointAsync(point, ct);
        var reader = opened.Reader;
        if (reader.Manifest is not { Kubernetes: { ClusterScope: false } space, Metadata: { } metadata })
        {
            return (point, null, null, Results.Problem(
                reader.Manifest.Kubernetes is { ClusterScope: true }
                    ? "The restore point holds the cluster-scoped objects of a whole-cluster run, not a namespace: restore it with the cluster restore."
                    : "The restore point is not one of a Kubernetes namespace.",
                statusCode: StatusCodes.Status400BadRequest));
        }

        await using var blob = await reader.OpenBlobAsync(metadata, ct);
        using var memory = new MemoryStream();
        await blob.CopyToAsync(memory, ct);
        return (point, space, memory.ToArray(), null);
    }

    private static void MapRestorePoints(RouteGroupBuilder points)
    {
        points.MapGet("/{id:guid}/kubernetes", async (Guid id, AppDbContext db, RestorePointAccess access, CancellationToken ct) =>
        {
            var point = await db.RestorePoints.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id && r.State == RestorePointState.Available, ct);
            if (point is null)
            {
                return Results.Problem("The restore point does not exist or is not available.", statusCode: StatusCodes.Status404NotFound);
            }

            await using var opened = await access.OpenRestorePointAsync(point, ct);
            var reader = opened.Reader;
            if (reader.Manifest is not { Kubernetes: { } space, Metadata: { } metadata })
            {
                return Results.Problem("The restore point is not one of a Kubernetes namespace.", statusCode: StatusCodes.Status400BadRequest);
            }

            byte[] content;
            await using (var blob = await reader.OpenBlobAsync(metadata, ct))
            {
                using var memory = new MemoryStream();
                await blob.CopyToAsync(memory, ct);
                content = memory.ToArray();
            }

            return Results.Ok(new KubernetesRestorePointDto(
                space.Cluster,
                space.Namespace,
                space.KubernetesVersion,
                [.. space.Volumes.Select(v => new KubernetesVolumeDto(v.Claim, v.DataPath, v.Reason, v.StorageClass, v.SizeBytes, v.VolumeMode))],
                [.. Backdafuckup.Kubernetes.KubernetesRestorePoints.Objects(content).Select(o => new KubernetesObjectDto(o.ApiVersion, o.Kind, o.Name, o.Namespace, o.Controlled, o.App, o.Needs))],
                [.. space.Hooks.Select(h => new KubernetesHookDto(h.Phase, h.Pod, h.Container, h.Command, h.ExitCode, h.Error, h.Seconds))],
                [.. space.PodVolumes.Select(v => new KubernetesPodVolumeDto(v.Pod, v.Workload, v.Volume, v.Kind, v.Source, v.OptIn, v.Platform, v.UsedBytes, v.TreeKey is not null, v.Reason))],
                [.. space.ContainerWrites.Select(w => new KubernetesContainerWriteDto(w.Pod, w.Workload, w.Container, w.LayerBytes, w.WriteBytesPerSecond))],
                space.UsageSource));
        }).WithDescription("A restore point of a Kubernetes namespace: its volumes (with or without data), its objects (with their app and, for workloads, what a restore of them brings along) and its hooks.");

        points.MapGet("/{id:guid}/kubernetes/compare", async (Guid id, AppDbContext db, RestorePointAccess access, ConnectionManager connections, TimeProvider time, CancellationToken ct) =>
        {
            var (point, space, content, problem) = await NamespaceAsync(id, db, access, ct);
            if (problem is not null)
            {
                return problem;
            }

            if (point!.ConnectionId is not { } cluster)
            {
                return Results.Problem("The cluster of this restore point is no longer connected.", statusCode: StatusCodes.Status409Conflict);
            }

            try
            {
                await using var session = await connections.OpenAsync(cluster, ct);
                var live = await ((Backdafuckup.Kubernetes.IKubernetesNamespaceReader)session).ReadObjectsAsync(space!.Namespace, ct);
                return Results.Ok(new KubernetesComparisonDto(space.Namespace, time.GetUtcNow(),
                    [.. Backdafuckup.Kubernetes.KubernetesCompare.Compare(content!, live).Select(c => new KubernetesObjectStateDto(c.ApiVersion, c.Kind, c.Name, c.App, c.Controlled, c.State))]));
            }
            catch (Exception ex) when (ex is Backdafuckup.Kubernetes.KubernetesOperationException or HttpRequestException or k8s.Autorest.HttpOperationException)
            {
                return Results.Problem($"The namespace {space!.Namespace} could not be read in its cluster: {ex.Message}", statusCode: StatusCodes.Status502BadGateway);
            }
        }).WithDescription("Compares the objects of a namespace's restore point with the live namespace: same, changed, missing (deleted since) or new (made since).");

        points.MapPost("/{id:guid}/kubernetes/restore-plan", async (
            Guid id, KubernetesRestorePlanRequestDto request, AppDbContext db, RestorePointAccess access, ConnectionManager connections, CancellationToken ct) =>
        {
            var (point, space, content, problem) = await NamespaceAsync(id, db, access, ct);
            if (problem is not null)
            {
                return problem;
            }

            var targetId = request.TargetConnectionId ?? point!.ConnectionId;
            if (targetId is not { } cluster || await db.Connections.AsNoTracking().FirstOrDefaultAsync(c => c.Id == targetId, ct) is not { Kind: Core.Hypervisor.HypervisorKind.Kubernetes } connection)
            {
                return Results.Problem("A namespace can only be restored into a Kubernetes cluster: the target connection is none (or no longer exists).", statusCode: StatusCodes.Status400BadRequest);
            }

            var target = string.IsNullOrWhiteSpace(request.TargetNamespace) ? space!.Namespace : request.TargetNamespace.Trim();
            var other = cluster != point!.ConnectionId && !string.Equals(connection.PlatformId, point.PlatformId, StringComparison.Ordinal);
            try
            {
                await using var session = await connections.OpenAsync(cluster, ct);
                var plan = await ((Backdafuckup.Kubernetes.IKubernetesRestorePlanner)session).PlanRestoreAsync(
                    space!, content!, target, request.StorageClassMap, other, request.Objects, request.OnlyClaims, ct);
                return Results.Ok(new KubernetesRestorePlanDto(
                    cluster, plan.Cluster, plan.TargetNamespace, plan.OtherCluster, plan.NamespaceExists, plan.StorageClasses, plan.DefaultStorageClass,
                    [.. plan.Volumes.Select(v => new KubernetesVolumePlanDto(v.Claim, v.SourceStorageClass, v.TargetStorageClass, v.Path, v.Reason, v.SizeBytes))],
                    plan.Warnings, plan.Errors));
            }
            catch (Exception ex) when (ex is Backdafuckup.Kubernetes.KubernetesOperationException or HttpRequestException or k8s.Autorest.HttpOperationException)
            {
                return Results.Problem($"Cluster {connection.DisplayName} could not be read for the plan: {ex.Message}", statusCode: StatusCodes.Status502BadGateway);
            }
        }).WithDescription("Previews a namespace restore into a cluster (the restore point's or another one, with StorageClasses mapped): each PVC's class and data path there (block, files, objects only, missing), warnings and what would stop it; with Objects or OnlyClaims, of what that restore brings back only. Writes nothing.");

        points.MapGet("/{id:guid}/kubernetes/object", async (Guid id, string kind, string name, bool? live, AppDbContext db, RestorePointAccess access, ConnectionManager connections, CancellationToken ct) =>
        {
            var (point, space, content, problem) = await NamespaceAsync(id, db, access, ct);
            if (problem is not null)
            {
                return problem;
            }

            string? current = null;
            if (live == true && point!.ConnectionId is { } cluster)
            {
                try
                {
                    await using var session = await connections.OpenAsync(cluster, ct);
                    var objects = await ((Backdafuckup.Kubernetes.IKubernetesNamespaceReader)session).ReadObjectsAsync(space!.Namespace, ct);
                    current = objects.FirstOrDefault(o => (string?)o["kind"] == kind && (string?)o["metadata"]?["name"] == name) is { } found
                        ? Backdafuckup.Kubernetes.KubernetesCompare.Show(found)
                        : null;
                }
                catch (Exception ex) when (ex is Backdafuckup.Kubernetes.KubernetesOperationException or HttpRequestException or k8s.Autorest.HttpOperationException)
                {
                    current = $"(the cluster could not be read: {ex.Message})";
                }
            }

            return Results.Ok(new KubernetesObjectDetailDto(kind, name, Backdafuckup.Kubernetes.KubernetesCompare.Show(content!, kind, name), current));
        }).WithDescription("An object of a namespace's restore point as stored and (live=true) as the cluster has it now; Secrets show their keys, never their values.");

        points.MapGet("/", async (AppDbContext db, Guid? jobId, Guid? copyJobId, string? vmId, string? platformId, HttpContext http, CancellationToken ct) =>
        {
            var query = db.RestorePoints.Include(r => r.Disks).Where(r => r.State == RestorePointState.Available);
            var scope = await http.ScopeAsync();
            if (!scope.ReadsAll)
            {
                // Roles on object groups: the VMs and computers of the groups.
                var visible = scope.Visible.ToList();
                query = query.Where(r => visible.Contains(r.VmNativeId) && (r.ObjectKind == RestorePointObjectKinds.Vm || r.ObjectKind == RestorePointObjectKinds.Computer));
            }

            if (jobId is { } job)
            {
                query = query.Where(r => r.JobId == job);
            }

            if (copyJobId is { } copyJob)
            {
                query = query.Where(r => r.CopyJobId == copyJob);
            }

            if (!string.IsNullOrEmpty(vmId))
            {
                query = query.Where(r => r.VmNativeId == vmId);
            }

            // Namespaces of the same name in two clusters: the cluster's platform id (BackupVmDto.PlatformId) tells them apart.
            if (!string.IsNullOrEmpty(platformId))
            {
                query = query.Where(r => r.PlatformId == platformId);
            }

            var list = await query.OrderBy(r => r.VmName).ThenByDescending(r => r.CreatedUtc).ToListAsync(ct);

            // On tape: the pools whose sets hold a copy of it.
            var ids = list.Select(r => r.Id).ToList();
            var copies = await db.TapeCopies.AsNoTracking().Where(c => c.Kind == Backdafuckup.Tape.Format.TapeFileTypes.RestorePoint && ids.Contains(c.OriginalId))
                .Join(db.MediaPools, c => c.PoolId, p => p.Id, (c, p) => new { c.OriginalId, p.Name }).ToListAsync(ct);
            var onTape = copies.GroupBy(c => c.OriginalId).ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(c => c.Name).Distinct().Order().ToList());
            return list.Select(r => r.ToDto() with { OnTape = onTape.GetValueOrDefault(r.Id) });
        });

        points.MapGet("/vms", async (AppDbContext db, TimeProvider time, string? q, Guid[]? jobId, Guid? repositoryId, string[]? content, string? consistency,
            string[]? state, int? olderThanDays, HttpContext http, CancellationToken ct) =>
        {
            var filter = new BackupVms.Filter(q, jobId, repositoryId, content, consistency, state, olderThanDays);
            if (BackupVms.Validate(filter) is { } problem)
            {
                return Results.Problem(problem, statusCode: StatusCodes.Status400BadRequest);
            }

            var scope = await http.ScopeAsync();
            var rows = await BackupVms.ListAsync(db, filter, time.GetUtcNow(), ct);
            return Results.Ok(scope.ReadsAll ? rows : rows.Where(r => r.PlatformId is null && scope.Sees(r.VmNativeId)).ToList());
        }).WithSummary("One row per VM: its jobs, the newest restore point in each and whether it missed a scheduled run")
          .WithDescription("Filters (all optional, repeatable where noted): q (part of the VM's or a job's name), jobId (repeatable; 00000000-0000-0000-0000-000000000000 = restore points without a job, i.e. of a deleted job), repositoryId, content (repeatable: ad, sql), consistency (application, crash, warning), state (repeatable: stale, nopoint, ok), olderThanDays. A VM keeps only the jobs that match. The restore points of a VM: GET /api/restore-points?vmId=…&jobId=… (for a namespace also &platformId=… of its row).");

        points.MapGet("/{id:guid}", async (Guid id, AppDbContext db, RestorePointAccess access, HttpContext http, ILoggerFactory loggers, CancellationToken ct) =>
        {
            if (await db.RestorePoints.Include(r => r.Disks).FirstOrDefaultAsync(r => r.Id == id, ct) is not { } point)
            {
                return Results.NotFound();
            }

            if ((await http.ScopeAsync()).PointRefusal(point, UserRoles.ReadOnly, $"see the restore points of {point.VmName}") is { } refusal)
            {
                return ObjectScopeExtensions.Forbidden(refusal);
            }

            // A restore point with memory has no guest details: the wizard must still know a DC, which never resumes.
            var dto = point.MemoryImageBytes is > 0 && point.DomainController != true
                ? point.ToDto() with { DomainControllerEvidence = await DomainControllerEvidence.FindAsync(db, point, ct) }
                : point.ToDto();
            var xen = point.ConnectionId is { } connectionId
                      && await db.Connections.AsNoTracking().AnyAsync(c => c.Id == connectionId && c.Kind == HypervisorKind.XenServer, ct);
            return Results.Ok(dto with
            {
                LeftOutDisks = await LeftOutDisksAsync(point, access, loggers.CreateLogger("Backdafuckup.Server.RestorePoints"), ct),
                FirmwareState = point.FirmwareStateDto(metadataCarriesNvram: xen),
            });
        });

        points.MapPost("/{id:guid}/verify", async (Guid id, bool? full, AppDbContext db, RestorePointAccess access, HttpContext http, CancellationToken ct) =>
        {
            var point = await db.RestorePoints.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);
            if (point is null)
            {
                return Results.NotFound();
            }

            if ((await http.ScopeAsync()).PointRefusal(point, UserRoles.Operator, $"verify a restore point of {point.VmName}") is { } refusal)
            {
                return ObjectScopeExtensions.Forbidden(refusal);
            }

            try
            {
                using var pinned = await access.PinRestorePointAsync(point, ct);
                var result = await pinned.Repository.VerifyAsync(id, full == true ? VerifyDepth.Full : VerifyDepth.Quick, null, ct);
                return Results.Ok(new VerifyResultDto(result.Ok, result.CheckedChunks, result.Problems));
            }
            catch (InvalidOperationException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status404NotFound);
            }
            catch (IOException ex)
            {
                // Its repository cannot be reached (an extent in maintenance or offline, a missing directory).
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        points.MapDelete("/{id:guid}", async (Guid id, AppDbContext db, RepositoryManager repositories, ConnectionManager connections, SessionQueue queue, CancellationToken ct) =>
        {
            var point = await db.RestorePoints.Include(r => r.Disks).FirstOrDefaultAsync(r => r.Id == id, ct);
            if (point is null)
            {
                return Results.NotFound();
            }

            if (await InstantRecovery.InstantRecoveryCatalog.FindUseAsync(db, id, ct) is { } use)
            {
                return Results.Problem(
                    $"The restore point runs the instant recovery of {use.VmName} (session {use.SessionId}); migrate or stop it first.", statusCode: StatusCodes.Status409Conflict);
            }

            if (point.ImmutableUntilUtc is { } until && until > DateTimeOffset.UtcNow)
            {
                return Results.Problem(
                    $"The restore point is immutable until {until:yyyy-MM-dd HH:mm} UTC (S3 Object Lock of its repository); it cannot be deleted before.", statusCode: StatusCodes.Status409Conflict);
            }

            // An available point is marked first (compare-and-set), so a scale-out move cannot switch it meanwhile.
            var repositoryId = point.RepositoryId;
            if (point.State == RestorePointState.Available)
            {
                if (await CatalogDeletes.MarkRestorePointAsync(db, id, ct) is not { } marked)
                {
                    return Results.Problem("The restore point is being moved or deleted right now; try again in a moment.", statusCode: StatusCodes.Status409Conflict);
                }

                repositoryId = marked;
            }

            try
            {
                var repository = await repositories.GetAsync(repositoryId, ct);
                await repository.DeleteRestorePointAsync(id, ct);
            }
            catch (Exception ex) when (ex is RestorePointPinnedException or ImmutableObjectException)
            {
                await CatalogDeletes.UnmarkRestorePointAsync(db, id, ct);
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await CatalogDeletes.UnmarkRestorePointAsync(db, id, ct);
                return Results.Problem($"The restore point could not be deleted: {ex.Message}", statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            var tokens = point.Disks.Where(d => d.ChangeTokenValue is not null).Select(d => new ChangeToken(d.ChangeTokenKind!, d.ChangeTokenValue!)).ToList();
            if (tokens.Count > 0 && point.ConnectionId is { } connectionId)
            {
                try
                {
                    await using var session = await connections.OpenAsync(connectionId, ct);
                    await session.ReleaseChangeTokensAsync(tokens, Core.Operations.NullOperationLog.Instance, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The next backup of this VM simply makes a full read.
                }
            }

            db.RestorePoints.Remove(point);
            await db.SaveChangesAsync(ct);
            var repositoryName = (await db.Repositories.FindAsync([repositoryId], ct))?.Name ?? "repository";
            await queue.EnqueueMaintenanceAsync(repositoryId, repositoryName, "Restore point deleted", ct);
            return Results.NoContent();
        });
    }

    private static IQueryable<BackupJob> JobQuery(AppDbContext db) =>
        db.Jobs.Include(j => j.Objects).Include(j => j.Connection).Include(j => j.Repository);

    private static async Task<HashSet<Guid>> RunningJobIdsAsync(AppDbContext db, CancellationToken ct) =>
        (await db.Sessions.Where(s => s.JobId != null && (s.State == SessionState.Queued || s.State == SessionState.Running || s.State == SessionState.Stopping))
            .Select(s => s.JobId!.Value).ToListAsync(ct)).ToHashSet();

    /// <summary>
    /// A request whose schedule or VM list is null (JSON null passes the required check): a validation problem, not a
    /// failure further on.
    /// </summary>
    private static IResult? MissingParts(SaveJobDto request)
    {
        var errors = new Dictionary<string, string[]>();
        if (request.Schedule is null)
        {
            errors["schedule"] = ["A schedule is required; kind None runs the job only by hand or after another job."];
        }

        if (request.Objects is null)
        {
            errors["objects"] = ["The list of VMs is required."];
        }

        return errors.Count == 0 ? null : Results.ValidationProblem(errors);
    }

    /// <param name="settings">The VMs' own settings, by the position of <see cref="SaveJobDto.Objects"/> (those kept on a PUT included).</param>
    private static async Task<IResult?> ValidateAsync(SaveJobDto request, Guid? id, IReadOnlyList<JobObjectSettingsDto?> settings, AppDbContext db, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            errors["name"] = ["A name is required."];
        }
        else if (await db.Jobs.AnyAsync(j => j.Name == request.Name && j.Id != id, ct))
        {
            errors["name"] = ["A job with this name already exists."];
        }

        var connectionKind = await db.Connections.Where(c => c.Id == request.ConnectionId).Select(c => (HypervisorKind?)c.Kind).FirstOrDefaultAsync(ct);
        var cluster = connectionKind == HypervisorKind.Kubernetes;

        // A folder backup's folders: absolute local paths on the computer (a drive letter; no network paths).
        var badFolders = (request.Computer?.Folders ?? []).Select(f => f.Trim()).Where(f => f.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(f, @"^[A-Za-z]:\\")).ToList();
        if (badFolders.Count > 0)
        {
            errors["computer.folders"] = [$"{string.Join(", ", badFolders)}: give folders as absolute paths on the computer, e.g. C:\\Users or D:\\Data."];
        }

        var unknownFolders = (request.Computer?.KnownFolders ?? []).Select(f => f.Trim()).Where(f => f.Length > 0 && !ComputerBackupSettingsDto.KnownFolderNames.Contains(f, StringComparer.OrdinalIgnoreCase)).ToList();
        if (unknownFolders.Count > 0)
        {
            errors["computer.knownFolders"] = [$"{string.Join(", ", unknownFolders)}: no known folder; choose from {string.Join(", ", ComputerBackupSettingsDto.KnownFolderNames)}."];
        }

        if (request.Objects.Count == 0)
        {
            errors["objects"] = [cluster ? "Select at least one namespace." : "Select at least one VM."];
        }

        // Namespaces by labels: only on a cluster, and only a selector the cluster understands.
        foreach (var selector in request.Objects.Where(o => KubernetesLabelSelector.IsJobObject(o.NativeId)))
        {
            if (!cluster)
            {
                errors["objects"] = ["Only namespaces of a Kubernetes cluster are chosen by labels."];
            }
            else if (KubernetesLabelSelector.Parse(KubernetesLabelSelector.Of(selector.NativeId)).Error is { } invalid)
            {
                errors["objects"] = [invalid];
            }
        }

        // The whole cluster: only on a cluster, once, with valid exclude patterns, and not as a namespace name.
        var wholes = request.Objects.Where(o => KubernetesClusterScope.IsJobObject(o.NativeId)).ToList();
        if (wholes.Count > 0 && !cluster)
        {
            errors["objects"] = ["Only a Kubernetes cluster is backed up as a whole."];
        }
        else if (wholes.Count > 1)
        {
            errors["objects"] = ["A job backs up its cluster as a whole once."];
        }
        else if (wholes.Count == 1 && KubernetesClusterScope.Validate(KubernetesClusterScope.Excludes(wholes[0].NativeId)) is { } badPattern)
        {
            errors["objects"] = [badPattern];
        }

        if (request.Objects.Any(o => o.NativeId == KubernetesClusterScope.Member))
        {
            errors["objects"] = ["The cluster-scoped objects come with a whole-cluster object of the job."];
        }

        // A namespace has no guest and no memory: its consistency comes from its hooks.
        if (cluster && (request.GuestProcessing || request.Objects.Any(o => o.WithMemory)))
        {
            errors["guestProcessing"] = ["Namespaces of a Kubernetes cluster have no guest processing and no snapshots with memory; hooks in their pods make them application-consistent."];
        }

        if (request.RetentionPoints is < 1 or > 10_000)
        {
            errors["retentionPoints"] = ["Keep between 1 and 10000 restore points."];
        }

        if (request.RetentionWeekly is < 0 or > 520 || request.RetentionMonthly is < 0 or > 240 || request.RetentionYearly is < 0 or > 100)
        {
            errors["retentionWeekly"] = ["Keep between 0 and 520 weekly, 0 and 240 monthly and 0 and 100 yearly restore points."];
        }

        if (connectionKind is null)
        {
            errors["connectionId"] = ["Unknown pool or cluster."];
        }

        var repository = await db.Repositories.Where(r => r.Id == request.RepositoryId).Select(r => new { r.ScaleOutId }).FirstOrDefaultAsync(ct);
        if (repository is null)
        {
            errors["repositoryId"] = ["Unknown repository."];
        }
        else if (repository.ScaleOutId is not null)
        {
            errors["repositoryId"] = ["This is an extent of a scale-out repository: choose the scale-out repository; it places each VM on an extent."];
        }

        var proxyIds = (request.ProxyIds ?? []).Distinct().ToList();
        if (proxyIds.Count > 0 && await db.Proxies.CountAsync(p => proxyIds.Contains(p.Id), ct) != proxyIds.Count)
        {
            errors["proxyIds"] = ["A chosen backup proxy does not exist (any more)."];
        }

        if (!Enum.TryParse<Backdafuckup.Core.DataMover.DiskTransportMode>(request.TransportMode, true, out _) || int.TryParse(request.TransportMode, out _))
        {
            errors["transportMode"] = [$"Unknown transport mode '{request.TransportMode}'. Use Automatic, NbdOnly or HttpExportOnly."];
        }

        if (!Enum.TryParse<GuestProcessingMode>(request.GuestProcessingMode, true, out var guestMode) || int.TryParse(request.GuestProcessingMode, out _))
        {
            errors["guestProcessingMode"] = [$"Unknown guest processing mode '{request.GuestProcessingMode}'. Use Vss or SqlSnapshot."];
        }
        else if (request.GuestProcessing && guestMode == GuestProcessingMode.SqlSnapshot && request.SqlCredentialId is null)
        {
            errors["sqlCredentialId"] = ["The SQL Server snapshot needs an account with the right to back up the databases (sysadmin): a Windows account or a SQL Server login."];
        }
        else if (request.GuestProcessing && guestMode == GuestProcessingMode.SqlSnapshot
                 && !await db.Credentials.AnyAsync(c => c.Id == request.SqlCredentialId && (c.Kind == CredentialKind.Windows || c.Kind == CredentialKind.SqlServer), ct))
        {
            errors["sqlCredentialId"] = ["Unknown account: choose a Windows account or a SQL Server login under Credentials."];
        }

        if (request.Schedule.Kind.Equals("Weekly", StringComparison.OrdinalIgnoreCase) && request.Schedule.Days.Count == 0)
        {
            errors["schedule"] = ["Select at least one weekday."];
        }

        if (request.SqlBackup is { Enabled: true } sqlBackup)
        {
            if (!SqlBackupSettingsDto.IsValidInterval(sqlBackup.LogIntervalMinutes))
            {
                errors["sqlBackup.logIntervalMinutes"] = ["Back up the transaction logs every 5, 15 or 30 minutes, or every 60 to 1440 minutes."];
            }

            if (request.SqlCredentialId is null)
            {
                errors["sqlCredentialId"] = ["SQL Server backups need an account with the right to back up the databases (sysadmin): a Windows account or a SQL Server login."];
            }
            else if (!await db.Credentials.AnyAsync(c => c.Id == request.SqlCredentialId && (c.Kind == CredentialKind.Windows || c.Kind == CredentialKind.SqlServer), ct))
            {
                errors["sqlCredentialId"] = ["Unknown account: choose a Windows account or a SQL Server login under Credentials."];
            }

            foreach (var (name, schedule) in new[] { ("fullSchedule", sqlBackup.FullSchedule), ("systemSchedule", sqlBackup.SystemSchedule) })
            {
                if (schedule is not null && schedule.Kind.Equals("Weekly", StringComparison.OrdinalIgnoreCase) && schedule.Days.Count == 0)
                {
                    errors[$"sqlBackup.{name}"] = ["Select at least one weekday."];
                }
            }
        }

        await ValidateVmSettingsAsync(request, id, settings, connectionKind, errors, db, ct);
        return errors.Count == 0 ? null : Results.ValidationProblem(errors);
    }

    /// <summary>
    /// Each VM in the job once; its own settings only for VMs of XCP-ng pools and vCenters, with known values and
    /// accounts, an account for SQL Server where its settings need one, and its SQL Server log backups in one job only.
    /// </summary>
    private static async Task ValidateVmSettingsAsync(
        SaveJobDto request, Guid? id, IReadOnlyList<JobObjectSettingsDto?> settings, HypervisorKind? connectionKind, Dictionary<string, string[]> errors, AppDbContext db, CancellationToken ct)
    {
        var twice = request.Objects.GroupBy(o => o.NativeId, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.First().Name).ToList();
        if (twice.Count > 0)
        {
            errors["objects"] = [$"{string.Join(", ", twice)}: a VM is in a job once."];
        }

        // A choice of disks that leaves nothing out counts as none, so it is checked before the empty settings are dropped.
        foreach (var (vm, index) in request.Objects.Select((o, i) => (o, i)))
        {
            if (settings[index] is not { Disks: { } disks } s)
            {
                continue;
            }

            if (!DiskSelections.IsKnown(disks))
            {
                errors[$"objects[{index}].settings"] = [$"{vm.Name}: unknown choice of disks '{disks}'. Use All, SystemOnly or Exclude."];
            }
            else if (disks == DiskSelections.Exclude && s.ExcludedDisks is null or { Count: 0 })
            {
                errors[$"objects[{index}].settings"] = [$"{vm.Name}: choose the disks to leave out, or back up all disks."];
            }
            else if (disks == DiskSelections.Exclude && s.ExcludedDisks!.Any(d => string.IsNullOrWhiteSpace(d.Key) || string.IsNullOrWhiteSpace(d.SourceDiskId)))
            {
                errors[$"objects[{index}].settings"] = [$"{vm.Name}: a disk to leave out needs its slot and its id, as the VM's list of disks names them."];
            }
        }

        var own = request.Objects.Select((o, i) => (Vm: o, Index: i, Settings: settings[i])).Where(v => v.Settings is { IsEmpty: false }).ToList();
        if (own.Count > 0 && (connectionKind is not { } ownKind || !ConnectionKinds.VmPlatforms.Contains(ownKind)))
        {
            errors["objects"] = [connectionKind == HypervisorKind.Kubernetes
                ? "Namespaces have no settings of their own: set them for the job."
                : "Computers have no settings of their own in a job: set them for the job."];
            return;
        }

        var credentialIds = own.SelectMany(v => new[] { v.Settings!.GuestCredentialId, v.Settings.SqlCredentialId }).OfType<Guid>().Distinct().ToList();
        var kinds = credentialIds.Count == 0 ? [] : await db.Credentials.AsNoTracking().Where(c => credentialIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Kind, ct);
        var defaults = new JobVmDefaults(
            request.GuestProcessing, request.GuestFailurePolicy ?? nameof(GuestFailurePolicy.CrashConsistentWithWarning), request.GuestProcessingMode, request.GuestCredentialId,
            request.SqlCredentialId, request.SqlSnapshotCopyOnly, request.SqlBackup?.Enabled == true, request.SqlBackup?.LogIntervalMinutes ?? 60, request.SqlBackup?.ExcludedDatabases ?? []);
        foreach (var (vm, index, s) in own)
        {
            var problems = new List<string>();
            if (s!.GuestFailurePolicy is { } policy && JobVmSettings.ParseEnum<GuestFailurePolicy>(policy) is null)
            {
                problems.Add($"{vm.Name}: unknown failure policy '{policy}'. Use CrashConsistentWithWarning or FailVm.");
            }

            if (s.GuestProcessingMode is { } mode && JobVmSettings.ParseEnum<GuestProcessingMode>(mode) is null)
            {
                problems.Add($"{vm.Name}: unknown guest processing mode '{mode}'. Use Vss or SqlSnapshot.");
            }

            if (s.SqlLogIntervalMinutes is { } minutes && !SqlBackupSettingsDto.IsValidInterval(minutes))
            {
                problems.Add($"{vm.Name}: back up the transaction logs every 5, 15 or 30 minutes, or every 60 to 1440 minutes.");
            }

            if (s.GuestCredentialId is { } guest && kinds.GetValueOrDefault(guest) != CredentialKind.Windows)
            {
                problems.Add($"{vm.Name}: unknown Windows credentials for the agent installation; choose them under Credentials.");
            }

            if (s.SqlCredentialId is { } sql && !(kinds.TryGetValue(sql, out var kind) && kind is CredentialKind.Windows or CredentialKind.SqlServer))
            {
                problems.Add($"{vm.Name}: unknown account for SQL Server; choose a Windows account or a SQL Server login under Credentials.");
            }

            var effective = EffectiveVmSettings.For(defaults, s, vm.WithMemory);
            if ((effective.SqlLogBackup || effective.SqlSnapshotBase) && effective.SqlCredentialId is null)
            {
                problems.Add($"{vm.Name}: SQL Server backups need an account with the right to back up the databases (sysadmin); set one for the VM or for the job.");
            }

            if (problems.Count > 0)
            {
                errors[$"objects[{index}].settings"] = [.. errors.GetValueOrDefault($"objects[{index}].settings") ?? [], .. problems];
            }
        }

        // A VM's log chain belongs to one job: two jobs taking its log backups would each see the other's as foreign.
        var logVms = request.Objects.Where((o, i) => EffectiveVmSettings.For(defaults, settings[i], o.WithMemory).SqlLogBackup).ToList();
        if (logVms.Count == 0)
        {
            return;
        }

        var others = await db.Jobs.AsNoTracking().Include(j => j.Objects)
            .Where(j => j.Id != id && j.ConnectionId == request.ConnectionId).Where(JobVmSettings.MayHaveSqlLogBackups)
            .ToListAsync(ct);
        var taken = others.SelectMany(j => j.SqlLogBackupVms().Select(o => (o.NativeId, Job: j.Name))).ToList();
        var clashes = logVms.SelectMany(vm => taken.Where(t => t.NativeId == vm.NativeId).Select(t => $"{vm.Name} (job '{t.Job}')")).Distinct().ToList();
        if (clashes.Count > 0)
        {
            errors["sqlBackup"] = [$"SQL Server log backups of a VM run in one job only; another job already takes them for {string.Join(", ", clashes)}."];
        }
    }

    /// <summary>
    /// The disks a VM's restore point does not contain, from its manifest (the catalog has only the disks it holds); null
    /// when the restore point cannot be read now (on tape only, its repository offline).
    /// </summary>
    private static async Task<IReadOnlyList<RestorePointLeftOutDiskDto>?> LeftOutDisksAsync(RestorePointEntity point, RestorePointAccess access, ILogger logger, CancellationToken ct)
    {
        if (point.ObjectKind is not (RestorePointObjectKinds.Vm or RestorePointObjectKinds.Computer) || point.State != RestorePointState.Available)
        {
            return null;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await using var opened = await access.OpenRestorePointAsync(point, timeout.Token);
            return [.. opened.Reader.Manifest.ExcludedDisks.Select(d => new RestorePointLeftOutDiskDto(d.Key, d.Name, d.CapacityBytes, d.Bootable, d.Reason))];
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogInformation(ex, "The disks left out of restore point {Id} could not be read.", point.Id);
            return null;
        }
    }

    /// <summary>
    /// After a job was saved: the SQL Server schedules of VMs that left the job or no longer have log backups go, and a
    /// shorter log interval applies from now on instead of after the next log backup.
    /// </summary>
    private static async Task AlignSqlSchedulesAsync(AppDbContext db, BackupJob job, TimeProvider time, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        foreach (var schedule in await db.SqlBackupSchedules.Where(s => s.JobId == job.Id).ToListAsync(ct))
        {
            if (!job.HasSqlLogBackup(schedule.VmNativeId))
            {
                db.SqlBackupSchedules.Remove(schedule);
                continue;
            }

            var soonest = now + TimeSpan.FromMinutes(job.SettingsFor(schedule.VmNativeId).SqlLogIntervalMinutes);
            if (schedule.NextLogUtc > soonest)
            {
                schedule.NextLogUtc = soonest;
            }
        }
    }

    private static void Apply(BackupJob job, SaveJobDto request, IReadOnlyList<JobObjectSettingsDto?> settings, TimeProvider time)
    {
        job.Name = request.Name.Trim();
        job.Description = request.Description;
        job.Enabled = request.Enabled;
        job.ConnectionId = request.ConnectionId;
        job.RepositoryId = request.RepositoryId;
        job.RetentionPoints = request.RetentionPoints;
        job.RetentionWeekly = request.RetentionWeekly;
        job.RetentionMonthly = request.RetentionMonthly;
        job.RetentionYearly = request.RetentionYearly;
        job.Schedule = request.Schedule.FromDto();
        job.MaxParallelVms = Math.Clamp(request.MaxParallelVms, 1, 16);
        job.NbdConnectionsPerDisk = Math.Clamp(request.NbdConnectionsPerDisk, 1, 12);
        job.MaxParallelDisks = Math.Clamp(request.MaxParallelDisks, 1, 8);
        job.GuestProcessing = request.GuestProcessing;
        job.KubernetesPodVolumes = request.KubernetesPodVolumes;
        job.FromStorageSnapshots = request.FromStorageSnapshots;
        job.MaxVmsPerArraySnapshot = request.MaxVmsPerArraySnapshot is { } limit ? Math.Clamp(limit, 1, 1000) : null;
        job.FailoverToStandardBackup = request.FailoverToStandardBackup;
        job.ProxyIds = [.. (request.ProxyIds ?? []).Distinct()];
        if (request.Computer is { } computer)
        {
            job.Computer.ExcludeUsbDisks = computer.ExcludeUsbDisks;
            job.Computer.CopyOnly = computer.CopyOnly;
            job.Computer.LowPriority = computer.LowPriority;
            job.Computer.MaxMbps = Math.Clamp(computer.MaxMbps, 0, 100_000);
            job.Computer.WaitOnlineMinutes = Math.Clamp(computer.WaitOnlineMinutes, 0, 720);
            job.Computer.CatchUp = computer.CatchUp;
            job.Computer.CatchUpAfterFailures = computer.CatchUpAfterFailures;
            var folders = (computer.Folders ?? []).Select(f => f.Trim()).Where(f => f.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var asked = (computer.KnownFolders ?? []).Select(f => f.Trim()).ToList();
            var known = ComputerBackupSettingsDto.KnownFolderNames.Where(n => asked.Contains(n, StringComparer.OrdinalIgnoreCase)).ToList();
            job.Computer.Mode = folders.Count > 0 || known.Count > 0 ? "Folders" : "EntireComputer";
            job.Computer.Folders = folders.Count > 0 ? string.Join('\n', folders) : null;
            job.Computer.KnownFolders = known.Count > 0 ? string.Join('\n', known) : null;
            var masks = (computer.ExcludeMasks ?? []).Select(m => m.Trim()).Where(m => m.Length > 0).ToList();
            job.Computer.ExcludeMasks = masks.Count > 0 ? string.Join('\n', masks) : null;
            var always = (computer.AlwaysReadMasks ?? ComputerBackupSettingsDto.DefaultAlwaysReadMasks).Select(m => m.Trim()).Where(m => m.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            job.Computer.AlwaysReadMasks = always.Count > 0 ? string.Join('\n', always) : null;
            job.Computer.FullReadDays = Math.Clamp(computer.FullReadDays, 0, ComputerBackupSettingsDto.MaxFullReadDays);
        }
        job.GuestFailurePolicy = Enum.TryParse<GuestFailurePolicy>(request.GuestFailurePolicy, true, out var policy) ? policy : GuestFailurePolicy.CrashConsistentWithWarning;
        job.GuestCredentialId = request.GuestCredentialId;
        job.GuestProcessingMode = Enum.TryParse<GuestProcessingMode>(request.GuestProcessingMode, true, out var mode) && !int.TryParse(request.GuestProcessingMode, out _) ? mode : GuestProcessingMode.Vss;
        job.SqlBackup = request.SqlBackup.FromDto(job.Schedule.TimeZoneId);
        job.Objects = request.Objects.Select((o, i) => new BackupJobObject
        {
            JobId = job.Id, NativeId = o.NativeId, CachedName = o.Name, Order = i, WithMemory = o.WithMemory, Settings = settings[i].ToEntity(),
        }).ToList();
        var vmsUseSql = job.Objects.Any(o => o.Settings.GuestProcessingMode == GuestProcessingMode.SqlSnapshot || o.Settings.SqlLogBackup == true);
        job.SqlCredentialId = job.GuestProcessingMode == GuestProcessingMode.SqlSnapshot || job.SqlBackup.Enabled || vmsUseSql ? request.SqlCredentialId : null;
        job.SqlSnapshotCopyOnly = request.SqlSnapshotCopyOnly;
        job.RetryCount = Math.Clamp(request.RetryCount, 0, 10);
        job.TransportMode = Enum.TryParse<Backdafuckup.Core.DataMover.DiskTransportMode>(request.TransportMode, true, out var transport) ? transport : Backdafuckup.Core.DataMover.DiskTransportMode.Automatic;
        job.NextRunUtc = job.Enabled ? ScheduleCalculator.Next(job.Schedule, time.GetUtcNow()) : null;
    }
}

/// <summary>Live updates for the web console: for every role.</summary>
[Authorize(Policy = Security.Policies.ScopedRead)]
public sealed class LiveHub(IDbContextFactory<AppDbContext> dbFactory, ObjectScope scopes, LiveAudience audience) : Hub<ILiveClient>
{
    /// <summary>
    /// Every session's updates go to users with a global role. Without one, a user gets the updates of the sessions it may
    /// see (<see cref="LiveAudience"/>), and follows single sessions: its own, and with a role on an object group the
    /// sessions whose VMs are all in its groups (their task and log updates carry every task, so a session of several teams
    /// shows its tasks as at load time instead).
    /// </summary>
    public override async Task OnConnectedAsync()
    {
        if (Context.User is { } user && SqlPublishScope.ReadsAll(user))
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, LiveGroups.Dashboard);
        }
        else if (Context.User is { } limited)
        {
            await audience.AddAsync(Context.ConnectionId, limited, Context.ConnectionAborted);
        }

        await base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        audience.Remove(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }

    public async Task JoinSession(Guid sessionId)
    {
        if (Context.User is not { } user || !SqlPublishScope.ReadsAll(user))
        {
            await using var db = await dbFactory.CreateDbContextAsync(Context.ConnectionAborted);
            var session = await db.Sessions.AsNoTracking().Include(s => s.Tasks).FirstOrDefaultAsync(s => s.Id == sessionId, Context.ConnectionAborted);
            var own = session is not null && string.Equals(session.TriggeredBy, Context.User?.Identity?.Name, StringComparison.Ordinal);
            if (!own)
            {
                var scope = await scopes.ForAsync(Context.User ?? new System.Security.Claims.ClaimsPrincipal(), Context.ConnectionAborted);
                var objects = session is null ? [] : session.Tasks.Select(t => t.ObjectNativeId).ToList();
                if (session?.JobId is { } jobId)
                {
                    objects.AddRange(await db.JobObjects.AsNoTracking().Where(o => o.JobId == jobId).Select(o => o.NativeId).ToListAsync(Context.ConnectionAborted));
                }

                if (session is null || !scope.HasScoped(UserRoles.ReadOnly) || !scope.AllowsAll(UserRoles.ReadOnly, objects))
                {
                    throw new HubException("Only the sessions you started, or whose VMs are all in your groups.");
                }
            }
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, LiveGroups.Session(sessionId));
    }

    public Task LeaveSession(Guid sessionId) => Groups.RemoveFromGroupAsync(Context.ConnectionId, LiveGroups.Session(sessionId));
}

public sealed class SignalRLiveNotifier(IHubContext<LiveHub, ILiveClient> hub, LiveAudience audience, ILogger<SignalRLiveNotifier> logger) : ILiveNotifier
{
    public async Task SessionUpdatedAsync(SessionSummaryDto session)
    {
        var sends = new List<Task> { hub.Clients.Group(LiveGroups.Dashboard).SessionUpdated(session), hub.Clients.Group(LiveGroups.Session(session.Id)).SessionUpdated(session) };
        if (!audience.IsEmpty)
        {
            try
            {
                // Users without a global role: the sessions they may see.
                if (await audience.ForAsync(session.Id, session.TriggeredBy, session.JobId, CancellationToken.None) is { Count: > 0 } connections)
                {
                    sends.Add(hub.Clients.Clients(connections).SessionUpdated(session));
                }
            }
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or Npgsql.NpgsqlException or TimeoutException)
            {
                logger.LogWarning(ex, "Live update of session {Session} for users with roles on object groups not sent", session.Id);
            }
        }

        await Task.WhenAll(sends);
    }

    public Task TaskUpdatedAsync(SessionTaskDto task) => hub.Clients.Group(LiveGroups.Session(task.SessionId)).TaskUpdated(task);

    public Task LogEntryUpsertedAsync(LogEntryDto entry) => hub.Clients.Group(LiveGroups.Session(entry.SessionId)).LogEntryUpserted(entry);

    public Task DataPathUpdatedAsync(Guid sessionId, DataPathDto path) => hub.Clients.Group(LiveGroups.Session(sessionId)).DataPathUpdated(sessionId, path);
}

/// <summary>Rejects state-changing API requests without the custom CSRF header.</summary>
public sealed class CsrfHeaderMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        // The agent interface (/api/agent/*) authenticates with the agent key, and scripts with an API token, not with a
        // cookie a browser sends on its own: no CSRF header needed for them.
        if (request.Path.StartsWithSegments("/api") && !request.Path.StartsWithSegments("/api/agent") && !context.User.IsTokenRequest()
            && !HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)
            && !request.Headers.ContainsKey(ApiHeaders.Csrf))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return context.Response.WriteAsJsonAsync(new { title = $"Missing {ApiHeaders.Csrf} header." });
        }

        return next(context);
    }
}
