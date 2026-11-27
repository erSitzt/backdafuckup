using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Backdafuckup.Contracts;
using Backdafuckup.Proxy;
using Backdafuckup.Server.Agents;
using Backdafuckup.Server.Engine;
using Backdafuckup.Storage.Remote;
using Backdafuckup.Tape.Agent;
using Backdafuckup.Testing.Proxy;
using Backdafuckup.Testing.Tape;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>
/// Tape on the proxy (spec 2026-11-24-1246): a proxy that holds the repository and the tape library writes the archive
/// files of a tape job itself, from its repository to its drive; the server keeps tapes, labels, robot, restore-point
/// files and catalog. What comes back from tape is the backup, byte for byte.
/// </summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task A_tape_job_writes_a_proxy_repository_to_the_proxys_own_drive_on_the_proxy()
    {
        var client = await SignedInClientAsync();
        await _factory!.Services.GetRequiredService<AgentSettingsStore>().SetServerUrlAsync("https://localhost/", Ct);
        var created = await Read<ProxyInstallDto>(client.PostAsJsonAsync("/api/proxies", new CreateProxyDto("tape-proxy"), Ct));
        var key = (await Read<EnrollProxyResponseDto>(client.PostAsJsonAsync("/api/agent/proxies/enroll", new EnrollProxyRequestDto(created.Proxy.Id, created.InstallToken, "tape-proxy"), Ct))).AgentKey;
        var proxyId = created.Proxy.Id;
        var hostId = $"proxy:{proxyId:D}";

        // The proxy's machine has a library with small tapes (the copy spreads over several) and a repository.
        var fake = new FakeTapeLibrary(drives: 1, slots: 8, mailSlots: 1) { SerialPrefix = "PT", BecomingReadyPolls = 1, HoloQuirks = true };
        for (var i = 0; i < 6; i++)
        {
            fake.AddCartridge($"PTA00{i}L9", 12L << 20);
        }

        var log = new ConcurrentQueue<string>();
        var devices = new LocalTapeDevices();
        await using var tape = new ProxyTapeRole(
            new FakeTapeHost(fake), ct => ConnectAgentSocketAsync(new Uri(_factory.Server.BaseAddress, ProxyAgentProtocol.TapePath(proxyId)), key, ct), "the test server", "test", log.Enqueue)
        {
            MaxPause = TimeSpan.FromMilliseconds(300), Local = devices,
        };
        await using var repositories = new ProxyRepositoryRole(
            new RepositoryHost(log: log.Enqueue, tapeArchives: new ProxyTapeArchives(devices, log.Enqueue)),
            (session, lane, lanes, ct) => ConnectAgentSocketAsync(new Uri(_factory.Server.BaseAddress, ProxyAgentProtocol.RepositoryPath(proxyId, session, lane, lanes)), key, ct),
            log.Enqueue) { MaxPause = TimeSpan.FromMilliseconds(300) };
        var agent = new ProxyAgentClient(
            new ProxyAgentSettings(_factory.Server.BaseAddress, proxyId, key), new ProxyHostInfo("tape-proxy.corp.example", null, null, ["10.26.16.97"], "test", null),
            new FileBlockDevices(), ConnectAgentSocketAsync, log.Enqueue, repositories: repositories, tape: tape.SetAsync);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = agent.RunAsync(stop.Token);
        try
        {
            await WaitAsync(async () => (await client.GetFromJsonAsync<List<ProxyDto>>("/api/proxies", Ct))!.SingleOrDefault(p => p.Id == proxyId && p.Online));
            Assert.True((await Read<ProxyDto>(client.PutAsJsonAsync($"/api/proxies/{proxyId}/tape", new SetProxyTapeDto(true), Ct))).TapeEnabled);
            await WaitAsync(async () => (await client.GetFromJsonAsync<List<TapeHostDto>>("/api/tape/hosts", Ct))!.SingleOrDefault(h => h.Id == hostId && h.Online));

            // A VM of 24 MiB that does not compress, with a hole, backed up into the proxy's repository.
            var onProxy = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories",
                new CreateRepositoryDto { Name = "Repository on the tape proxy", Path = Path.Combine(_root, "tape-proxy-repo"), HostProxyId = proxyId }, Ct));
            var image = RandomNumberGenerator.GetBytes(24 << 20);
            Array.Clear(image, 4 << 20, 2 << 20);
            var point = await BackUpImageAsync(client, "tp01", image, configureJob: job => job with { RepositoryId = onProxy.Id });

            var scan = await Read<TapeScanDto>(client.PostAsync($"/api/tape/hosts/{Uri.EscapeDataString(hostId)}/scan", null, Ct));
            var changer = Assert.Single(scan.Changers);
            var library = await Read<TapeLibraryDto>(client.PostAsJsonAsync(
                "/api/tape/libraries", new CreateTapeLibraryDto("Proxy library", hostId, changer.Changer.Serial, [new(changer.Drives[0].Serial!, changer.Drives[0].Element, null)]), Ct));
            var tapeKey = await Read<TapeKeyDto>(client.PostAsJsonAsync("/api/tape/keys", new CreateTapeKeyDto("Proxy key", "correct horse battery staple"), Ct));
            var pool = await Read<MediaPoolDto>(client.PostAsJsonAsync("/api/tape/pools",
                new MediaPoolRequestDto("Proxy weekly", library.Id, NewSet: "Never", RetentionDays: 7, Encryption: "Software", KeyId: tapeKey.Id), Ct));
            var job = await Read<TapeJobDto>(client.PostAsJsonAsync("/api/tape/jobs", new TapeJobRequestDto("Proxy to tape", pool.Id, [point.JobId!.Value]), Ct));

            // The archive files are written on the proxy, over several tapes; the server writes labels and the restore-point file.
            var run = await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsync($"/api/tape/jobs/{job.Id}/run", null, Ct))).SessionId);
            var lines = (await client.GetFromJsonAsync<List<LogEntryDto>>($"/api/sessions/{run.Session.Id}/log", Ct))!.Select(l => l.Message).ToList();
            Assert.True(run.Session.State == "Succeeded", run.Session.Summary + "\n" + string.Join("\n", lines));
            Assert.Contains(lines, l => l.Contains("The proxy that holds the repository wrote its chunks to the drive itself", StringComparison.Ordinal));

            // The data path: from the repository to the proxy that holds it, from there to its drive; nothing through the server.
            var path = (await client.GetFromJsonAsync<DataPathDto>($"/api/sessions/{run.Session.Id}/data-path", Ct))!;
            var toDrive = Assert.Single(path.Edges, e => e.Transport == "tape");
            var drive = path.Nodes.Single(n => n.Id == toDrive.To);
            Assert.Equal(DataPathNodeKinds.Drive, drive.Kind);
            Assert.StartsWith("on ", drive.Detail, StringComparison.Ordinal);
            Assert.Equal(DataPathNodeKinds.Proxy, path.Nodes.Single(n => n.Id == toDrive.From).Kind);
            Assert.True(toDrive.Bytes > 0, toDrive.ToString());
            Assert.DoesNotContain(path.Edges, e => e.Kind == DataPathEdgeKinds.Data && (e.From == "server" || e.To == "server"));
            Assert.True(log.Count(l => l.StartsWith("Tape archive file ", StringComparison.Ordinal) && l.Contains("written from the repository", StringComparison.Ordinal)) >= 2,
                string.Join("\n", log.Where(l => l.Contains("archive", StringComparison.OrdinalIgnoreCase))));
            var copy = Assert.Single((await client.GetFromJsonAsync<List<TapeCopyDto>>("/api/tape/copies", Ct))!, c => c.Kind == "restore-point");
            Assert.True(copy.Encrypted);
            Assert.True(copy.Tapes.Count >= 2, $"tapes: {string.Join(", ", copy.Tapes.Select(t => t.Barcode))}");

            // Back from tape into a repository of this server: byte for byte.
            var target = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "From proxy tape", Path = Path.Combine(_root, "from-proxy-tape") }, Ct));
            var restore = await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsJsonAsync($"/api/tape/copies/{copy.Id}/restore", new TapeRestoreRequestDto(target.Id), Ct))).SessionId);
            Assert.True(restore.Session.State == "Succeeded", restore.Session.Summary);
            var imported = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>("/api/restore-points", Ct))!, r => r.RepositoryId == target.Id);
            var repository = await _factory.Services.GetRequiredService<RepositoryManager>().GetAsync(target.Id, Ct);
            await using var reader = await repository.OpenRestorePointAsync(imported.Id, Ct);
            var index = await reader.ReadDiskIndexAsync(reader.Manifest.Disks[0].Key, Ct);
            var disk = new byte[image.Length];
            var buffer = new byte[index.ChunkSize];
            for (var i = 0; i < index.Entries.Length; i++)
            {
                if (!index.Entries[i].IsZero)
                {
                    var n = await reader.Chunks.ReadAsync(index.Entries[i], buffer, Ct);
                    buffer.AsSpan(0, n).CopyTo(disk.AsSpan(i * index.ChunkSize));
                }
            }

            Assert.True(image.AsSpan().SequenceEqual(disk), "the disk read back from tape differs");
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }
}
