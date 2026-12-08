using System.Net.Http.Json;
using System.Security.Cryptography;
using Backdafuckup.Agent.Protocol;
using Backdafuckup.Contracts;
using Backdafuckup.Core.Repository;
using Backdafuckup.DataMover;
using Backdafuckup.Server.Agents;
using Backdafuckup.Server.Engine;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>Computer backup (spec 2026-11-22-1608): an agent outside any hypervisor backs up its disks "hash first".</summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task A_computer_is_backed_up_by_its_agent_and_the_incremental_sends_only_changed_chunks()
    {
        var client = await SignedInClientAsync();
        var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Computers repo", Path = Path.Combine(_root, "computers") }, Ct));
        var agentHttp = _factory!.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        // A system disk with zeros, and free clusters full of old data (a whole chunk's worth and two clusters inside a chunk).
        const string SystemDisk = "gpt-6f1d2c3b-0000-4000-8000-000000000001";
        var system = new byte[(24L << 20) + 12288];
        RandomNumberGenerator.Fill(system);
        system.AsSpan(4 << 20, 6 << 20).Clear();
        var data = new byte[8L << 20];
        RandomNumberGenerator.Fill(data.AsSpan(0, 3 << 20));
        await using var agent = new FakeComputerAgent(_factory.Services, agentHttp, Path.Combine(_root, "computer-agent.log"));
        agent.Disks[SystemDisk] = system;
        agent.Disks["mbr-1a2b3c4d"] = data;
        agent.FreeRanges[SystemDisk] = [(12L << 20, 2L << 20), ((20L << 20) + 8192, 8192)];
        await agent.StartAsync(Ct);

        // The agent is in no connected hypervisor: it is a computer of its own, with the built-in connection for its jobs.
        var computer = Assert.Single((await client.GetFromJsonAsync<List<ComputerDto>>("/api/computers", Ct))!);
        Assert.Equal(("PC-07", "discovered", true, true), (computer.Name, computer.Origin, computer.Online, computer.CanBackUp));
        Assert.StartsWith("computer-", computer.NativeId, StringComparison.Ordinal);
        var connection = await Read<ComputerConnectionDto>(client.GetAsync("/api/computers/connection", Ct));
        Assert.DoesNotContain((await client.GetFromJsonAsync<List<ConnectionDto>>("/api/connections", Ct))!, c => c.Id == connection.ConnectionId);

        var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
        {
            Name = "Office PCs", ConnectionId = connection.ConnectionId, RepositoryId = repository.Id, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
            Objects = [new JobObjectDto(computer.NativeId, computer.Name)], RetryCount = 0,
        }, Ct));

        var first = await RunAsync(job.Id);
        Assert.True(first.Session.Session.State == "Succeeded", first.Log);
        Assert.Contains("PC-07: The agent takes the shadow copies of the computer's volumes (VSS, copy-only).", first.Log, StringComparison.Ordinal);
        Assert.Contains("PC-07: Disk #9 (USB stick) is not backed up: a USB disk.", first.Log, StringComparison.Ordinal);
        Assert.Contains("PC-07: Disk #10 is not backed up: it has no medium (a size of 0, for example an empty card reader slot).", first.Log, StringComparison.Ordinal);
        Assert.True(agent.LastRequest!.CopyOnly);
        Assert.Equal((Chunks(agent.Expected(SystemDisk)) + Chunks(data), 0), agent.Requests[0]);

        var point = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!);
        Assert.Equal(("Full", "application", RestorePointObjectKinds.Computer), (point.Kind, point.Consistency, point.ObjectKind));
        var store = await _factory.Services.GetRequiredService<RepositoryManager>().GetAsync(repository.Id, Ct);
        await using (var reader = await store.OpenRestorePointAsync(point.Id, Ct))
        {
            Assert.Equal(Core.Hypervisor.HypervisorKind.Computers, reader.Manifest.Source.Provider);
            Assert.Equal(MachineProtocol.DescriptorFormat, reader.Manifest.Metadata!.Format);
            Assert.Equal(("uefi", 8), (reader.Manifest.Vm.Firmware, reader.Manifest.Vm.VCpus));
            Assert.All(reader.Manifest.Disks, d => Assert.Equal(MachineProtocol.Transport, d.Stats.Transport));
            Assert.Equal(Sha(agent.Expected(SystemDisk)), Sha(await ReadDiskAsync(reader, "disk0")));
            Assert.Equal(Sha(data), Sha(await ReadDiskAsync(reader, "disk1")));
        }

        // Two chunks of the system disk change: only they travel (plus the server's audit picks), the rest is compared by hash.
        RandomNumberGenerator.Fill(system.AsSpan(1 << 20, 100));
        RandomNumberGenerator.Fill(system.AsSpan((20 << 20) + 7, 100));
        var second = await RunAsync(job.Id);
        Assert.True(second.Session.Session.State == "Succeeded", second.Log);
        Assert.Contains("read in full and compared by hash with the previous restore point; only changed chunks are sent.", second.Log, StringComparison.Ordinal);
        Assert.Equal(2, agent.Requests[1].Requested - agent.Requests[1].Audits);
        var incremental = (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!.Single(p => p.Id != point.Id);
        Assert.Equal("Incremental", incremental.Kind);
        await using (var reader = await store.OpenRestorePointAsync(incremental.Id, Ct))
        {
            Assert.Equal(Sha(agent.Expected(SystemDisk)), Sha(await ReadDiskAsync(reader, "disk0")));
            Assert.Equal(DiskBackupMode.HashCompare, reader.Manifest.Disks[0].Stats.Mode);
        }

        async Task<(SessionDetailDto Session, string Log)> RunAsync(Guid jobId)
        {
            var started = await Read<StartedDto>(client.PostAsJsonAsync($"/api/jobs/{jobId}/run", new RunJobDto(), Ct));
            var session = await WaitForSessionAsync(client, started.SessionId);
            var log = string.Join("\n", (await client.GetFromJsonAsync<List<LogEntryDto>>($"/api/sessions/{started.SessionId}/log", Ct))!.Select(l => $"{l.Severity}: {l.Message}"));
            return (session, log);
        }
    }

    [Fact]
    public async Task A_computer_that_was_off_at_the_scheduled_run_is_caught_up_once_it_is_online()
    {
        var client = await SignedInClientAsync();
        var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Catch-up repo", Path = Path.Combine(_root, "catch-up") }, Ct));

        // A computer whose agent was last heard of yesterday (it is off).
        var machineGuid = Guid.NewGuid().ToString("D");
        var computerId = Guid.CreateVersion7();
        var nativeId = Data.ComputerEntity.NativeIdOf(computerId);
        await using (var db = await _factory!.Services.GetRequiredService<IDbContextFactory<Data.AppDbContext>>().CreateDbContextAsync(Ct))
        {
            var yesterday = DateTimeOffset.UtcNow.AddDays(-1);
            var old = new Data.AgentEntity { KeyHash = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)), HostName = "PC-11", MachineGuid = machineGuid, EnrolledUtc = yesterday, LastContactUtc = yesterday, ComputerId = computerId };
            db.Agents.Add(old);
            db.Computers.Add(new Data.ComputerEntity { Id = computerId, NativeId = nativeId, Name = "PC-11", AgentId = old.Id, MachineGuid = machineGuid, AddedUtc = yesterday });
            await db.SaveChangesAsync(Ct);
        }

        Assert.False(Assert.Single((await client.GetFromJsonAsync<List<ComputerDto>>("/api/computers", Ct))!, c => c.NativeId == nativeId).Online);

        // Scheduled daily a minute ago (so that run is the one to catch up), no waiting for computers that are off.
        var connection = await Read<ComputerConnectionDto>(client.GetAsync("/api/computers/connection", Ct));
        var at = DateTimeOffset.UtcNow.AddMinutes(-1).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
        {
            Name = "Office PCs at night", ConnectionId = connection.ConnectionId, RepositoryId = repository.Id, Schedule = new ScheduleDto("Daily", at, [], "UTC"),
            Objects = [new JobObjectDto(nativeId, "PC-11")], RetryCount = 0, Computer = new ComputerBackupSettingsDto(WaitOnlineMinutes: 0),
        }, Ct));
        var started = await Read<StartedDto>(client.PostAsJsonAsync($"/api/jobs/{job.Id}/run", new RunJobDto(), Ct));
        var offline = await WaitForSessionAsync(client, started.SessionId);
        var offlineLog = string.Join("\n", (await client.GetFromJsonAsync<List<LogEntryDto>>($"/api/sessions/{started.SessionId}/log", Ct))!.Select(l => l.Message));
        Assert.True(offline.Session.State == "Warning", offlineLog);
        Assert.Contains("PC-11 is offline", offlineLog, StringComparison.Ordinal);
        Assert.Contains("it is backed up when it is online again, until the next scheduled run.", offlineLog, StringComparison.Ordinal);
        Assert.Empty((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!);

        // While it stays off, the scheduler queues nothing.
        var scheduler = _factory.Services.GetRequiredService<JobScheduler>();
        await scheduler.TickAsync(Ct);
        Assert.Single((await client.GetFromJsonAsync<List<SessionSummaryDto>>($"/api/sessions?jobId={job.Id}", Ct))!);

        // The agent was installed again and reports: it takes the computer over (same Windows installation), and the next
        // tick catches the computer up, once.
        var agentHttp = _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await using var agent = new FakeComputerAgent(_factory.Services, agentHttp, Path.Combine(_root, "catch-up-agent.log"), "PC-11") { MachineGuid = machineGuid };
        var disk = new byte[4L << 20];
        RandomNumberGenerator.Fill(disk.AsSpan(0, 2 << 20));
        agent.Disks["gpt-6f1d2c3b-0000-4000-8000-000000000011"] = disk;
        await agent.StartAsync(Ct);
        var computer = Assert.Single((await client.GetFromJsonAsync<List<ComputerDto>>("/api/computers", Ct))!, c => c.Name == "PC-11");
        Assert.Equal((nativeId, agent.AgentId, true), (computer.NativeId, computer.AgentId!.Value, computer.Online));

        await scheduler.TickAsync(Ct);
        var catchUp = (await client.GetFromJsonAsync<List<SessionSummaryDto>>($"/api/sessions?jobId={job.Id}", Ct))!.Single(s => s.Id != started.SessionId);
        Assert.Equal("Office PCs at night (catch-up of 1 computer)", catchUp.Name);
        var caught = await WaitForSessionAsync(client, catchUp.Id);
        Assert.Equal("Succeeded", caught.Session.State);
        Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!);
        await scheduler.TickAsync(Ct);
        Assert.Equal(2, (await client.GetFromJsonAsync<List<SessionSummaryDto>>($"/api/sessions?jobId={job.Id}", Ct))!.Count);
    }

    [Fact]
    public async Task A_computer_whose_backup_failed_is_caught_up_only_when_the_job_says_so()
    {
        var client = await SignedInClientAsync();
        var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Failed catch-up", Path = Path.Combine(_root, "failed-catch-up") }, Ct));
        var agentHttp = _factory!.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await using var agent = new FakeComputerAgent(_factory.Services, agentHttp, Path.Combine(_root, "failed-catch-up-agent.log"), "PC-13")
        {
            SnapshotFails = "The shadow copy storage of C: is full.",
        };
        var disk = new byte[4L << 20];
        RandomNumberGenerator.Fill(disk.AsSpan(0, 1 << 20));
        agent.Disks["gpt-6f1d2c3b-0000-4000-8000-000000000013"] = disk;
        await agent.StartAsync(Ct);
        var computer = Assert.Single((await client.GetFromJsonAsync<List<ComputerDto>>("/api/computers", Ct))!);
        var connection = await Read<ComputerConnectionDto>(client.GetAsync("/api/computers/connection", Ct));
        var at = DateTimeOffset.UtcNow.AddMinutes(-1).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        var save = new SaveJobDto
        {
            Name = "Workstations", ConnectionId = connection.ConnectionId, RepositoryId = repository.Id, Schedule = new ScheduleDto("Daily", at, [], "UTC"),
            Objects = [new JobObjectDto(computer.NativeId, computer.Name)], RetryCount = 0, Computer = new ComputerBackupSettingsDto(WaitOnlineMinutes: 0),
        };
        var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", save, Ct));
        Assert.False((await client.GetFromJsonAsync<JobDto>($"/api/jobs/{job.Id}", Ct))!.Computer!.CatchUpAfterFailures);

        // On, but its backup fails: by default only a computer that was off is caught up.
        var started = await Read<StartedDto>(client.PostAsJsonAsync($"/api/jobs/{job.Id}/run", new RunJobDto(), Ct));
        var run = await WaitForSessionAsync(client, started.SessionId);
        var log = string.Join("\n", (await client.GetFromJsonAsync<List<LogEntryDto>>($"/api/sessions/{started.SessionId}/log", Ct))!.Select(l => l.Message));
        Assert.True(run.Session.State == "Failed", log);
        Assert.Contains("The shadow copy storage of C: is full.", log, StringComparison.Ordinal);
        agent.SnapshotFails = null;
        var scheduler = _factory.Services.GetRequiredService<JobScheduler>();
        await scheduler.TickAsync(Ct);
        Assert.Single((await client.GetFromJsonAsync<List<SessionSummaryDto>>($"/api/sessions?jobId={job.Id}", Ct))!);

        // With "also after failures" the next tick catches it up, once.
        Assert.True((await client.PutAsJsonAsync($"/api/jobs/{job.Id}", save with { Computer = new ComputerBackupSettingsDto(WaitOnlineMinutes: 0, CatchUpAfterFailures: true) }, Ct)).IsSuccessStatusCode);
        Assert.True((await client.GetFromJsonAsync<JobDto>($"/api/jobs/{job.Id}", Ct))!.Computer!.CatchUpAfterFailures);
        await scheduler.TickAsync(Ct);
        var catchUp = (await client.GetFromJsonAsync<List<SessionSummaryDto>>($"/api/sessions?jobId={job.Id}", Ct))!.Single(s => s.Id != started.SessionId);
        Assert.Equal("Workstations (catch-up of 1 computer)", catchUp.Name);
        Assert.Equal("Succeeded", (await WaitForSessionAsync(client, catchUp.Id)).Session.State);
        Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!);
        await scheduler.TickAsync(Ct);
        Assert.Equal(2, (await client.GetFromJsonAsync<List<SessionSummaryDto>>($"/api/sessions?jobId={job.Id}", Ct))!.Count);
    }

    [Fact]
    public async Task A_computer_switched_off_right_before_the_run_ends_with_a_warning_and_is_caught_up_when_it_is_back()
    {
        // Short windows: "online" means a poll within 3 seconds, and the agent has 4 seconds to take a backup.
        var agentOptions = _factory!.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<AgentOptions>>().Value;
        agentOptions.OnlineWindow = TimeSpan.FromSeconds(3);
        agentOptions.MachineAcceptTimeout = TimeSpan.FromSeconds(4);
        var client = await SignedInClientAsync();
        var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Switched off", Path = Path.Combine(_root, "switched-off") }, Ct));
        var agentHttp = _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await using var agent = new FakeComputerAgent(_factory.Services, agentHttp, Path.Combine(_root, "switched-off-agent.log"), "PC-12");
        var disk = new byte[4L << 20];
        RandomNumberGenerator.Fill(disk.AsSpan(0, 1 << 20));
        agent.Disks["gpt-6f1d2c3b-0000-4000-8000-000000000012"] = disk;
        await agent.StartAsync(Ct);
        var computer = Assert.Single((await client.GetFromJsonAsync<List<ComputerDto>>("/api/computers", Ct))!);
        var connection = await Read<ComputerConnectionDto>(client.GetAsync("/api/computers/connection", Ct));
        var at = DateTimeOffset.UtcNow.AddMinutes(-1).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
        {
            Name = "Laptops", ConnectionId = connection.ConnectionId, RepositoryId = repository.Id, Schedule = new ScheduleDto("Daily", at, [], "UTC"),
            Objects = [new JobObjectDto(computer.NativeId, computer.Name)], RetryCount = 0, Computer = new ComputerBackupSettingsDto(WaitOnlineMinutes: 0),
        }, Ct));

        // It reported a moment ago, so the run sends it the backup, but it was switched off and never takes it.
        await agent.StopPollingAsync();
        var started = await Read<StartedDto>(client.PostAsJsonAsync($"/api/jobs/{job.Id}/run", new RunJobDto(), Ct));
        var run = await WaitForSessionAsync(client, started.SessionId);
        var log = string.Join("\n", (await client.GetFromJsonAsync<List<LogEntryDto>>($"/api/sessions/{started.SessionId}/log", Ct))!.Select(l => l.Message));
        Assert.True(run.Session.State == "Warning", log);
        Assert.Contains("PC-12 went offline: its agent on PC-12 (10.0.0.77) did not take the backup within 4 seconds and has not reported since; it is backed up when it is online again", log, StringComparison.Ordinal);
        Assert.Empty((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!);

        // Switched on again: the stale command of the run finds its operation gone, and the catch-up backs the computer up.
        agent.ResumePolling();
        await WaitAsync(async () => (await client.GetFromJsonAsync<List<ComputerDto>>("/api/computers", Ct))!.SingleOrDefault(c => c.Online));
        await _factory.Services.GetRequiredService<JobScheduler>().TickAsync(Ct);
        var catchUp = (await client.GetFromJsonAsync<List<SessionSummaryDto>>($"/api/sessions?jobId={job.Id}", Ct))!.Single(s => s.Id != started.SessionId);
        Assert.Equal("Laptops (catch-up of 1 computer)", catchUp.Name);
        Assert.Equal("Succeeded", (await WaitForSessionAsync(client, catchUp.Id)).Session.State);
        Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!);
    }

    [Fact]
    public async Task A_computer_folder_backup_reads_its_folders_file_by_file_and_the_next_run_only_what_changed()
    {
        var client = await SignedInClientAsync();
        var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Folders repo", Path = Path.Combine(_root, "folders") }, Ct));
        var agentHttp = _factory!.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await using var agent = new FakeComputerAgent(_factory.Services, agentHttp, Path.Combine(_root, "folder-agent.log"), "PC-21");
        const long Time = 1_763_000_000_000_000_000;
        var big = RandomNumberGenerator.GetBytes(6 << 20);
        agent.Files[@"C:\Users\Alice\Documents\offer.docx"] = ("offer v1"u8.ToArray(), Time, Time, 101);
        agent.Files[@"C:\Users\Alice\Documents\big.bin"] = (big, Time, Time, 102);
        agent.Files[@"C:\Users\Alice\notes.tmp"] = ("scratch"u8.ToArray(), Time, Time, 103);
        agent.Files[@"C:\Users\Alice\AppData\Local\Temp\cache.dat"] = ("cache"u8.ToArray(), Time, Time, 104);
        agent.Files[@"C:\Users\Alice\AppData\Roaming\app.ini"] = ("[app]"u8.ToArray(), Time, Time, 105);
        agent.Files[@"C:\Windows\System32\kernel32.dll"] = ("not chosen"u8.ToArray(), Time, Time, 106);
        agent.Files[@"D:\Projects\plan.txt"] = ("plan"u8.ToArray(), Time, Time, 201);
        await agent.StartAsync(Ct);
        var computer = Assert.Single((await client.GetFromJsonAsync<List<ComputerDto>>("/api/computers", Ct))!);
        var connection = await Read<ComputerConnectionDto>(client.GetAsync("/api/computers/connection", Ct));

        // A folder that is no absolute local path is refused.
        using (var bad = await client.PostAsJsonAsync("/api/jobs", new SaveJobDto
        {
            Name = "Bad folders", ConnectionId = connection.ConnectionId, RepositoryId = repository.Id, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
            Objects = [new JobObjectDto(computer.NativeId, computer.Name)], Computer = new ComputerBackupSettingsDto(Folders: [@"\\server\share"]),
        }, Ct))
        {
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, bad.StatusCode);
        }

        var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
        {
            Name = "Profiles", ConnectionId = connection.ConnectionId, RepositoryId = repository.Id, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
            Objects = [new JobObjectDto(computer.NativeId, computer.Name)], RetryCount = 0,
            Computer = new ComputerBackupSettingsDto(Folders: [@"C:\Users\Alice", @"D:\Projects"], ExcludeMasks: ["*.tmp", @"AppData\Local\Temp"]),
        }, Ct));
        var saved = (await client.GetFromJsonAsync<JobDto>($"/api/jobs/{job.Id}", Ct))!;
        Assert.Equal([@"C:\Users\Alice", @"D:\Projects"], saved.Computer!.Folders!);
        Assert.Equal(["*.tmp", @"AppData\Local\Temp"], saved.Computer.ExcludeMasks!);

        var first = await RunAsync(job.Id);
        Assert.True(first.Session.Session.State == "Succeeded", first.Log);
        Assert.Contains(@"The agent takes the shadow copies of the volumes of C:\Users\Alice, D:\Projects (VSS, copy-only) and reads the folders file by file.", first.Log, StringComparison.Ordinal);
        Assert.Equal([@"C:\Users\Alice", @"D:\Projects"], agent.LastRequest!.Folders);
        Assert.Equal(["*.tmp", @"AppData\Local\Temp"], agent.LastRequest.ExcludeMasks);
        var point = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!);
        Assert.Equal([("C", "C", "files"), ("D", "D", "files")], point.Disks.Select(d => (d.Key, d.Name, d.Kind)).Order());

        // The file browser: one drive per volume, only the chosen folders, without what the masks leave out.
        var mount = await Read<FileMountDto>(client.PostAsJsonAsync("/api/file-restore/mounts", new OpenFileMountRequestDto(point.Id), Ct));
        Assert.Equal([(@"C:\", "windows"), (@"D:\", "windows")], mount.Volumes.Select(v => (v.MountPoint, v.Family)).Order());
        var c = mount.Volumes.Single(v => v.MountPoint == @"C:\");
        async Task<List<string>> ListAsync(string volume, string path) =>
            [.. (await client.GetFromJsonAsync<GuestEntryPageDto>($"/api/file-restore/mounts/{mount.Id}/entries?volume={Uri.EscapeDataString(volume)}&path={Uri.EscapeDataString(path)}", Ct))!.Entries.Select(e => e.Name).Order()];
        Assert.Equal(["Users"], await ListAsync(c.Id, "/"));
        Assert.Equal(["AppData", "Documents"], await ListAsync(c.Id, "/Users/Alice"));
        Assert.Equal(["Local", "Roaming"], await ListAsync(c.Id, "/Users/Alice/AppData"));
        Assert.Empty(await ListAsync(c.Id, "/Users/Alice/AppData/Local")); // Temp left out, the folder itself stays
        Assert.Equal(big, await client.GetByteArrayAsync($"/api/file-restore/mounts/{mount.Id}/file?volume={Uri.EscapeDataString(c.Id)}&path=/Users/Alice/Documents/big.bin", Ct));
        (await client.DeleteAsync($"/api/file-restore/mounts/{mount.Id}", Ct)).EnsureSuccessStatusCode();

        // No VM from a folder backup.
        using (var asVm = await client.PostAsJsonAsync("/api/restores", new RestoreRequestDto { RestorePointId = point.Id, TargetConnectionId = connection.ConnectionId }, Ct))
        {
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, asVm.StatusCode);
        }

        // One file changes: the next run reads only it; the rest is taken over from the previous restore point.
        agent.Files[@"C:\Users\Alice\Documents\offer.docx"] = ("offer v2, longer"u8.ToArray(), Time + 5_000_000_000, Time + 5_000_000_000, 101);
        var second = await RunAsync(job.Id);
        Assert.True(second.Session.Session.State == "Succeeded", second.Log);
        Assert.Contains("Volume C: 3 file(s) in 6 folder(s), 6.0 MB, read file by file through the agent, from the shadow copy of C:", second.Log, StringComparison.Ordinal);
        Assert.Contains("2 file(s) unchanged since the previous run (6.0 MB not read again)", second.Log, StringComparison.Ordinal);
        Assert.Contains("Volume D: 1 file(s) in 1 folder(s)", second.Log, StringComparison.Ordinal);
        var newest = (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!.OrderByDescending(p => p.CreatedUtc).First();
        var again = await Read<FileMountDto>(client.PostAsJsonAsync("/api/file-restore/mounts", new OpenFileMountRequestDto(newest.Id), Ct));
        var c2 = again.Volumes.Single(v => v.MountPoint == @"C:\");
        Assert.Equal("offer v2, longer"u8.ToArray(), await client.GetByteArrayAsync($"/api/file-restore/mounts/{again.Id}/file?volume={Uri.EscapeDataString(c2.Id)}&path=/Users/Alice/Documents/offer.docx", Ct));
        Assert.Equal(big, await client.GetByteArrayAsync($"/api/file-restore/mounts/{again.Id}/file?volume={Uri.EscapeDataString(c2.Id)}&path=/Users/Alice/Documents/big.bin", Ct));

        async Task<(SessionDetailDto Session, string Log)> RunAsync(Guid jobId)
        {
            var started = await Read<StartedDto>(client.PostAsJsonAsync($"/api/jobs/{jobId}/run", new RunJobDto(), Ct));
            var detail = await WaitForSessionAsync(client, started.SessionId);
            return (detail, string.Join("\n", (await client.GetFromJsonAsync<List<LogEntryDto>>($"/api/sessions/{started.SessionId}/log", Ct))!.Select(l => l.Message)));
        }
    }

    private static int Chunks(byte[] disk)
    {
        var count = 0;
        for (long offset = 0; offset < disk.LongLength; offset += 1 << 20)
        {
            count += disk.AsSpan((int)offset, (int)Math.Min(1 << 20, disk.LongLength - offset)).ContainsAnyExcept((byte)0) ? 1 : 0;
        }

        return count;
    }

    private static async Task<byte[]> ReadDiskAsync(IRestorePointReader reader, string key)
    {
        var image = await RestorePointDiskImage.OpenAsync(reader, key, Ct);
        await using var stream = image.OpenSequential(prefetchChunks: 4, workers: 2);
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, Ct);
        return memory.ToArray();
    }

    private static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
}
