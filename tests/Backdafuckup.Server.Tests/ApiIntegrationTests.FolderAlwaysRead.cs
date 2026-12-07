using System.Net.Http.Json;
using Backdafuckup.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Backdafuckup.Server.Tests;

/// <summary>
/// Files a folder backup reads on every run (spec 2026-12-04-1144-folder-change-detection): the loaded registry hives with
/// their files, and the job's always-read masks; the job's interval of the periodic full read.
/// </summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task Loaded_hives_and_the_jobs_always_read_masks_are_read_on_every_run_and_the_settings_can_be_cleared()
    {
        var client = await SignedInClientAsync();
        var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Always repo", Path = Path.Combine(_root, "always") }, Ct));
        var agentHttp = _factory!.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await using var agent = new FakeComputerAgent(_factory.Services, agentHttp, Path.Combine(_root, "always-agent.log"), "PC-42");
        const long Time = 1_763_000_000_000_000_000;
        agent.Files[@"C:\Users\Alice\NTUSER.DAT"] = ("hive"u8.ToArray(), Time, Time, 601);
        agent.Files[@"C:\Users\Alice\ntuser.dat.LOG1"] = ("log"u8.ToArray(), Time, Time, 602);
        agent.Files[@"C:\Users\Alice\Mail\inbox.pst"] = ("mail"u8.ToArray(), Time, Time, 603);
        agent.Files[@"C:\Users\Alice\Documents\a.txt"] = ("a"u8.ToArray(), Time, Time, 604);
        agent.LoadedHives.Add(@"C:\Users\Alice\NTUSER.DAT");
        await agent.StartAsync(Ct);
        var computer = Assert.Single((await client.GetFromJsonAsync<List<ComputerDto>>("/api/computers", Ct))!);
        var connection = await Read<ComputerConnectionDto>(client.GetAsync("/api/computers/connection", Ct));
        var save = new SaveJobDto
        {
            Name = "Mail", ConnectionId = connection.ConnectionId, RepositoryId = repository.Id, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
            Objects = [new JobObjectDto(computer.NativeId, computer.Name)], RetryCount = 0, Computer = new ComputerBackupSettingsDto(Folders: [@"C:\Users\Alice"]),
        };
        var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", save, Ct));

        // A job saved without the settings gets the defaults.
        var settings = (await client.GetFromJsonAsync<JobDto>($"/api/jobs/{job.Id}", Ct))!.Computer!;
        Assert.Equal(ComputerBackupSettingsDto.DefaultAlwaysReadMasks, settings.AlwaysReadMasks);
        Assert.Equal(7, settings.FullReadDays);

        var (state, log) = await RunAsync();
        Assert.True(state == "Succeeded", log);
        (state, log) = await RunAsync();
        Assert.True(state == "Succeeded", log);
        Assert.True(log.Contains("Volume C: file(s) read: 3 on the always-read list.", StringComparison.Ordinal), log);
        Assert.True(log.Contains("1 file(s) unchanged since the previous run", StringComparison.Ordinal), log);
        Assert.False(log.Contains("periodic full read", StringComparison.Ordinal), log);

        // No masks: only the hive and its log are read every run.
        Assert.True((await client.PutAsJsonAsync($"/api/jobs/{job.Id}", save with { Computer = new ComputerBackupSettingsDto(Folders: [@"C:\Users\Alice"], AlwaysReadMasks: [], FullReadDays: 0) }, Ct)).IsSuccessStatusCode);
        settings = (await client.GetFromJsonAsync<JobDto>($"/api/jobs/{job.Id}", Ct))!.Computer!;
        Assert.Empty(settings.AlwaysReadMasks!);
        Assert.Equal(0, settings.FullReadDays);
        (state, log) = await RunAsync();
        Assert.True(state == "Succeeded", log);
        Assert.True(log.Contains("Volume C: file(s) read: 2 on the always-read list.", StringComparison.Ordinal), log);
        Assert.True(log.Contains("2 file(s) unchanged since the previous run", StringComparison.Ordinal), log);

        // The changed files of the newest restore point: a.txt written anew, b.txt new; the hive read again unchanged is not listed.
        agent.Files[@"C:\Users\Alice\Documents\a.txt"] = ("a, longer"u8.ToArray(), Time + 1, Time + 1, 604);
        agent.Files[@"C:\Users\Alice\Documents\b.txt"] = ("b"u8.ToArray(), Time, Time, 605);
        (state, log) = await RunAsync();
        Assert.True(state == "Succeeded", log);
        var points = (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!.OrderBy(p => p.CreatedUtc).ToList();
        var changes = await ChangesAsync(points[^1].Id);
        Assert.Equal(points[^2].Id, changes.PreviousRestorePointId);
        Assert.Equal((1, 1, 0, false), (changes.Added, changes.Changed, changes.Removed, changes.Truncated));
        Assert.Equal(new[] { ("/Users/Alice/Documents/a.txt", "changed"), ("/Users/Alice/Documents/b.txt", "added") }, changes.Files.Select(f => (f.Path, f.Kind)));
        Assert.Null((await ChangesAsync(points[0].Id)).PreviousRestorePointId);

        async Task<FileTreeChangesDto> ChangesAsync(Guid point)
        {
            var mount = await Read<FileMountDto>(client.PostAsJsonAsync("/api/file-restore/mounts", new OpenFileMountRequestDto(point), Ct));
            try
            {
                var c = mount.Volumes.Single(v => v.MountPoint == @"C:\");
                return await Read<FileTreeChangesDto>(client.GetAsync($"/api/file-restore/mounts/{mount.Id}/changes?volume={Uri.EscapeDataString(c.Id)}", Ct));
            }
            finally
            {
                (await client.DeleteAsync($"/api/file-restore/mounts/{mount.Id}", Ct)).EnsureSuccessStatusCode();
            }
        }

        async Task<(string State, string Log)> RunAsync()
        {
            var started = await Read<StartedDto>(client.PostAsJsonAsync($"/api/jobs/{job.Id}/run", new RunJobDto(), Ct));
            var detail = await WaitForSessionAsync(client, started.SessionId);
            return (detail.Session.State, string.Join("\n", (await client.GetFromJsonAsync<List<LogEntryDto>>($"/api/sessions/{started.SessionId}/log", Ct))!.Select(l => l.Message)));
        }
    }
}
