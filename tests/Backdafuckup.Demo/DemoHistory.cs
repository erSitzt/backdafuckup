using System.Globalization;
using Backdafuckup.Contracts;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;
using Backdafuckup.Core.Repository;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Demo;

/// <summary>
/// Writes a made-up history of 14 days into the catalog: every job's nightly sessions with their VMs, log lines,
/// metrics, data paths and throughput samples, the restore points they made, and the space the repository used. Mostly
/// successes, one warning in the last night, one failed run and one retried VM, as a real fortnight looks.
/// </summary>
internal static class DemoHistory
{
    private const int Days = 14;

    /// <summary>The first hop's interfaces: the hosts' backup network and the server's.</summary>
    private const string BackupSubnet = "198.51.100.0/24";

    public static async Task WriteAsync(DemoInstance demo, CancellationToken ct)
    {
        await using var db = await demo.CatalogAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var zone = TimeZoneInfo.FindSystemTimeZoneById(DemoCompany.TimeZone);
        var connection = await db.Connections.SingleAsync(ct);
        var repository = await db.Repositories.SingleAsync(r => r.Name == "Primary", ct);
        var jobs = await db.Jobs.Include(j => j.Objects).OrderBy(j => j.Name).ToListAsync(ct);
        var inventory = await db.Inventory.Where(i => i.ConnectionId == connection.Id).ToListAsync(ct);
        var vms = inventory.Where(i => i.Kind == InventoryKind.Vm).ToDictionary(i => i.Name, StringComparer.Ordinal);
        var hosts = inventory.Where(i => i.Kind == InventoryKind.Host).ToDictionary(i => i.NativeId, StringComparer.Ordinal);
        var network = inventory.Single(i => i.Kind == InventoryKind.Network && i.Name == "Server LAN");
        var vdis = demo.Pool.Records("VDI");
        var srNames = demo.Pool.Records("SR").ToDictionary(r => demo.Pool.Ref("SR", (string)r["uuid"]!)!, r => (string)r["name_label"]!, StringComparer.Ordinal);
        var random = new Random(20261130);
        var stored = new SortedDictionary<DateOnly, long>();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);

        foreach (var job in jobs)
        {
            var spec = DemoCompany.Jobs.All.Single(j => j.Name == job.Name);
            var time = TimeOnly.ParseExact(spec.Time, "HH:mm", CultureInfo.InvariantCulture);
            var starts = Enumerable.Range(0, Days + 1)
                .Select(d => Utc(today.AddDays(-d), time, zone))
                .Where(t => t < now.AddMinutes(-90))
                .Take(Days)
                .Reverse()
                .ToList();
            var machines = job.Objects.OrderBy(o => o.Order).Select(o => DemoCompany.Vms.Single(v => v.Name == o.CachedName)).ToList();
            var previous = new Dictionary<string, Guid>(StringComparer.Ordinal);
            SessionEntity? last = null;
            for (var run = 0; run < starts.Count; run++)
            {
                var plan = new RunPlan(job, spec, machines, starts[run], run, starts.Count, now);
                last = WriteRun(db, plan, connection, repository, vms, hosts, network, vdis, srNames, random, previous, stored, zone);
            }

            if (last is not null)
            {
                job.LastRunUtc = last.StartedUtc;
                job.LastResult = last.State switch
                {
                    SessionState.Warning => SessionResult.Warning,
                    SessionState.Failed => SessionResult.Failed,
                    _ => SessionResult.Success,
                };
            }
        }

        WriteOtherSessions(db, repository, vms, now);

        // Opened once at its real (temporary) directory, the repository stays open under the path it is shown with.
        await demo.Services.GetRequiredService<RepositoryManager>().GetAsync(repository.Id, ct);
        WriteSpace(db, demo, repository, stored, today, zone);
        await db.SaveChangesAsync(ct);
    }

    private static DateTimeOffset Utc(DateOnly day, TimeOnly time, TimeZoneInfo zone) =>
        new(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(time), zone), TimeSpan.Zero);

    /// <summary>One night of one job.</summary>
    private sealed record RunPlan(BackupJob Job, DemoJob Spec, IReadOnlyList<DemoVm> Machines, DateTimeOffset Start, int Run, int Runs, DateTimeOffset Now)
    {
        public bool First => Run == 0;

        public bool Last => Run == Runs - 1;

        /// <summary>Nights ago (0: the last one).</summary>
        public int Age => Runs - 1 - Run;
    }

    /// <summary>What went wrong for a VM in a run, if anything.</summary>
    private enum Mishap
    {
        None,

        /// <summary>The guest's VSS writers did not freeze in time: a crash-consistent restore point with a warning.</summary>
        VssTimeout,

        /// <summary>The NBD connection broke; the second attempt succeeded.</summary>
        Retried,

        /// <summary>The snapshot could not be taken; no restore point.</summary>
        Failed,
    }

    private static Mishap MishapOf(RunPlan plan, DemoVm vm) => (plan.Job.Name, vm.Name, plan.Age) switch
    {
        (DemoCompany.Jobs.Business, "rds-02", 0) => Mishap.VssTimeout,
        (DemoCompany.Jobs.Linux, "mail-01", 4) => Mishap.Retried,
        (DemoCompany.Jobs.Files, "file-01", 8) => Mishap.Failed,
        _ => Mishap.None,
    };

    private static SessionEntity WriteRun(
        AppDbContext db, RunPlan plan, HypervisorConnection connection, BackupRepositoryEntity repository,
        Dictionary<string, InventoryEntry> vms, Dictionary<string, InventoryEntry> hosts, InventoryEntry network,
        IReadOnlyList<System.Text.Json.Nodes.JsonObject> vdis, Dictionary<string, string> srNames, Random random,
        Dictionary<string, Guid> previous, SortedDictionary<DateOnly, long> stored, TimeZoneInfo zone)
    {
        var session = new SessionEntity
        {
            Id = Guid.CreateVersion7(plan.Start),
            Kind = SessionKind.Backup,
            JobId = plan.Job.Id,
            RepositoryId = repository.Id,
            Name = plan.Job.Name,
            TriggeredBy = "Schedule",
            RunMode = SessionRunMode.Incremental,
            CreatedUtc = plan.Start,
            StartedUtc = plan.Start.AddSeconds(1),
            Progress = 100,
            ObjectKind = RestorePointObjectKinds.Vm,
        };
        db.Sessions.Add(session);
        var log = new List<SessionLogEntry>();
        void Log(DateTimeOffset at, string message, Guid? task = null, string? key = null, LogSeverity severity = LogSeverity.Info) =>
            log.Add(new SessionLogEntry { SessionId = session.Id, TaskId = task, TimestampUtc = at, Severity = severity, Message = message, Key = key });

        Log(session.StartedUtc.Value, $"Job started (incremental), {plan.Machines.Count} VM(s), repository {repository.Name}.");

        // Two VMs at a time (the job's limit): each starts when a lane is free.
        var lanes = new[] { session.StartedUtc.Value.AddSeconds(2), session.StartedUtc.Value.AddSeconds(4) };
        var totals = new List<TransferMetricsDto>();
        var flows = new List<Flow>();
        int succeeded = 0, warnings = 0, failed = 0;
        foreach (var vm in plan.Machines)
        {
            var lane = lanes[0] <= lanes[1] ? 0 : 1;
            var started = lanes[lane];
            var mishap = MishapOf(plan, vm);
            var entry = vms[vm.Name];
            var task = new SessionTaskEntity
            {
                Id = Guid.CreateVersion7(started),
                SessionId = session.Id,
                ObjectNativeId = entry.NativeId,
                ObjectName = vm.Name,
                Attempt = mishap == Mishap.Retried ? 2 : 1,
                StartedUtc = started,
                Progress = 100,
            };
            session.Tasks.Add(task);
            var disks = vdis.Where(d => ((string)d["name_label"]!).StartsWith(vm.Name + " ", StringComparison.Ordinal))
                .OrderBy(d => (string)d["name_label"]!, StringComparer.Ordinal)
                .ToList();
            var storage = srNames[(string)disks[0]["SR"]!];
            var snapshotSeconds = 6 + random.NextDouble() * 9;
            var at = started;

            if (plan.Spec.GuestProcessing && vm.Windows)
            {
                Log(at, $"{vm.Name}: Guest agent: VSS freeze requested ({(plan.Spec.Sql ? "SQL Server snapshot backup" : "all writers")}).", task.Id);
                at = at.AddSeconds(14 + random.NextDouble() * 20);
            }
            else
            {
                at = at.AddSeconds(4 + random.NextDouble() * 6);
            }

            if (mishap == Mishap.Failed)
            {
                at = at.AddSeconds(31);
                task.State = SessionState.Failed;
                task.EndedUtc = at;
                task.Progress = 0;
                task.Error = $"The snapshot of {vm.Name} could not be created: storage '{srNames[(string)disks[^1]["SR"]!]}' reported SR_BACKEND_FAILURE_44 (not enough space for the snapshot of {vm.Name} D:).";
                Log(at, $"{vm.Name}: {task.Error}", task.Id, $"{task.Id}:snapshot", LogSeverity.Error);
                Log(at.AddSeconds(1), $"{vm.Name}: Backup failed; no restore point.", task.Id, $"{task.Id}:summary", LogSeverity.Error);
                failed++;
                lanes[lane] = at.AddSeconds(2);
                continue;
            }

            at = at.AddSeconds(snapshotSeconds);
            var free = 100.0 * (1 - (storage == "san-gold-01" ? 15.0 / 24 : 21.0 / 40));
            Log(at, $"{vm.Name}: Snapshot {vm.Name} backdafuckup {TimeZoneInfo.ConvertTime(started, zone):yyyy-MM-dd HH:mm} created in {snapshotSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s: {disks.Count} disk(s) on '{storage}' ({free.ToString("0.0", CultureInfo.InvariantCulture)} % free).", task.Id, $"{task.Id}:snapshot");
            var consistency = plan.Spec.GuestProcessing && vm.Windows ? "application" : "crash";
            string? consistencyReason = null;
            if (mishap == Mishap.VssTimeout)
            {
                consistency = "crash";
                consistencyReason = "The VSS writer 'Remote Desktop Services' did not freeze within 10 s; crash-consistent backup.";
                Log(at, $"{vm.Name}: {consistencyReason}", task.Id, severity: LogSeverity.Warning);
            }
            else if (plan.Spec.GuestProcessing && vm.Windows)
            {
                Log(at, $"{vm.Name}: Guest processing: {(plan.Spec.Sql ? "3 database(s) and the system databases held by the T-SQL snapshot backup" : "VSS writers frozen and thawed")}; application-consistent.", task.Id);
            }

            if (disks.Count > 1)
            {
                Log(at, $"{vm.Name}: Processing up to {Math.Min(2, disks.Count)} of {disks.Count} disks in parallel.", task.Id);
            }

            var diskMetrics = new List<DiskMetricsDto>();
            var pointDisks = new List<RestorePointDisk>();
            var vmEnd = at;
            for (var i = 0; i < disks.Count; i++)
            {
                var disk = disks[i];
                var name = (string)disk["name_label"]!;
                var capacity = (long)disk["virtual_size"]!;
                var metrics = DiskRun(vm, capacity, plan.First, random);
                var diskStart = at.AddSeconds(i >= 2 ? diskMetrics[i - 2].Metrics.Seconds : 0);
                var diskEnd = diskStart.AddSeconds(metrics.Seconds);
                vmEnd = diskEnd > vmEnd ? diskEnd : vmEnd;
                var mode = plan.First ? "Full" : "Cbt";
                if (plan.First)
                {
                    Log(diskStart, $"{vm.Name}: Disk {name}: full backup (no earlier restore point of this disk).", task.Id);
                }
                else
                {
                    Log(diskStart, $"{vm.Name}: Disk {name}: {VmBackupTask.Format(metrics.ReadBytes)} changed since the previous backup.", task.Id);
                }

                Log(diskEnd, $"{vm.Name}: Disk {name}: {mode} via nbd: {MetricsText.Describe(metrics)}.", task.Id, $"{task.Id}:disk-{i}");
                diskMetrics.Add(new DiskMetricsDto
                {
                    Key = i.ToString(CultureInfo.InvariantCulture),
                    Name = name,
                    CapacityBytes = capacity,
                    State = "Succeeded",
                    Mode = mode,
                    FullReason = plan.First ? "No earlier restore point" : null,
                    Transport = "nbd",
                    Metrics = metrics,
                });
                pointDisks.Add(new RestorePointDisk
                {
                    DiskKey = i.ToString(CultureInfo.InvariantCulture),
                    SourceDiskId = (string)disk["uuid"]!,
                    Name = name,
                    CapacityBytes = capacity,
                    StorageName = srNames[(string)disk["SR"]!],
                    Mode = plan.First ? DiskBackupMode.Full : DiskBackupMode.Cbt,
                    FullReason = plan.First ? "No earlier restore point" : null,
                    ReadBytes = metrics.ReadBytes,
                    NewStoredBytes = metrics.StoredBytes,
                });
                flows.Add(new Flow(diskStart, diskEnd, metrics, srNames[(string)disk["SR"]!], vm.Host));
            }

            if (mishap == Mishap.Retried)
            {
                Log(at.AddSeconds(40), $"{vm.Name}: Attempt 1 failed: the NBD connection to xcp-0{vm.Host + 1}.{DemoCompany.Domain}:10809 was reset after 3.1 GB; retrying in 5 minutes.", task.Id, severity: LogSeverity.Warning);
                vmEnd = vmEnd.AddMinutes(5);
            }

            // Removing the snapshot (XAPI coalesces in the background) and keeping the change tracking data.
            vmEnd = vmEnd.AddSeconds(9 + random.NextDouble() * 12);
            var vmMetrics = Sum(diskMetrics.Select(d => d.Metrics), (vmEnd - started).TotalSeconds) with { Disks = diskMetrics };
            Log(vmEnd, $"{vm.Name}: Snapshot removed; change tracking data kept for the next incremental backup.", task.Id);
            Log(vmEnd.AddSeconds(1), $"{vm.Name}: Backup finished ({(plan.First ? "Full" : "Incremental")}): {MetricsText.Describe(vmMetrics)}.", task.Id, $"{task.Id}:summary");
            task.EndedUtc = vmEnd.AddSeconds(1);
            task.State = mishap == Mishap.VssTimeout ? SessionState.Warning : SessionState.Succeeded;
            task.ReadBytes = vmMetrics.ReadBytes;
            task.TransferredBytes = vmMetrics.StoredBytes;
            task.Metrics = vmMetrics;
            totals.Add(vmMetrics);
            if (mishap == Mishap.VssTimeout)
            {
                warnings++;
            }
            else
            {
                succeeded++;
            }

            var point = new RestorePointEntity
            {
                Id = Guid.CreateVersion7(started),
                RepositoryId = repository.Id,
                JobId = plan.Job.Id,
                JobName = plan.Job.Name,
                SessionId = session.Id,
                ConnectionId = connection.Id,
                PlatformId = connection.PlatformId!,
                VmNativeId = entry.NativeId,
                VmName = vm.Name,
                CreatedUtc = started.AddSeconds(snapshotSeconds),
                Kind = previous.ContainsKey(vm.Name) ? RestorePointKind.Incremental : RestorePointKind.Full,
                State = RestorePointState.Available,
                LogicalBytes = vmMetrics.TotalBytes,
                NewStoredBytes = vmMetrics.StoredBytes,
                Consistency = consistency,
                ConsistencyReason = consistencyReason,
                ConsistencyWarning = mishap == Mishap.VssTimeout,
                SqlDatabaseCount = plan.Spec.Sql ? 7 : null,
                SqlUserDatabaseCount = plan.Spec.Sql ? 3 : null,
                SqlConsistentCount = plan.Spec.Sql ? 7 : null,
                DomainController = vm.Name.StartsWith("dc-", StringComparison.Ordinal) ? true : null,
                AdDomain = vm.Name.StartsWith("dc-", StringComparison.Ordinal) ? DemoCompany.Domain : null,
                Vm = new VmDescriptor
                {
                    VmId = entry.NativeId,
                    Name = vm.Name,
                    VCpus = vm.VCpus,
                    MemoryBytes = vm.MemoryGiB * DemoCompany.GiB,
                    Firmware = "uefi",
                    OsName = vm.Os,
                    Nics = [new VmNic("0", $"aa:bb:cc:00:{vm.Host:x2}:{DemoCompany.Vms.ToList().IndexOf(vm):x2}", network.NativeId, network.Name, 1500)],
                },
                Disks = pointDisks,
            };
            db.RestorePoints.Add(point);
            previous[vm.Name] = point.Id;
            task.RestorePointId = point.Id;
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(point.CreatedUtc, zone).DateTime);
            stored[day] = stored.GetValueOrDefault(day) + point.NewStoredBytes;
            lanes[lane] = task.EndedUtc.Value.AddSeconds(1);
        }

        var end = lanes.Max().AddSeconds(2);
        session.EndedUtc = end;
        var seconds = (end - session.StartedUtc.Value).TotalSeconds;
        var sessionMetrics = Sum(totals, seconds);
        session.Metrics = sessionMetrics;
        session.ProcessedBytes = sessionMetrics.ProcessedBytes;
        session.ReadBytes = sessionMetrics.ReadBytes;
        session.TransferredBytes = sessionMetrics.StoredBytes;
        session.State = failed > 0 ? SessionState.Failed : warnings > 0 ? SessionState.Warning : SessionState.Succeeded;
        session.Summary = $"{succeeded} succeeded, {warnings} warning(s), {failed} failed.";
        session.DataPath = DataPath(session, connection, repository, flows, hosts);
        Log(end, $"Session finished: {session.State}. {session.Summary}", severity: session.State switch
        {
            SessionState.Failed => LogSeverity.Error,
            SessionState.Warning => LogSeverity.Warning,
            _ => LogSeverity.Info,
        });
        db.SessionLog.AddRange(log);
        db.SessionSamples.AddRange(Samples(session, flows));
        return session;
    }

    /// <summary>One disk's read in a run: a full reads what is in use, an incremental what changed since the night before.</summary>
    private static TransferMetricsDto DiskRun(DemoVm vm, long capacity, bool full, Random random)
    {
        var inUse = (long)(capacity * UsedShare(vm));
        var changeRate = vm.Name switch
        {
            var n when n.StartsWith("sql-", StringComparison.Ordinal) => 0.045,
            var n when n.StartsWith("rds-", StringComparison.Ordinal) => 0.035,
            var n when n.StartsWith("erp-", StringComparison.Ordinal) => 0.025,
            "mail-01" or "monitoring-01" => 0.03,
            "file-01" => 0.006,
            _ => 0.012,
        };
        var read = full ? inUse : (long)(inUse * changeRate * (0.6 + random.NextDouble() * 0.9));
        var zero = full ? capacity - inUse : (long)(read * 0.04);
        var deduped = (long)((full ? inUse : read) * (0.08 + random.NextDouble() * 0.12));
        var fresh = (full ? inUse : read) - deduped - (full ? 0 : zero);
        // Fulls read sequentially; incrementals read scattered changed blocks, which is slower.
        var rate = (full ? 480e6 : 190e6) * (0.75 + random.NextDouble() * 0.5);
        var seconds = Math.Max(3, read / rate);
        var source = 0.62 + random.NextDouble() * 0.2;
        return new TransferMetricsDto
        {
            TotalBytes = capacity,
            ProcessedBytes = capacity,
            ReadBytes = read,
            UnchangedBytes = full ? 0 : capacity - read,
            ZeroBytes = zero,
            DedupedBytes = deduped,
            NewDataBytes = fresh,
            StoredBytes = (long)(fresh / (1.9 + random.NextDouble() * 0.8)),
            Seconds = seconds,
            SourceLoad = source,
            ProcessingLoad = 0.18 + random.NextDouble() * 0.15,
            TargetLoad = 0.06 + random.NextDouble() * 0.1,
        };
    }

    /// <summary>How full a VM's disks are.</summary>
    private static double UsedShare(DemoVm vm) => vm.Name switch
    {
        "file-01" => 0.71,
        var n when n.StartsWith("sql-", StringComparison.Ordinal) => 0.58,
        var n when n.StartsWith("web-", StringComparison.Ordinal) => 0.34,
        var n when n.StartsWith("dc-", StringComparison.Ordinal) => 0.42,
        _ => 0.5,
    };

    private static TransferMetricsDto Sum(IEnumerable<TransferMetricsDto> parts, double seconds)
    {
        var list = parts.ToList();
        double Weighted(Func<TransferMetricsDto, double> load) =>
            list.Sum(m => m.Seconds) is > 0 and var total ? list.Sum(m => load(m) * m.Seconds) / total : 0;
        return new TransferMetricsDto
        {
            TotalBytes = list.Sum(m => m.TotalBytes),
            ProcessedBytes = list.Sum(m => m.ProcessedBytes),
            ReadBytes = list.Sum(m => m.ReadBytes),
            UnchangedBytes = list.Sum(m => m.UnchangedBytes),
            ZeroBytes = list.Sum(m => m.ZeroBytes),
            DedupedBytes = list.Sum(m => m.DedupedBytes),
            NewDataBytes = list.Sum(m => m.NewDataBytes),
            StoredBytes = list.Sum(m => m.StoredBytes),
            Seconds = seconds,
            SourceLoad = Weighted(m => m.SourceLoad),
            ProcessingLoad = Weighted(m => m.ProcessingLoad),
            TargetLoad = Weighted(m => m.TargetLoad),
        };
    }

    /// <summary>A disk's data on its way: when it ran, what it moved, from which storage through which host.</summary>
    private sealed record Flow(DateTimeOffset Start, DateTimeOffset End, TransferMetricsDto Metrics, string Storage, int Host);

    /// <summary>The way of the session's data: from the pool's storage over NBD to this server, into the repository.</summary>
    private static DataPathDto DataPath(SessionEntity session, HypervisorConnection connection, BackupRepositoryEntity repository, List<Flow> flows, Dictionary<string, InventoryEntry> hosts)
    {
        var start = session.StartedUtc!.Value;
        var end = session.EndedUtc!.Value;
        var repositoryId = $"repository:{repository.Id:N}";
        var nodes = new List<DataPathNodeDto>();
        var edges = new List<DataPathEdgeDto>();
        var server = new DataPathInterfaceDto("ens224", "198.51.100.5", BackupSubnet, 10_000_000_000);
        foreach (var group in flows.GroupBy(f => f.Storage))
        {
            var sourceId = $"source:{connection.Id:N}/{group.Key}";
            nodes.Add(new DataPathNodeDto(sourceId, DataPathNodeKinds.Source, group.Key, connection.DisplayName) { Roles = ["source"], Busy = group.Average(f => f.Metrics.SourceLoad) });
            var read = group.Sum(f => f.Metrics.ReadBytes);
            var active = Active(group);
            var host = group.First().Host;
            edges.Add(new DataPathEdgeDto($"{sourceId}>server>Data>nbd", sourceId, "server", DataPathEdgeKinds.Data, "nbd")
            {
                Bytes = read,
                ActiveSeconds = active,
                AverageBytesPerSecond = read / Math.Max(1, active),
                Buckets = Buckets(start, end, group, f => f.Metrics.ReadBytes),
                Busy = group.Average(f => f.Metrics.SourceLoad),
                FromInterface = new DataPathInterfaceDto(string.Empty, $"198.51.100.{11 + host}", BackupSubnet, 10_000_000_000),
                ToInterface = server,
                LinkUse = read / Math.Max(1, active) / 1.25e9,
            });
        }

        nodes.Add(new DataPathNodeDto("server", DataPathNodeKinds.Server, "Backup server") { Roles = ["read", "process", "metadata"], Busy = flows.Count == 0 ? 0 : flows.Average(f => f.Metrics.ProcessingLoad) });
        nodes.Add(new DataPathNodeDto(repositoryId, DataPathNodeKinds.Repository, repository.Name) { Roles = ["store"] });
        var storedBytes = flows.Sum(f => f.Metrics.StoredBytes);
        var storeActive = Active(flows);
        edges.Add(new DataPathEdgeDto($"server>{repositoryId}>Data>local", "server", repositoryId, DataPathEdgeKinds.Data, "local")
        {
            Bytes = storedBytes,
            ActiveSeconds = storeActive,
            AverageBytesPerSecond = storedBytes / Math.Max(1, storeActive),
            Buckets = Buckets(start, end, flows, f => f.Metrics.StoredBytes),
            Busy = flows.Count == 0 ? 0 : flows.Average(f => f.Metrics.TargetLoad),
        });
        return new DataPathDto
        {
            StartedUtc = start,
            UpdatedUtc = end,
            Nodes = nodes,
            Edges = edges,
        };
    }

    /// <summary>Seconds in which at least one of the flows ran.</summary>
    private static double Active(IEnumerable<Flow> flows)
    {
        var total = 0.0;
        DateTimeOffset? until = null;
        foreach (var flow in flows.OrderBy(f => f.Start))
        {
            var from = until is { } u && u > flow.Start ? u : flow.Start;
            if (flow.End > from)
            {
                total += (flow.End - from).TotalSeconds;
                until = flow.End;
            }
        }

        return total;
    }

    private static List<long> Buckets(DateTimeOffset start, DateTimeOffset end, IEnumerable<Flow> flows, Func<Flow, long> bytes)
    {
        var buckets = new long[(int)Math.Ceiling((end - start).TotalSeconds / 900)];
        foreach (var flow in flows)
        {
            var seconds = Math.Max(1, (flow.End - flow.Start).TotalSeconds);
            for (var s = 0; s < seconds; s += 10)
            {
                var bucket = Math.Min(buckets.Length - 1, (int)((flow.Start - start).TotalSeconds + s) / 900);
                buckets[bucket] += (long)(bytes(flow) * Math.Min(10, seconds - s) / seconds);
            }
        }

        return [.. buckets];
    }

    /// <summary>The running totals every 10 seconds, as the throughput chart reads them.</summary>
    private static IEnumerable<SessionSampleEntity> Samples(SessionEntity session, List<Flow> flows)
    {
        var start = session.StartedUtc!.Value;
        var length = (int)(session.EndedUtc!.Value - start).TotalSeconds;
        for (var second = 10; second <= length + 9; second += 10)
        {
            var at = start.AddSeconds(Math.Min(second, length));
            double Done(Flow f) => at <= f.Start ? 0 : at >= f.End ? 1 : (at - f.Start).TotalSeconds / (f.End - f.Start).TotalSeconds;
            yield return new SessionSampleEntity
            {
                SessionId = session.Id,
                Second = Math.Min(second, length),
                ProcessedBytes = (long)flows.Sum(f => f.Metrics.ProcessedBytes * Done(f)),
                ReadBytes = (long)flows.Sum(f => f.Metrics.ReadBytes * Done(f)),
                StoredBytes = (long)flows.Sum(f => f.Metrics.StoredBytes * Done(f)),
            };
        }
    }

    /// <summary>What else happens in a fortnight: restores by the restore operator, the weekly maintenance.</summary>
    private static void WriteOtherSessions(AppDbContext db, BackupRepositoryEntity repository, Dictionary<string, InventoryEntry> vms, DateTimeOffset now)
    {
        SessionEntity Add(SessionKind kind, string name, string by, DateTimeOffset start, TimeSpan length, string summary, string? objectKind, params string[] lines)
        {
            var session = new SessionEntity
            {
                Id = Guid.CreateVersion7(start),
                Kind = kind,
                RepositoryId = repository.Id,
                Name = name,
                TriggeredBy = by,
                CreatedUtc = start,
                StartedUtc = start,
                EndedUtc = start + length,
                State = SessionState.Succeeded,
                Progress = 100,
                Summary = summary,
                ObjectKind = objectKind,
            };
            db.Sessions.Add(session);
            var at = start;
            foreach (var line in lines.Append($"Session finished: Succeeded. {summary}"))
            {
                db.SessionLog.Add(new SessionLogEntry { SessionId = session.Id, TimestampUtc = at, Severity = LogSeverity.Info, Message = line });
                at = at.AddSeconds(length.TotalSeconds / (lines.Length + 1));
            }

            return session;
        }

        var restored = Add(SessionKind.Restore, "Restore erp-app-02", "t.berger", Day(now, 5, 10, 12), TimeSpan.FromMinutes(23),
            "erp-app-02 restored as erp-app-02-restored on xcp-02 (320.0 GB, 2 disk(s)).", RestorePointObjectKinds.Vm,
            "Restore of erp-app-02 from the restore point of the night before, as a new VM erp-app-02-restored on storage san-gold-01, network Server LAN, powered off.",
            "erp-app-02-restored: disk erp-app-02 C: written (120.0 GB, 41.2 GB of data) at 612.4 MB/s.",
            "erp-app-02-restored: disk erp-app-02 D: written (200.0 GB, 96.8 GB of data) at 588.1 MB/s.");
        db.SessionTasks.Add(new SessionTaskEntity
        {
            SessionId = restored.Id, ObjectNativeId = vms["erp-app-02"].NativeId, ObjectName = "erp-app-02", State = SessionState.Succeeded, Attempt = 1,
            StartedUtc = restored.StartedUtc, EndedUtc = restored.EndedUtc, Progress = 100,
        });
        Add(SessionKind.FileRestore, "Restore files file-01", "t.berger", Day(now, 1, 9, 41), TimeSpan.FromSeconds(48),
            "14 file(s) and 2 folder(s) restored into file-01 (D:\\Shares\\Finance), 182.4 MB; existing files kept.", RestorePointObjectKinds.Vm,
            "Restore of 14 file(s) and 2 folder(s) from file-01 (restore point of the night before) through the guest agent into D:\\Shares\\Finance.",
            "Existing files are kept: the restored ones get the suffix (restored).");
        for (var week = 0; week < 2; week++)
        {
            Add(SessionKind.RepositoryMaintenance, $"Maintenance {repository.Name}", "Schedule", Day(now, 2 + week * 7, 4, 0), TimeSpan.FromMinutes(17 + week * 4),
                week == 0 ? "18 432 unreferenced chunk(s) removed, 41.6 GB freed." : "16 907 unreferenced chunk(s) removed, 38.0 GB freed.", null,
                "Verifying the chunks of 224 restore point(s).", "Removing chunks no restore point refers to.");
        }
    }

    /// <summary>A time some days ago, local to the demo company.</summary>
    private static DateTimeOffset Day(DateTimeOffset now, int daysAgo, int hour, int minute)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(DemoCompany.TimeZone);
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime).AddDays(-daysAgo);
        return Utc(day, new TimeOnly(hour, minute), zone);
    }

    /// <summary>The repository's volume: what the restore points take plus the repository's own files, sampled daily.</summary>
    private static void WriteSpace(AppDbContext db, DemoInstance demo, BackupRepositoryEntity repository, SortedDictionary<DateOnly, long> stored, DateOnly today, TimeZoneInfo zone)
    {
        const long total = 8 * DemoCompany.TiB;
        var used = 140L * DemoCompany.GiB;
        for (var day = today.AddDays(-Days); day <= today; day = day.AddDays(1))
        {
            used += stored.GetValueOrDefault(day);
            db.RepositorySpaceSamples.Add(new RepositorySpaceSampleEntity
            {
                RepositoryId = repository.Id,
                Day = day,
                TotalBytes = total,
                FreeBytes = total - used,
                SampledUtc = Utc(day, new TimeOnly(23, 59), zone),
            });
        }

        // Where it would be on a real server (the demo's directory is a temporary one).
        repository.Path = "/srv/backup/primary";
        repository.TotalBytes = total;
        repository.FreeBytes = total - used;
        demo.Volumes.Set(repository.Path, total, total - used);
    }
}
