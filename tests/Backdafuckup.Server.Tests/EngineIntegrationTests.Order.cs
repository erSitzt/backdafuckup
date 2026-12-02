using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>The VMs of a job start in the order of the job's list (spec 2026-12-02-1238).</summary>
public sealed partial class EngineIntegrationTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task The_vms_of_a_job_start_in_the_order_of_its_list(int parallel)
    {
        // Created in the pool a, b, c, d; the job's list says d, b, c, a.
        var a = _pool.AddVm("order-a", DiskSize).VmUuid;
        var b = _pool.AddVm("order-b", DiskSize).VmUuid;
        var c = _pool.AddVm("order-c", DiskSize).VmUuid;
        var d = _pool.AddVm("order-d", DiskSize).VmUuid;
        var (jobId, _) = await SeedAsync(a, retention: 2);
        await using (var db = await DbAsync())
        {
            var job = await db.Jobs.Include(j => j.Objects).FirstAsync(j => j.Id == jobId, Ct);
            job.MaxParallelVms = parallel;
            job.Objects.Single().Order = 3;
            job.Objects.Single().CachedName = "order-a";
            job.Objects.Add(new BackupJobObject { NativeId = d, CachedName = "order-d", Order = 0 });
            job.Objects.Add(new BackupJobObject { NativeId = b, CachedName = "order-b", Order = 1 });
            job.Objects.Add(new BackupJobObject { NativeId = c, CachedName = "order-c", Order = 2 });
            await db.SaveChangesAsync(Ct);
        }

        var snapshots = new List<string>();
        _pool.OnSnapshot = name =>
        {
            lock (snapshots)
            {
                snapshots.Add(name.Split(' ')[0]);
            }
        };

        var session = await RunAsync(Services.GetRequiredService<SessionQueue>().EnqueueBackupAsync(jobId, SessionRunMode.Incremental, "test", Ct));

        Assert.Equal(SessionState.Succeeded, session.State);
        if (parallel == 1)
        {
            Assert.Equal(["order-d", "order-b", "order-c", "order-a"], snapshots);
        }
        else
        {
            // Two at a time: the first two of the list start together, the other two wait for their slots. Which of those
            // two takes its snapshot first depends on which of the first two finishes first (OrderedSlotsTests covers
            // the order in which the slots go out).
            Assert.Equal(["order-b", "order-d"], snapshots.Take(2).Order(StringComparer.Ordinal));
            Assert.Equal(["order-a", "order-c"], snapshots.Skip(2).Order(StringComparer.Ordinal));
        }
    }
}
