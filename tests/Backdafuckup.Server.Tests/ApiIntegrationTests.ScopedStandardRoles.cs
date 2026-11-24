using System.Net;
using System.Net.Http.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>Read-only, Restore operator and Operator on object groups (spec 2026-11-23-1344, F5).</summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task Roles_on_an_object_group_reach_the_groups_vms_only()
    {
        var admin = await SignedInClientAsync();
        var (web, webDisks) = _pool.AddVm("dev-web01", 1 << 20);
        var (db, dbDisks) = _pool.AddVm("ops-db01", 1 << 20);
        _pool.WriteDisk(webDisks[0], 0, [.. Enumerable.Repeat((byte)0x5A, 4096)]);
        _pool.WriteDisk(dbDisks[0], 0, [.. Enumerable.Repeat((byte)0xA5, 4096)]);
        var connection = await Read<ConnectionDto>(admin.PostAsJsonAsync("/api/connections", new CreateConnectionDto { DisplayName = "Lab pool", Address = "xcp1", UserName = "root", Password = "secret" }, Ct));
        var repository = await Read<RepositoryDto>(admin.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Local", Path = Path.Combine(_root, "repo") }, Ct));
        async Task<Guid> JobAsync(string name, params (string Id, string Name)[] vms) => (await Read<IdOnly>(admin.PostAsJsonAsync("/api/jobs", new SaveJobDto
        {
            Name = name, ConnectionId = connection.Id, RepositoryId = repository.Id, RetentionPoints = 7, RetryCount = 0,
            Schedule = new ScheduleDto("Daily", "22:00", [], "Europe/Berlin"), Objects = [.. vms.Select(v => new JobObjectDto(v.Id, v.Name))],
        }, Ct))).Id;
        var webJob = await JobAsync("Web", (web, "dev-web01"));
        var mixedJob = await JobAsync("Mixed", (web, "dev-web01"), (db, "ops-db01"));
        var webRun = (await Read<StartedDto>(admin.PostAsJsonAsync($"/api/jobs/{webJob}/run", new RunJobDto(), Ct))).SessionId;
        Assert.Equal("Succeeded", (await WaitForSessionAsync(admin, webRun)).Session.State);
        var mixedRun = (await Read<StartedDto>(admin.PostAsJsonAsync($"/api/jobs/{mixedJob}/run", new RunJobDto(), Ct))).SessionId;
        var mixed = await WaitForSessionAsync(admin, mixedRun);
        Assert.Equal("Succeeded", mixed.Session.State);
        var points = (await admin.GetFromJsonAsync<List<RestorePointDto>>("/api/restore-points", Ct))!;
        var webPoint = points.First(p => p.VmNativeId == web);
        var dbPoint = Assert.Single(points, p => p.VmNativeId == db);

        // The group "web" holds dev-web01. webops has no global role, Restore operator on it; webrun is Read-only, Operator on it.
        var group = await Read<ObjectGroupDto>(admin.PostAsJsonAsync("/api/object-groups", new SaveObjectGroupDto("web", null, [new ObjectGroupMemberDto(web, null, "dev-web01")], []), Ct));
        var webops = await UserWithGroupRoleAsync(admin, "webops", null, UserRoles.RestoreOperator, group.Id);
        var webrun = await UserWithGroupRoleAsync(admin, "webrun", UserRoles.ReadOnly, UserRoles.Operator, group.Id);

        // What webops sees: its VM, its restore points, the jobs with it (only its VM listed), their sessions.
        Assert.Equal(UserRoles.RestoreOperator, (await webops.GetFromJsonAsync<UserScopeDto>("/api/auth/scope", Ct))!.Objects[web]);
        Assert.All((await webops.GetFromJsonAsync<List<RestorePointDto>>("/api/restore-points", Ct))!, p => Assert.Equal(web, p.VmNativeId));
        Assert.Equal(["dev-web01"], (await webops.GetFromJsonAsync<List<BackupVmDto>>("/api/restore-points/vms", Ct))!.Select(r => r.VmName));
        Assert.Equal(HttpStatusCode.Forbidden, (await webops.GetAsync($"/api/restore-points/{dbPoint.Id}", Ct)).StatusCode);
        var jobs = (await webops.GetFromJsonAsync<List<JobDto>>("/api/jobs", Ct))!;
        Assert.Equal(["Mixed", "Web"], jobs.Select(j => j.Name));
        var shown = jobs.Single(j => j.Name == "Mixed");
        Assert.Equal([web], shown.Objects.Select(o => o.NativeId));
        Assert.Equal(1, shown.HiddenObjects);
        var sessions = (await webops.GetFromJsonAsync<List<SessionSummaryDto>>("/api/sessions", Ct))!;
        Assert.Contains(sessions, s => s.Id == webRun);
        Assert.Contains(sessions, s => s.Id == mixedRun);

        // In the session of both VMs: the task and the log lines of dev-web01 only.
        var dbTask = mixed.Tasks.Single(t => t.ObjectName == "ops-db01").Id;
        var trimmed = (await webops.GetFromJsonAsync<SessionDetailDto>($"/api/sessions/{mixedRun}", Ct))!;
        Assert.Equal(["dev-web01"], trimmed.Tasks.Select(t => t.ObjectName));
        Assert.DoesNotContain((await webops.GetFromJsonAsync<List<LogEntryDto>>($"/api/sessions/{mixedRun}/log", Ct))!, l => l.TaskId == dbTask);
        Assert.Contains((await admin.GetFromJsonAsync<List<LogEntryDto>>($"/api/sessions/{mixedRun}/log", Ct))!, l => l.TaskId == dbTask);

        // The pool of its VM as a restore target: hosts and storage, of the VMs only its own.
        Assert.Equal([connection.Id], (await webops.GetFromJsonAsync<List<ConnectionDto>>("/api/connections", Ct))!.Select(c => c.Id));
        var inventory = (await webops.GetFromJsonAsync<List<InventoryItemDto>>($"/api/connections/{connection.Id}/inventory", Ct))!;
        Assert.Equal([web], inventory.Where(i => i.Kind == "Vm").Select(i => i.NativeId));
        Assert.Contains(inventory, i => i.Kind == "Storage");

        // Everything else stays closed: the home cards, the metrics, other VMs, other pools, running jobs.
        Assert.Equal(HttpStatusCode.Forbidden, (await webops.GetAsync("/api/home", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await webops.GetAsync("/metrics", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await webops.GetAsync("/api/proxies", Ct)).StatusCode);
        using (var refused = await webops.PostAsJsonAsync("/api/restores", new RestoreRequestDto { RestorePointId = dbPoint.Id, Mode = RestoreModeDto.AlternateLocation, VmName = "db-copy" }, Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Contains("Your role Restore operator on the group web does not reach this: to restore ops-db01", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        using (var refused = await webops.PostAsJsonAsync("/api/restores",
                   new RestoreRequestDto { RestorePointId = webPoint.Id, Mode = RestoreModeDto.AlternateLocation, VmName = "web-copy", TargetConnectionId = Guid.NewGuid() }, Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Contains("into the pool or vCenter it was backed up from only", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await webops.PostAsJsonAsync($"/api/jobs/{webJob}/run", new RunJobDto(), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await webops.PostAsync($"/api/sessions/{webRun}/stop", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await webops.PostAsJsonAsync("/api/file-restore/mounts", new OpenFileMountRequestDto(dbPoint.Id), Ct)).StatusCode);

        // Its own VM comes back as a new VM in its pool; SQL publishing reaches the instances of its group.
        var restore = (await Read<StartedDto>(webops.PostAsJsonAsync("/api/restores", new RestoreRequestDto { RestorePointId = webPoint.Id, Mode = RestoreModeDto.AlternateLocation, VmName = "web-copy" }, Ct))).SessionId;
        Assert.Equal("Succeeded", (await WaitForSessionAsync(webops, restore)).Session.State);
        Assert.Contains(_pool.Records("VM"), v => Backdafuckup.Xen.Xapi.XapiRecord.Str(v, "name_label") == "web-copy");
        Assert.Contains((await webops.GetFromJsonAsync<List<SessionSummaryDto>>("/api/sessions", Ct))!, s => s.Id == restore);
        var targets = (await webops.GetFromJsonAsync<SqlPublishTargetsDto>("/api/sql/publish-targets", Ct))!;
        Assert.False(targets.All);
        Assert.Equal([web], targets.VmNativeIds);

        // webrun sees everything (Read-only) and runs the jobs whose VMs are all in its group.
        Assert.Equal(0, (await webrun.GetFromJsonAsync<List<JobDto>>("/api/jobs", Ct))!.Single(j => j.Name == "Mixed").HiddenObjects);
        using (var refused = await webrun.PostAsJsonAsync($"/api/jobs/{mixedJob}/run", new RunJobDto(), Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Contains("to run the job Mixed needs it on a group that holds every object involved", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await webrun.PostAsync($"/api/jobs/{mixedJob}/enabled/false", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await webrun.PostAsync($"/api/jobs/{webJob}/enabled/false", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await webrun.PostAsync($"/api/restore-points/{dbPoint.Id}/verify", null, Ct)).StatusCode);
        Assert.True((await Read<VerifyResultDto>(webrun.PostAsync($"/api/restore-points/{webPoint.Id}/verify", null, Ct))).Ok);
        var again = (await Read<StartedDto>(webrun.PostAsJsonAsync($"/api/jobs/{webJob}/run", new RunJobDto(), Ct))).SessionId;
        Assert.Equal("Succeeded", (await WaitForSessionAsync(webrun, again)).Session.State);
        Assert.Equal(HttpStatusCode.Forbidden, (await webrun.PostAsync($"/api/sessions/{mixedRun}/stop", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await webrun.PostAsync($"/api/sessions/{again}/stop", null, Ct)).StatusCode); // its own job's, over already
    }

    /// <summary>A local user with a global role (or none), given <paramref name="scopedRole"/> on the group, signed in.</summary>
    private async Task<HttpClient> UserWithGroupRoleAsync(HttpClient admin, string name, string? globalRole, string scopedRole, Guid groupId)
    {
        Guid id;
        using (var scope = _factory!.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            var user = new AppUser { UserName = name };
            Assert.True((await users.CreateAsync(user, "correct horse battery")).Succeeded);
            if (globalRole is not null)
            {
                Assert.True((await users.AddToRoleAsync(user, globalRole)).Succeeded);
            }

            id = user.Id;
        }

        await Ok(admin.PutAsJsonAsync($"/api/users/{id}/scoped-roles", new[] { new ScopedRoleDto(scopedRole, groupId) }, Ct));
        return await SignInAsync(name, "correct horse battery");
    }
}
