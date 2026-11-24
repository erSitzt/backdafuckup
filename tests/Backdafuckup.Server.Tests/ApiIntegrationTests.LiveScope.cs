using System.Collections.Concurrent;
using System.Net.Http.Json;
using Backdafuckup.Contracts;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;

namespace Backdafuckup.Server.Tests;

/// <summary>Live session updates for users with roles on object groups only (spec 2026-11-23-1344, F5).</summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task Users_with_roles_on_groups_get_live_updates_of_their_groups_sessions_only()
    {
        var admin = await SignedInClientAsync();
        var (web, webDisks) = _pool.AddVm("dev-web02", 1 << 20);
        var (db, dbDisks) = _pool.AddVm("ops-db02", 1 << 20);
        _pool.WriteDisk(webDisks[0], 0, [.. Enumerable.Repeat((byte)0x5A, 4096)]);
        _pool.WriteDisk(dbDisks[0], 0, [.. Enumerable.Repeat((byte)0xA5, 4096)]);
        var connection = await Read<ConnectionDto>(admin.PostAsJsonAsync("/api/connections", new CreateConnectionDto { DisplayName = "Lab pool", Address = "xcp1", UserName = "root", Password = "secret" }, Ct));
        var repository = await Read<RepositoryDto>(admin.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Local", Path = Path.Combine(_root, "repo") }, Ct));
        async Task<Guid> JobAsync(string name, string vm, string vmName) => (await Read<IdOnly>(admin.PostAsJsonAsync("/api/jobs", new SaveJobDto
        {
            Name = name, ConnectionId = connection.Id, RepositoryId = repository.Id, RetentionPoints = 7, RetryCount = 0,
            Schedule = new ScheduleDto("Daily", "22:00", [], "Europe/Berlin"), Objects = [new JobObjectDto(vm, vmName)],
        }, Ct))).Id;
        var webJob = await JobAsync("Web", web, "dev-web02");
        var dbJob = await JobAsync("Db", db, "ops-db02");
        var group = await Read<ObjectGroupDto>(admin.PostAsJsonAsync("/api/object-groups", new SaveObjectGroupDto("web", null, [new ObjectGroupMemberDto(web, null, "dev-web02")], []), Ct));
        var viewer = await UserWithGroupRoleAsync(admin, "webviewer", null, UserRoles.ReadOnly, group.Id);
        var token = await Read<CreatedApiTokenDto>(viewer.PostAsJsonAsync("/api/tokens", new CreateApiTokenDto("live", 1), Ct));

        var seen = new ConcurrentDictionary<Guid, string>();
        await using var hub = new HubConnectionBuilder()
            .WithUrl(new Uri("https://localhost/hubs/live"), options =>
            {
                options.HttpMessageHandlerFactory = _ => _factory!.Server.CreateHandler();
                options.Transports = HttpTransportType.LongPolling;
                options.Headers["Authorization"] = $"Bearer {token.Token}";
            })
            .Build();
        hub.On<SessionSummaryDto>(nameof(ILiveClient.SessionUpdated), s => seen[s.Id] = s.State);
        await hub.StartAsync(Ct);

        // The backup of the group's VM reaches the viewer live, the other one does not.
        var dbRun = (await Read<StartedDto>(admin.PostAsJsonAsync($"/api/jobs/{dbJob}/run", new RunJobDto(), Ct))).SessionId;
        Assert.Equal("Succeeded", (await WaitForSessionAsync(admin, dbRun)).Session.State);
        var webRun = (await Read<StartedDto>(admin.PostAsJsonAsync($"/api/jobs/{webJob}/run", new RunJobDto(), Ct))).SessionId;
        Assert.Equal("Succeeded", (await WaitForSessionAsync(admin, webRun)).Session.State);
        for (var i = 0; i < 50 && seen.GetValueOrDefault(webRun) != "Succeeded"; i++)
        {
            await Task.Delay(100, Ct);
        }

        Assert.Equal("Succeeded", seen.GetValueOrDefault(webRun));
        Assert.False(seen.ContainsKey(dbRun));
    }
}
