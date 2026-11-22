using System.Net.Http.Json;
using System.Security.Cryptography;
using Backdafuckup.Agent.Protocol;
using Backdafuckup.Contracts;
using Backdafuckup.Core.Repository;
using Backdafuckup.DataMover;
using Backdafuckup.Server.Engine;
using Microsoft.AspNetCore.Mvc.Testing;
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
