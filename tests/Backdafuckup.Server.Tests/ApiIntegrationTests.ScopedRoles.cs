using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Backdafuckup.Agent.Protocol;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Publishing;
using Backdafuckup.Server.Security;
using Backdafuckup.Server.Sql;
using Backdafuckup.Testing;
using Backdafuckup.Agent.Core;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>Object groups, scoped roles and the SQL publisher (spec 2026-11-23-1344, F1 to F3).</summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task A_sql_publisher_publishes_onto_the_instances_of_its_groups_only_and_unpublishes_its_own_publishes()
    {
        var admin = await SignedInClientAsync();
        var mdf = WindowsTestDisk.SqlFile(1, 1 << 20, 0x11);
        var ldf = WindowsTestDisk.SqlFile(2, 512 << 10, 0x22);
        var image = WindowsTestDisk.Create(
        [
            new WindowsTestDisk.Volume('C', 8, new Dictionary<string, byte[]>()),
            new WindowsTestDisk.Volume('D', 8, new Dictionary<string, byte[]> { ["SQL/shop.mdf"] = mdf }),
            new WindowsTestDisk.Volume('L', 8, new Dictionary<string, byte[]> { ["Log/shop_log.ldf"] = ldf }),
        ]);
        IscsiGuestHost? guest = null;
        var sql = new ScriptedSqlEnvironment(path => guest!.ReadFile(path));
        sql.AddDatabase("shop", @"D:\SQL\shop.mdf", @"L:\Log\shop_log.ldf");
        static GuestSqlFile F(string path, string spec) => new() { Path = path, Spec = spec };
        (AgentEntity Agent, CancellationTokenSource Stop, Task Running)? started = null;
        var point = await BackUpImageAsync(admin, "dev-sql04", image, async vm => started = await StartAgentAsync(
            vm, null, sql, directory => guest = new IscsiGuestHost(Path.Combine(directory, "publish")),
            [new GuestSqlDatabase { Instance = "SQLEXPRESS", Database = "shop", DataFiles = [F(@"D:\SQL\", "shop.mdf")], LogFiles = [F(@"L:\Log\", "shop_log.ldf")], InBackup = true }]));
        var (_, stop, running) = started ?? throw new InvalidOperationException("The agent did not start.");
        var login = await Read<SqlCredentialDto>(admin.PostAsJsonAsync("/api/credentials/sql", new SaveSqlCredentialDto("bdfu_publish", "Publish-1", null), Ct));
        var vm = point.VmNativeId;

        // F1: a rule finds the VM in the inventory, the preview says why; a bad rule is refused.
        var preview = await Read<ObjectGroupPreviewDto>(admin.PostAsJsonAsync(
            "/api/object-groups/preview", new SaveObjectGroupDto("dev-sql", null, [], [new ObjectGroupRuleDto(ObjectGroupRuleKinds.Name, "DEV-sql*")]), Ct));
        var found = Assert.Single(preview.Objects, o => o.NativeId == vm);
        Assert.Equal("name matches DEV-sql*", found.Why);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(
            "/api/object-groups", new SaveObjectGroupDto("bad", null, [], [new ObjectGroupRuleDto("colour", "blue")]), Ct)).StatusCode);

        // The group holds one instance of the VM, chosen by hand.
        var group = await Read<ObjectGroupDto>(admin.PostAsJsonAsync(
            "/api/object-groups", new SaveObjectGroupDto("dev-sql", "Developers' test instances", [new ObjectGroupMemberDto(vm, "SQLEXPRESS", "dev-sql04")], []), Ct));
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/api/object-groups", new SaveObjectGroupDto("dev-sql", null, [], []), Ct)).StatusCode);

        // F3: dev1 reads (Read-only) and publishes as SQL publisher on dev-sql.
        _ = await ClientWithRoleAsync("dev1", AppRoles.ReadOnly);
        var users = await admin.GetFromJsonAsync<List<UserDto>>("/api/users", Ct);
        var devId = users!.Single(u => u.UserName == "dev1").Id;
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"/api/users/{devId}/scoped-roles", new[] { new ScopedRoleDto(UserRoles.Administrator, group.Id) }, Ct)).StatusCode);
        await Ok(admin.PutAsJsonAsync($"/api/users/{devId}/scoped-roles", new[] { new ScopedRoleDto(UserRoles.SqlPublisher, group.Id) }, Ct));
        var dev = await SignInAsync("dev1", "correct horse battery"); // the stamp changed with the assignment
        var me = (await dev.GetFromJsonAsync<CurrentUserDto>("/api/auth/me", Ct))!;
        Assert.Equal([UserRoles.SqlPublisher], me.ScopedRoles);
        Assert.Equal("dev1: SQL publisher", Assert.Single((await admin.GetFromJsonAsync<List<ObjectGroupDto>>("/api/object-groups", Ct))!.Single(g => g.Id == group.Id).UsedBy));
        Assert.Equal("dev-sql", Assert.Single((await admin.GetFromJsonAsync<List<UserDto>>("/api/users", Ct))!.Single(u => u.Id == devId).Scoped!).GroupName);

        var targets = (await dev.GetFromJsonAsync<SqlPublishTargetsDto>("/api/sql/publish-targets", Ct))!;
        Assert.False(targets.All);
        Assert.Equal([$"{vm}/SQLEXPRESS"], targets.Instances);
        Assert.Equal(["dev-sql"], targets.Groups);
        Assert.True((await admin.GetFromJsonAsync<SqlPublishTargetsDto>("/api/sql/publish-targets", Ct))!.All);

        // The instances of the VM: only the allowed ones; another VM is refused.
        var target = await Read<SqlTargetDto>(dev.PostAsJsonAsync("/api/sql/inventory", new SqlInventoryRequestDto(vm, login.Id, null), Ct));
        Assert.Equal(["SQLEXPRESS"], target.Instances.Select(i => i.Name));
        Assert.Equal(HttpStatusCode.Forbidden, (await dev.PostAsJsonAsync("/api/sql/inventory", new SqlInventoryRequestDto(Guid.NewGuid().ToString(), login.Id, null), Ct)).StatusCode);

        SqlPublishRequestDto Request(string name, string instance = "SQLEXPRESS") => new(point.Id, "SQLEXPRESS", "shop", vm, instance, login.Id, name, 60);
        using (var refused = await dev.PostAsJsonAsync("/api/sql/publishes", Request("shop_dev", "MSSQLSERVER"), Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Contains(
                "Your role SQL publisher allows publishing to the instances of the group dev-sql; dev-sql04, instance MSSQLSERVER is in none of them.",
                await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        // Overwriting restores and the other restores stay closed; exports stage on allowed instances only.
        using (var restore = await dev.PostAsJsonAsync("/api/sql/restores", new SqlRestoreRequestDto(point.Id, "SQLEXPRESS", "shop", vm, "SQLEXPRESS", login.Id, "shop", "original", null, null, Overwrite: true), Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, restore.StatusCode);
            Assert.Contains("it needs Restore operator (or Restore operator on an object group).", await restore.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await dev.PostAsJsonAsync("/api/sql/exports", new SqlExportRequestDto(point.Id, "SQLEXPRESS", "shop", vm, "MSSQLSERVER", login.Id, null, true), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await dev.PostAsJsonAsync("/api/restores", new RestoreRequestDto { RestorePointId = point.Id }, Ct)).StatusCode);

        // Published onto the allowed instance, as a new database.
        var published = (await Read<StartedDto>(dev.PostAsJsonAsync("/api/sql/publishes", Request("shop_dev"), Ct))).SessionId;
        await WaitForLogAsync(dev, published, "Published: ");
        Assert.Contains(Path.DirectorySeparatorChar + "shop.mdf", string.Join("|", sql.DatabaseFiles("shop_dev")), StringComparison.Ordinal);

        // Someone else's publish and a backup are not dev1's to stop; their own is.
        Guid others, backup;
        await using (var db = await _factory!.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(Ct))
        {
            var sessions = new[] { SessionKind.SqlPublish, SessionKind.Backup }.Select(kind => new SessionEntity
            {
                Kind = kind, Name = $"{kind} of someone else", TriggeredBy = "admin", State = SessionState.Running, CreatedUtc = DateTimeOffset.UtcNow,
            }).ToList();
            db.Sessions.AddRange(sessions);
            await db.SaveChangesAsync(Ct);
            (others, backup) = (sessions[0].Id, sessions[1].Id);
        }

        foreach (var session in new[] { others, backup })
        {
            using var refused = await dev.PostAsync($"/api/sessions/{session}/stop", null, Ct);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Contains("stops only the publishes and exports you started", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await dev.GetAsync($"/api/sql/exports/{others}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await dev.PostAsync($"/api/sessions/{published}/stop", null, Ct)).StatusCode);
        var unpublished = await WaitForSessionAsync(dev, published);
        Assert.True(unpublished.Session.State == "Succeeded", unpublished.Session.Summary);
        Assert.Empty(sql.DatabaseFiles("shop_dev"));

        // A token of the publisher acts the same.
        var token = await Read<CreatedApiTokenDto>(dev.PostAsJsonAsync("/api/tokens", new CreateApiTokenDto("publish script", 1), Ct));
        using (var script = _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") }))
        {
            script.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
            Assert.Equal(HttpStatusCode.Forbidden, (await script.PostAsJsonAsync("/api/sql/publishes", Request("shop_script", "MSSQLSERVER"), Ct)).StatusCode);
            Assert.False((await script.GetFromJsonAsync<SqlPublishTargetsDto>("/api/sql/publish-targets", Ct))!.All);
        }

        // The group is in use; once the instance leaves it, the session checks again at its start and refuses.
        Assert.Equal(HttpStatusCode.Conflict, (await admin.DeleteAsync($"/api/object-groups/{group.Id}", Ct)).StatusCode);
        await Ok(admin.PutAsJsonAsync($"/api/object-groups/{group.Id}", new SaveObjectGroupDto("dev-sql", null, [new ObjectGroupMemberDto(vm, "OTHER")], []), Ct));
        var queue = _factory.Services.GetRequiredService<Backdafuckup.Server.Engine.SessionQueue>();
        var late = await WaitForSessionAsync(dev, await queue.EnqueueSqlPublishAsync(Request("shop_late"), point.RepositoryId, point.VmName, "dev1", Ct));
        Assert.Equal("Failed", late.Session.State);
        Assert.Contains("dev-sql04, instance SQLEXPRESS is in none of them", late.Session.Summary, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await dev.PostAsJsonAsync("/api/sql/publishes", Request("shop_late"), Ct)).StatusCode);

        // Without roles on it, the group can go.
        await Ok(admin.PutAsJsonAsync($"/api/users/{devId}/scoped-roles", Array.Empty<ScopedRoleDto>(), Ct));
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/object-groups/{group.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await (await SignInAsync("dev1", "correct horse battery")).PostAsJsonAsync("/api/sql/publishes", Request("x"), Ct)).StatusCode);

        await stop.CancelAsync();
        await running;
    }
}
