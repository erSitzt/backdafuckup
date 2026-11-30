using System.Net.Http.Json;
using Backdafuckup.Testing;
using Backdafuckup.Agent.Protocol;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Sql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>Restore points frozen with VSS in the SQL catalog: listed, planned, published and restored from there.</summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task The_databases_of_a_vss_restore_point_go_into_the_sql_catalog_and_are_published_and_restored_from_there()
    {
        var client = await SignedInClientAsync();
        var mdf = WindowsTestDisk.SqlFile(1, 1 << 20, 0x11);
        var ldf = WindowsTestDisk.SqlFile(2, 512 << 10, 0x22);
        var image = WindowsTestDisk.Create(
        [
            new WindowsTestDisk.Volume('C', 8, new Dictionary<string, byte[]>()),
            new WindowsTestDisk.Volume('D', 8, new Dictionary<string, byte[]> { ["SQL/shop.mdf"] = mdf }),
            new WindowsTestDisk.Volume('L', 8, new Dictionary<string, byte[]> { ["Log/shop_log.ldf"] = ldf }),
        ]);
        IscsiGuestHost? guest = null;
        var fs = new SandboxRestoreFileSystem(Path.Combine(_root, "sql-vss-guest"));
        // Published files are read through the target, restored ones from the guest's disks.
        var sql = new ScriptedSqlEnvironment(path => guest is not null && path.StartsWith(guest.WorkFolder, StringComparison.Ordinal) ? guest.ReadFile(path) : File.ReadAllBytes(fs.Local(path)));
        sql.AddDatabase("shop", @"D:\SQL\shop.mdf", @"L:\Log\shop_log.ldf");
        static GuestSqlFile F(string path, string spec) => new() { Path = path, Spec = spec };
        (Backdafuckup.Server.Data.AgentEntity Agent, CancellationTokenSource Stop, Task Running)? started = null;
        var point = await BackUpImageAsync(client, "sql08", image, async vm => started = await StartAgentAsync(
            vm, fs, sql, directory => guest = new IscsiGuestHost(Path.Combine(directory, "publish")),
            [
                new GuestSqlDatabase { Instance = "SQLEXPRESS", Database = "shop", DataFiles = [F(@"D:\SQL\", "shop.mdf")], LogFiles = [F(@"L:\Log\", "shop_log.ldf")], InBackup = true },
                new GuestSqlDatabase { Instance = "SQLEXPRESS", Database = "master", DataFiles = [F(@"C:\SQL\", "master.mdf")], InBackup = true },
            ]));
        var (_, stop, running) = started ?? throw new InvalidOperationException("The agent did not start.");
        try
        {
            Assert.Equal("application", point.Consistency);

            // In the catalog: the user database (not master), restorable at the time of the snapshot only.
            var database = Assert.Single((await client.GetFromJsonAsync<List<SqlCatalogDatabaseDto>>("/api/sql/databases", Ct))!);
            Assert.Equal(("SQLEXPRESS", "shop", "Unknown", 1), (database.Instance, database.Name, database.ChainState, database.PointsOnly));
            var at = database.CoveredFromUtc!.Value;
            Assert.Equal(at, database.CoveredToUtc);
            Assert.True(at < point.CreatedUtc, $"The snapshot ({at:O}) is before the restore point was written ({point.CreatedUtc:O}).");
            var detail = (await client.GetFromJsonAsync<SqlCatalogDatabaseDetailDto>($"/api/sql/databases/{database.Id}", Ct))!;
            Assert.Equal(("VssFull", 0), (Assert.Single(detail.Spans).BaseKind, detail.Spans[0].Logs));
            Assert.Equal(("VssFull", at), (Assert.Single(detail.Points).Kind, detail.Points[0].FinishUtc));

            // The plan: the restore point itself, no log backups; its files from the guest metadata.
            var plan = (await client.GetFromJsonAsync<SqlRestorePlanDto>($"/api/sql/databases/{database.Id}/plan", Ct))!;
            Assert.Equal(("VssFull", (Guid?)point.Id, 0, at), (plan.BaseKind, plan.RestorePointId, plan.Logs, plan.ReachedUtc));
            Assert.Equal([(@"D:\SQL\shop.mdf", "data"), (@"L:\Log\shop_log.ldf", "log")], plan.Files.Select(f => (f.Path, f.Kind)));

            var login = await Read<SqlCredentialDto>(client.PostAsJsonAsync("/api/credentials/sql", new SaveSqlCredentialDto("bdfu_publish", "Publish-1", null), Ct));
            async Task<string> LogAsync(Guid session) => string.Join("\n", (await client.GetFromJsonAsync<List<LogEntryDto>>($"/api/sessions/{session}/log", Ct))!.Select(l => l.Message));

            // Published from the catalog, as a SQL publisher does: the restore point's files are attached as they are.
            var publish = new SqlPublishRequestDto(Guid.Empty, string.Empty, string.Empty, point.VmNativeId, "SQLEXPRESS", login.Id, "shop_published", 60, database.Id, at);
            var published = (await Read<StartedDto>(client.PostAsJsonAsync("/api/sql/publishes", publish, Ct))).SessionId;
            var log = await WaitForLogAsync(client, published, "Published: ");
            Assert.DoesNotContain("log backup", log, StringComparison.Ordinal);
            Assert.Equal(2, sql.DatabaseFiles("shop_published").Count);
            Assert.Equal(mdf, sql.AttachedFiles[sql.DatabaseFiles("shop_published")[0]]);
            await client.PostAsync($"/api/sessions/{published}/stop", null, Ct);
            var unpublished = await WaitForSessionAsync(client, published);
            Assert.True(unpublished.Session.State == "Succeeded", unpublished.Session.Summary + "\n" + await LogAsync(published));
            Assert.Empty(sql.DatabaseFiles("shop_published"));

            // Restored as a new database from the catalog: written from the restore point and attached.
            var restore = new SqlRestoreRequestDto(
                Guid.Empty, string.Empty, string.Empty, point.VmNativeId, "SQLEXPRESS", login.Id, "shop_restored", SqlRestoreFiles.Original, null, null, SqlDatabaseId: database.Id, PointInTimeUtc: at);
            var restored = await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsJsonAsync("/api/sql/restores", restore, Ct))).SessionId);
            Assert.True(restored.Session.State == "Succeeded", restored.Session.Summary + "\n" + await LogAsync(restored.Session.Id));
            Assert.Contains(@"Restored SQLEXPRESS\shop from the restore point of ", restored.Session.Summary, StringComparison.Ordinal);
            Assert.Equal([@"D:\SQL\shop_restored.mdf", @"L:\Log\shop_restored_log.ldf"], sql.DatabaseFiles("shop_restored"));
            Assert.Equal(mdf, File.ReadAllBytes(fs.Local(@"D:\SQL\shop_restored.mdf")));

            // Restore points recorded before VSS restore points went into the catalog are read again at the next start.
            var backfill = _factory!.Services.GetRequiredService<SqlCatalogBackfill>();
            await using (var db = await _factory.Services.GetRequiredService<IDbContextFactory<Backdafuckup.Server.Data.AppDbContext>>().CreateDbContextAsync(Ct))
            {
                await db.SqlDatabases.ExecuteDeleteAsync(Ct);
                Assert.True(await db.RestorePoints.Where(r => r.Id == point.Id).Select(r => r.SqlBackupSetsRecorded == true).SingleAsync(Ct));
                Assert.Equal(1, await backfill.RecordSnapshotFullsAsync(Ct));
                var set = await db.SqlBackupSets.SingleAsync(s => s.RestorePointId == point.Id, Ct);
                Assert.Equal((Backdafuckup.Server.Data.SqlBackupSetKind.VssFull, at), (set.Kind, set.FinishUtc));
                Assert.Equal(0, await backfill.RecordSnapshotFullsAsync(Ct));
            }
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }
}
