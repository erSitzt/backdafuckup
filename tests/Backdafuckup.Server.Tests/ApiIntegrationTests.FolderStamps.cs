using System.Net.Http.Json;
using Backdafuckup.Agent.Core.Machine;
using Backdafuckup.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Backdafuckup.Server.Tests;

/// <summary>
/// Folder backups compare the files' stamps, not only size and times (spec 2026-12-04-1144-folder-change-detection): a
/// registry hive is written without new times, so only its file record shows the change.
/// </summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task A_file_written_with_the_same_size_and_times_is_read_again_by_its_stamp_and_runs_say_why_they_read_files()
    {
        var client = await SignedInClientAsync();
        var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Stamps repo", Path = Path.Combine(_root, "stamps") }, Ct));
        var agentHttp = _factory!.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await using var agent = new FakeComputerAgent(_factory.Services, agentHttp, Path.Combine(_root, "stamps-agent.log"), "PC-41");
        const long Time = 1_763_000_000_000_000_000;
        const string Hive = @"C:\Users\Alice\NTUSER.DAT";
        agent.Files[Hive] = ("hive, version 1"u8.ToArray(), Time, Time, 501);
        agent.Files[@"C:\Users\Alice\Documents\a.txt"] = ("a"u8.ToArray(), Time, Time, 502);
        await agent.StartAsync(Ct);
        var computer = Assert.Single((await client.GetFromJsonAsync<List<ComputerDto>>("/api/computers", Ct))!);
        var connection = await Read<ComputerConnectionDto>(client.GetAsync("/api/computers/connection", Ct));
        var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
        {
            Name = "Profile", ConnectionId = connection.ConnectionId, RepositoryId = repository.Id, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
            Objects = [new JobObjectDto(computer.NativeId, computer.Name)], RetryCount = 0, Computer = new ComputerBackupSettingsDto(Folders: [@"C:\Users\Alice"]),
        }, Ct));

        var (state, log) = await RunAsync();
        Assert.True(state == "Succeeded", log);
        Assert.True(log.Contains("Volume C: no previous restore point of this job has it; every file is read.", StringComparison.Ordinal), log);
        Assert.False(log.Contains("file(s) read:", StringComparison.Ordinal), log);

        (state, log) = await RunAsync();
        Assert.True(state == "Succeeded", log);
        Assert.True(log.Contains("2 file(s) unchanged since the previous run", StringComparison.Ordinal), log);

        // The hive is written as Windows writes it: same size, same times, a new journal number in its file record.
        agent.Files[Hive] = ("hive, version 2"u8.ToArray(), Time, Time, 501);
        agent.Usns[Hive] = 1;
        (state, log) = await RunAsync();
        Assert.True(state == "Succeeded", log);
        Assert.True(log.Contains("Volume C: file(s) read: 1 changed with the same size and times (their file record changed) (Users/Alice/NTUSER.DAT).", StringComparison.Ordinal), log);
        Assert.True(log.Contains("1 file(s) unchanged since the previous run", StringComparison.Ordinal), log);
        Assert.Equal("hive, version 2"u8.ToArray(), await HiveAsync());

        // An agent without stamps compares size and times only: the next such write is missed (why stamps exist).
        agent.StampsFiles = false;
        agent.Files[Hive] = ("hive, version 3"u8.ToArray(), Time, Time, 501);
        agent.Usns[Hive] = 2;
        (state, log) = await RunAsync();
        Assert.True(state == "Succeeded", log);
        Assert.Equal("hive, version 2"u8.ToArray(), await HiveAsync());

        // Back with stamps: the previous run kept none, so every file is read once and the hive is right again.
        agent.StampsFiles = true;
        (state, log) = await RunAsync();
        Assert.True(state == "Succeeded", log);
        Assert.True(log.Contains("Volume C: the previous run kept no stamps of the files; every file is read once to take them.", StringComparison.Ordinal), log);
        Assert.True(log.Contains("Volume C: file(s) read: 2 not comparable with the previous run.", StringComparison.Ordinal), log);
        Assert.Equal("hive, version 3"u8.ToArray(), await HiveAsync());

        // Another volume identity (a new change journal): every file once more.
        agent.StampIdentity = "0123456789ABCDEF/00000000000000BB";
        (state, log) = await RunAsync();
        Assert.True(state == "Succeeded", log);
        Assert.True(log.Contains("the previous run's stamps are of another kind or volume", StringComparison.Ordinal), log);

        // A file system without file records: size and times only, with a warning that says so.
        agent.StampKind = string.Empty;
        (state, log) = await RunAsync();
        Assert.True(state == "Warning", log);
        Assert.True(log.Contains("Volume C: the file system of the volume is FAT32, which keeps no file records to compare: files are compared by size and times only", StringComparison.Ordinal), log);

        async Task<(string State, string Log)> RunAsync()
        {
            var started = await Read<StartedDto>(client.PostAsJsonAsync($"/api/jobs/{job.Id}/run", new RunJobDto(), Ct));
            var detail = await WaitForSessionAsync(client, started.SessionId);
            return (detail.Session.State, string.Join("\n", (await client.GetFromJsonAsync<List<LogEntryDto>>($"/api/sessions/{started.SessionId}/log", Ct))!.Select(l => l.Message)));
        }

        async Task<byte[]> HiveAsync()
        {
            var newest = (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!.OrderByDescending(p => p.CreatedUtc).First();
            var mount = await Read<FileMountDto>(client.PostAsJsonAsync("/api/file-restore/mounts", new OpenFileMountRequestDto(newest.Id), Ct));
            try
            {
                var c = mount.Volumes.Single(v => v.MountPoint == @"C:\");
                return await client.GetByteArrayAsync($"/api/file-restore/mounts/{mount.Id}/file?volume={Uri.EscapeDataString(c.Id)}&path=/Users/Alice/NTUSER.DAT", Ct);
            }
            finally
            {
                (await client.DeleteAsync($"/api/file-restore/mounts/{mount.Id}", Ct)).EnsureSuccessStatusCode();
            }
        }
    }
}
