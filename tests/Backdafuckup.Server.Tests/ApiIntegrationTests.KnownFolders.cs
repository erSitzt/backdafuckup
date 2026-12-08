using System.Net.Http.Json;
using Backdafuckup.Agent.Protocol;
using Backdafuckup.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Backdafuckup.Server.Tests;

/// <summary>
/// The known folders of every user profile in a folder backup, wherever each profile keeps them, and files only online in
/// the cloud left out and counted (spec 2026-12-08-1222-known-folders-and-onedrive).
/// </summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task Known_folders_are_backed_up_where_each_profile_keeps_them_and_files_only_online_are_left_out()
    {
        var client = await SignedInClientAsync();
        var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Known repo", Path = Path.Combine(_root, "known") }, Ct));
        var agentHttp = _factory!.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await using var agent = new FakeComputerAgent(_factory.Services, agentHttp, Path.Combine(_root, "known-agent.log"), "PC-51");
        const long Time = 1_763_000_000_000_000_000;
        const string Cloud = @"C:\Users\alice\OneDrive - Contoso";
        agent.Files[@"C:\Users\alice\Desktop\todo.txt"] = ("todo"u8.ToArray(), Time, Time, 701);
        agent.Files[Cloud + @"\Documents\offer.docx"] = ("offer"u8.ToArray(), Time, Time, 702);
        agent.Files[Cloud + @"\Documents\film.mp4"] = (new byte[4096], Time, Time, 703);
        agent.Files[@"C:\Users\alice\Downloads\setup.exe"] = ("not chosen"u8.ToArray(), Time, Time, 704);
        agent.Files[@"C:\Users\carol\Desktop\plan.txt"] = ("plan"u8.ToArray(), Time, Time, 705);
        agent.OnlineOnly.Add(Cloud + @"\Documents\film.mp4");
        agent.Profiles.Add(new MachineProfileFolders
        {
            User = "alice", Profile = @"C:\Users\alice",
            Folders =
            [
                new MachineKnownFolder { Name = "Desktop", Path = @"C:\Users\alice\Desktop" },
                new MachineKnownFolder { Name = "Documents", Path = Cloud + @"\Documents", Place = KnownFolderPlaces.OneDrive },
                new MachineKnownFolder { Name = "Pictures", Path = Cloud + @"\Pictures", Place = KnownFolderPlaces.Missing },
                new MachineKnownFolder { Name = "Downloads", Path = @"C:\Users\alice\Downloads" },
            ],
        });
        agent.Profiles.Add(new MachineProfileFolders
        {
            User = "bob", Profile = @"C:\Users\bob",
            Folders =
            [
                new MachineKnownFolder { Name = "Desktop", Path = @"%HOMESHARE%\Desktop", Place = KnownFolderPlaces.Unresolved, Note = "%HOMESHARE% is not set" },
                new MachineKnownFolder { Name = "Documents", Path = @"\\files.corp.example\home\bob\Documents", Place = KnownFolderPlaces.Share },
            ],
        });
        agent.Profiles.Add(new MachineProfileFolders
        {
            User = "carol", Profile = @"C:\Users\carol", Note = "its settings cannot be read (the file is locked); the default folders are taken",
            Folders = [new MachineKnownFolder { Name = "Desktop", Path = @"C:\Users\carol\Desktop" }],
        });
        await agent.StartAsync(Ct);
        var computer = Assert.Single((await client.GetFromJsonAsync<List<ComputerDto>>("/api/computers", Ct))!);
        var connection = await Read<ComputerConnectionDto>(client.GetAsync("/api/computers/connection", Ct));
        var save = new SaveJobDto
        {
            Name = "Profiles", ConnectionId = connection.ConnectionId, RepositoryId = repository.Id, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
            Objects = [new JobObjectDto(computer.NativeId, computer.Name)], RetryCount = 0,
            Computer = new ComputerBackupSettingsDto(KnownFolders: ["Pictures", "Documents", "Desktop", "Pictures"]),
        };

        // A name that is no known folder is refused; the chosen ones are kept in the console's order.
        using (var bad = await client.PostAsJsonAsync("/api/jobs", save with { Computer = new ComputerBackupSettingsDto(KnownFolders: ["Desktop", "Library"]) }, Ct))
        {
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, bad.StatusCode);
            Assert.Contains("Library: no known folder", await bad.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", save, Ct));
        var settings = (await client.GetFromJsonAsync<JobDto>($"/api/jobs/{job.Id}", Ct))!.Computer!;
        Assert.Equal(["Desktop", "Documents", "Pictures"], settings.KnownFolders!);
        Assert.Empty(settings.Folders!);

        var (state, log) = await RunAsync(job.Id);
        Assert.True(state is "Succeeded" or "Warning", log);
        Assert.Equal(["Desktop", "Documents", "Pictures"], agent.LastRequest!.KnownFolders);
        Assert.Empty(agent.LastRequest.Folders);
        Assert.True(log.Contains("The agent takes the shadow copies of the volumes of the known folders Desktop, Documents, Pictures of every profile (VSS, copy-only) and reads the folders file by file.", StringComparison.Ordinal), log);
        Assert.True(log.Contains($@"Info: PC-51: Known folders of alice: Desktop C:\Users\alice\Desktop; Documents {Cloud}\Documents (OneDrive); Pictures: none.", StringComparison.Ordinal), log);
        Assert.True(log.Contains("Info: PC-51: Known folders of bob: none here.", StringComparison.Ordinal), log);
        Assert.True(log.Contains(@"Warning: PC-51: Documents of bob is on a share (\\files.corp.example\home\bob\Documents), not on this computer; it is left out.", StringComparison.Ordinal), log);
        Assert.True(log.Contains("Warning: PC-51: Desktop of bob cannot be found (%HOMESHARE% is not set); it is left out.", StringComparison.Ordinal), log);
        Assert.True(log.Contains(@"Warning: PC-51: Profile carol (C:\Users\carol): its settings cannot be read (the file is locked); the default folders are taken.", StringComparison.Ordinal), log);
        Assert.True(log.Contains(@"Info: PC-51: Known folders of carol: Desktop C:\Users\carol\Desktop.", StringComparison.Ordinal), log);
        Assert.True(log.Contains("Info: PC-51: Volume C: 1 file(s) (", StringComparison.Ordinal), log);
        Assert.True(log.Contains($@") only online in OneDrive or other cloud storage are left out (for example {Cloud}\Documents\film.mp4); nothing is downloaded.", StringComparison.Ordinal), log);

        // The restore point holds the known folders found, without the file only online and without Downloads.
        var point = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!);
        var mount = await Read<FileMountDto>(client.PostAsJsonAsync("/api/file-restore/mounts", new OpenFileMountRequestDto(point.Id), Ct));
        var c = Assert.Single(mount.Volumes);
        async Task<List<string>> ListAsync(string path) =>
            [.. (await client.GetFromJsonAsync<GuestEntryPageDto>($"/api/file-restore/mounts/{mount.Id}/entries?volume={Uri.EscapeDataString(c.Id)}&path={Uri.EscapeDataString(path)}", Ct))!.Entries.Select(e => e.Name).Order()];
        Assert.Equal(["alice", "carol"], await ListAsync("/Users"));
        Assert.Equal(["Desktop", "OneDrive - Contoso"], await ListAsync("/Users/alice"));
        Assert.Equal(["offer.docx"], await ListAsync("/Users/alice/OneDrive - Contoso/Documents"));
        Assert.Equal(["plan.txt"], await ListAsync("/Users/carol/Desktop"));
        (await client.DeleteAsync($"/api/file-restore/mounts/{mount.Id}", Ct)).EnsureSuccessStatusCode();

        async Task<(string State, string Log)> RunAsync(Guid jobId)
        {
            var started = await Read<StartedDto>(client.PostAsJsonAsync($"/api/jobs/{jobId}/run", new RunJobDto(), Ct));
            var detail = await WaitForSessionAsync(client, started.SessionId);
            return (detail.Session.State, string.Join("\n", (await client.GetFromJsonAsync<List<LogEntryDto>>($"/api/sessions/{started.SessionId}/log", Ct))!.Select(l => $"{l.Severity}: {l.Message}")));
        }
    }

    [Fact]
    public async Task An_agent_that_cannot_find_known_folders_backs_up_only_the_fixed_folders_or_fails_without_any()
    {
        var client = await SignedInClientAsync();
        var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Old known repo", Path = Path.Combine(_root, "old-known") }, Ct));
        var agentHttp = _factory!.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await using var agent = new FakeComputerAgent(_factory.Services, agentHttp, Path.Combine(_root, "old-known-agent.log"), "PC-52") { FindsKnownFolders = false };
        const long Time = 1_763_000_000_000_000_000;
        agent.Files[@"D:\Data\ledger.xlsx"] = ("ledger"u8.ToArray(), Time, Time, 801);
        agent.Profiles.Add(new MachineProfileFolders { User = "alice", Profile = @"C:\Users\alice", Folders = [new MachineKnownFolder { Name = "Desktop", Path = @"C:\Users\alice\Desktop" }] });
        await agent.StartAsync(Ct);
        var computer = Assert.Single((await client.GetFromJsonAsync<List<ComputerDto>>("/api/computers", Ct))!);
        var connection = await Read<ComputerConnectionDto>(client.GetAsync("/api/computers/connection", Ct));
        var save = new SaveJobDto
        {
            Name = "Old agent", ConnectionId = connection.ConnectionId, RepositoryId = repository.Id, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
            Objects = [new JobObjectDto(computer.NativeId, computer.Name)], RetryCount = 0,
            Computer = new ComputerBackupSettingsDto(Folders: [@"D:\Data"], KnownFolders: ["Desktop"]),
        };
        var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", save, Ct));

        var (state, log) = await RunAsync(job.Id);
        Assert.True(state is "Succeeded" or "Warning", log);
        Assert.True(log.Contains("Warning: PC-52: Its agent (test) cannot find the known folders (Desktop); only the job's other folders are backed up. Update it.", StringComparison.Ordinal), log);
        Assert.Empty(agent.LastRequest!.KnownFolders);
        Assert.Equal([@"D:\Data"], agent.LastRequest.Folders);

        // Known folders alone: the agent would read an empty folder list as the whole computer, so the run fails.
        Assert.True((await client.PutAsJsonAsync($"/api/jobs/{job.Id}", save with { Computer = new ComputerBackupSettingsDto(KnownFolders: ["Desktop"]) }, Ct)).IsSuccessStatusCode);
        var requests = agent.Requests.Count;
        (state, log) = await RunAsync(job.Id);
        Assert.Equal("Failed", state);
        Assert.True(log.Contains("PC-52: its agent (test) cannot find the known folders (Desktop); update it.", StringComparison.Ordinal), log);
        Assert.Equal(requests, agent.Requests.Count);

        async Task<(string State, string Log)> RunAsync(Guid jobId)
        {
            var started = await Read<StartedDto>(client.PostAsJsonAsync($"/api/jobs/{jobId}/run", new RunJobDto(), Ct));
            var detail = await WaitForSessionAsync(client, started.SessionId);
            return (detail.Session.State, string.Join("\n", (await client.GetFromJsonAsync<List<LogEntryDto>>($"/api/sessions/{started.SessionId}/log", Ct))!.Select(l => $"{l.Severity}: {l.Message}")));
        }
    }
}
