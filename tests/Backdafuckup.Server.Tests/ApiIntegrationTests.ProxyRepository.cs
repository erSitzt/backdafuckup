using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Proxy;
using Backdafuckup.Server.Agents;
using Backdafuckup.Storage.Remote;
using Backdafuckup.Testing.Proxy;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>A repository held by a backup proxy (spec 2026-11-24-1246, stage 1): the server reaches it only through the proxy's agent.</summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task A_repository_on_a_proxy_takes_backups_restores_verifies_and_collects_garbage_through_its_agent()
    {
        var client = await SignedInClientAsync();
        await _factory!.Services.GetRequiredService<AgentSettingsStore>().SetServerUrlAsync("https://localhost/", Ct);
        var created = await Read<ProxyInstallDto>(client.PostAsJsonAsync("/api/proxies", new CreateProxyDto("repo-proxy"), Ct));
        var enrolled = await Read<EnrollProxyResponseDto>(client.PostAsJsonAsync("/api/agent/proxies/enroll", new EnrollProxyRequestDto(created.Proxy.Id, created.InstallToken, "repo-proxy"), Ct));
        var proxyId = created.Proxy.Id;
        var directory = Path.Combine(_root, "on-proxy");

        // The proxy's agent with its repository role (the repository's only owner), in this process.
        var log = new ConcurrentQueue<string>();
        var role = new ProxyRepositoryRole(
            new RepositoryHost(log: log.Enqueue),
            (session, lane, lanes, ct) => ConnectAgentSocketAsync(new Uri(_factory.Server.BaseAddress, ProxyAgentProtocol.RepositoryPath(proxyId, session, lane, lanes)), enrolled.AgentKey, ct),
            log.Enqueue) { MaxPause = TimeSpan.FromMilliseconds(300) };
        var agent = new ProxyAgentClient(
            new ProxyAgentSettings(_factory.Server.BaseAddress, proxyId, enrolled.AgentKey),
            new ProxyHostInfo("repo-proxy.corp.example", null, null, ["10.26.16.93"], "0.3.0", null),
            new FileBlockDevices(), ConnectAgentSocketAsync, log.Enqueue, repositories: role);
        async Task<ProxyDto> Proxy() => (await client.GetFromJsonAsync<List<ProxyDto>>("/api/proxies", Ct))!.Single(p => p.Id == proxyId);
        async Task<RepositoryDto> Repository(Guid id) => (await client.GetFromJsonAsync<List<RepositoryDto>>("/api/repositories", Ct))!.Single(r => r.Id == id);

        var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = agent.RunAsync(stop.Token);
        await Until(async () => (await Proxy()).Online);
        Assert.Contains(ProxyAgentProtocol.CapabilityRepository, (await Proxy()).Capabilities);

        // Created on the proxy, at a path of its machine.
        var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "On proxy", Path = directory, HostProxyId = proxyId }, Ct));
        Assert.Equal(proxyId, repository.HostProxyId);
        Assert.True(File.Exists(Path.Combine(directory, "repo.json")));
        Assert.Equal("Online", (await Repository(repository.Id)).State);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Again", Path = directory, HostProxyId = proxyId }, Ct)).StatusCode);

        // A backup from the pool lands there (through the server, hash first), then an incremental.
        var (vm, disks) = _pool.AddVm("app-on-proxy", 4 << 20);
        _pool.WriteDisk(disks[0], 0, [.. Enumerable.Repeat((byte)0x3C, 1 << 20)]);
        var connection = await Read<ConnectionDto>(client.PostAsJsonAsync("/api/connections", new CreateConnectionDto { DisplayName = "Lab pool", Address = "xcp1", UserName = "root", Password = "secret" }, Ct));
        var job = (await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
        {
            Name = "To the proxy", ConnectionId = connection.Id, RepositoryId = repository.Id, RetentionPoints = 7, RetryCount = 0,
            Schedule = new ScheduleDto("Daily", "22:00", [], "Europe/Berlin"), Objects = [new JobObjectDto(vm, "app-on-proxy")],
        }, Ct))).Id;
        var first = await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsJsonAsync($"/api/jobs/{job}/run", new RunJobDto(), Ct))).SessionId);
        Assert.True(first.Session.State == "Succeeded", first.Session.Summary);
        _pool.WriteDisk(disks[0], 2 << 20, [.. Enumerable.Repeat((byte)0x5D, 1 << 20)]);
        var second = await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsJsonAsync($"/api/jobs/{job}/run", new RunJobDto(), Ct))).SessionId);
        Assert.True(second.Session.State == "Succeeded", second.Session.Summary);
        var points = (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job}", Ct))!.OrderBy(p => p.CreatedUtc).ToList();
        Assert.Equal(2, points.Count);
        Assert.True(Directory.EnumerateFiles(Path.Combine(directory, "restore-points"), "manifest.json", SearchOption.AllDirectories).Count() == 2);

        // Verified on the proxy; restored as a new VM.
        Assert.True((await Read<VerifyResultDto>(client.PostAsync($"/api/restore-points/{points[1].Id}/verify?full=true", null, Ct))).Ok);
        var restore = await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsJsonAsync("/api/restores",
            new RestoreRequestDto { RestorePointId = points[1].Id, Mode = RestoreModeDto.AlternateLocation, VmName = "app-from-proxy" }, Ct))).SessionId);
        Assert.True(restore.Session.State == "Succeeded", restore.Session.Summary);
        Assert.Contains(_pool.Records("VM"), v => Backdafuckup.Xen.Xapi.XapiRecord.Str(v, "name_label") == "app-from-proxy");

        // Deleting the first restore point and collecting garbage run on the proxy.
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/restore-points/{points[0].Id}", Ct)).StatusCode);
        Assert.Single(Directory.EnumerateFiles(Path.Combine(directory, "restore-points"), "manifest.json", SearchOption.AllDirectories));
        var gc = await Read<StartedDto>(client.PostAsync($"/api/repositories/{repository.Id}/gc", null, Ct));
        Assert.Equal("Succeeded", (await WaitForSessionAsync(client, gc.SessionId)).Session.State);

        // The proxy goes away: its repository is offline, and backups into it fail with the reason.
        await stop.CancelAsync();
        await running;
        await role.DisposeAsync();
        await Until(async () => (await Repository(repository.Id)).State == "Offline");
        var offline = await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsJsonAsync($"/api/jobs/{job}/run", new RunJobDto(), Ct))).SessionId);
        Assert.Equal("Failed", offline.Session.State);
        Assert.Contains((await client.GetFromJsonAsync<List<LogEntryDto>>($"/api/sessions/{offline.Session.Id}/log", Ct))!,
            l => l.Message.Contains("proxy repo-proxy is not connected", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_proxys_repository_connection_ends_with_its_last_repository_and_with_a_renewed_install()
    {
        var client = await SignedInClientAsync();
        await _factory!.Services.GetRequiredService<AgentSettingsStore>().SetServerUrlAsync("https://localhost/", Ct);
        var created = await Read<ProxyInstallDto>(client.PostAsJsonAsync("/api/proxies", new CreateProxyDto("renewed-proxy"), Ct));
        var enrolled = await Read<EnrollProxyResponseDto>(client.PostAsJsonAsync("/api/agent/proxies/enroll", new EnrollProxyRequestDto(created.Proxy.Id, created.InstallToken, "renewed-proxy"), Ct));
        var proxyId = created.Proxy.Id;
        var log = new ConcurrentQueue<string>();

        // The test server reports a refused handshake as InvalidOperationException; ClientWebSocket throws WebSocketException.
        async Task<System.Net.WebSockets.WebSocket> ConnectAsync(Uri uri, string key, CancellationToken ct)
        {
            try
            {
                return await ConnectAgentSocketAsync(uri, key, ct);
            }
            catch (InvalidOperationException ex)
            {
                throw new System.Net.WebSockets.WebSocketException(ex.Message, ex);
            }
        }

        await using var role = new ProxyRepositoryRole(
            new RepositoryHost(log: log.Enqueue),
            (session, lane, lanes, ct) => ConnectAsync(new Uri(_factory.Server.BaseAddress, ProxyAgentProtocol.RepositoryPath(proxyId, session, lane, lanes)), enrolled.AgentKey, ct),
            log.Enqueue) { MaxPause = TimeSpan.FromMilliseconds(300) };
        var agent = new ProxyAgentClient(
            new ProxyAgentSettings(_factory.Server.BaseAddress, proxyId, enrolled.AgentKey),
            new ProxyHostInfo("renewed-proxy.corp.example", null, null, ["10.26.16.94"], "0.3.0", null),
            new FileBlockDevices(), ConnectAsync, log.Enqueue, repositories: role);
        async Task<RepositoryDto> Repository(Guid id) => (await client.GetFromJsonAsync<List<RepositoryDto>>("/api/repositories", Ct))!.Single(r => r.Id == id);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = agent.RunAsync(stop.Token);
        await Until(async () => (await client.GetFromJsonAsync<List<ProxyDto>>("/api/proxies", Ct))!.Single(p => p.Id == proxyId).Online);
        var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories",
            new CreateRepositoryDto { Name = "Renewed", Path = Path.Combine(_root, "renewed-proxy"), HostProxyId = proxyId }, Ct));
        Assert.Equal("Online", (await Repository(repository.Id)).State);

        // Removing the proxy's last repository closes its repository connection; adding one opens it again.
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/repositories/{repository.Id}", Ct)).StatusCode);
        await Until(() => Task.FromResult(log.Any(l => l.Contains("Repositories: connection to the server closed.", StringComparison.Ordinal))));
        Assert.Null(_factory.Services.GetRequiredService<Backdafuckup.Server.Proxies.ProxyRepositoryChannels>().Caller(proxyId));
        repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories",
            new CreateRepositoryDto { Name = "Renewed", Path = Path.Combine(_root, "renewed-proxy"), HostProxyId = proxyId }, Ct));
        Assert.Equal("Online", (await Repository(repository.Id)).State);

        // The old key is void: the agent keeps running and retrying, but its repository connection is gone and stays gone.
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/proxies/{proxyId}/renew", null, Ct)).StatusCode);
        await Until(async () => (await Repository(repository.Id)).State == "Offline");
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);
        Assert.Equal("Offline", (await Repository(repository.Id)).State);

        await stop.CancelAsync();
        await running;
    }

    [Fact]
    public async Task Files_are_browsed_and_downloaded_from_a_restore_point_in_a_repository_on_a_proxy()
    {
        var client = await SignedInClientAsync();
        var proxy = await StartSourceProxyAsync(client, "flr-proxy");
        try
        {
            var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories",
                new CreateRepositoryDto { Name = "Files on a proxy", Path = Path.Combine(_root, "flr-on-proxy"), HostProxyId = proxy.Id }, Ct));
            var point = await BackUpImageAsync(client, "files-proxy", await File.ReadAllBytesAsync(Backdafuckup.Testing.FsFixtures.Image("ntfs-gpt"), Ct),
                configureJob: job => job with { RepositoryId = repository.Id });
            Assert.Equal(repository.Id, point.RepositoryId);

            // The chunks come from the proxy through its repository connection, as the file system parser asks for them.
            var mount = await Read<FileMountDto>(client.PostAsJsonAsync("/api/file-restore/mounts", new OpenFileMountRequestDto(point.Id), Ct));
            var volume = Assert.Single(mount.Volumes, v => v.Readable);
            Assert.Equal("NTFS", volume.FileSystem);
            var root = await client.GetFromJsonAsync<GuestEntryPageDto>($"/api/file-restore/mounts/{mount.Id}/entries?volume={Uri.EscapeDataString(volume.Id)}", Ct);
            Assert.Contains(root!.Entries, e => e.Name == "hidden.txt");
            var expected = Backdafuckup.Testing.FsFixtures.Manifest("ntfs-gpt.p1").Single(l => l[7] == "pattern-3m.bin")[1];
            var pattern = await client.GetByteArrayAsync($"/api/file-restore/mounts/{mount.Id}/file?volume={Uri.EscapeDataString(volume.Id)}&path=pattern-3m.bin", Ct);
            Assert.Equal(expected, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(pattern)));
            Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/file-restore/mounts/{mount.Id}", Ct)).StatusCode);
        }
        finally
        {
            await proxy.StopAsync();
        }
    }


    [Fact]
    public async Task An_xcpng_vm_runs_instantly_from_a_restore_point_in_a_repository_on_a_proxy()
    {
        var client = await SignedInClientAsync();
        var proxy = await StartSourceProxyAsync(client, "ir-proxy");
        try
        {
            var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories",
                new CreateRepositoryDto { Name = "IR on a proxy", Path = Path.Combine(_root, "ir-on-proxy"), HostProxyId = proxy.Id }, Ct));
            var image = System.Security.Cryptography.RandomNumberGenerator.GetBytes(6 << 20);
            image.AsSpan(2 << 20, 1 << 20).Clear();
            var point = await BackUpImageAsync(client, "app-irp", image, configureJob: job => job with { RepositoryId = repository.Id });
            var pool = (await client.GetFromJsonAsync<List<ConnectionDto>>("/api/connections", Ct))!.Single(c => c.Kind == "XenServer");
            var hostUuid = Backdafuckup.Xen.Xapi.XapiRecord.Str(_pool.Records("host").Single(), "uuid");
            var nfs = _factory!.Services.GetRequiredService<Backdafuckup.Server.InstantRecovery.NfsServerHost>();
            _pool.ScanNfsSr = (srUuid, config) => ScanExport(nfs, config["serverpath"], srUuid);

            // Served by this server's NFS export, its chunks read from the proxy's repository as the host reads the disk.
            var sessionId = (await Read<StartedDto>(client.PostAsJsonAsync("/api/instant-recoveries", new StartInstantRecoveryDto
            {
                ConnectionId = pool.Id, HostId = hostUuid, Vms = [new InstantRecoveryVmRequestDto(point.Id)],
            }, Ct))).SessionId;
            var recovery = await WaitForRecoveryAsync(sessionId, Backdafuckup.Server.Data.InstantRecoveryState.Running);
            var export = nfs.Exports.All.Single(e => e.Path == recovery.ExportPath);
            var vdi = _pool.Records("VDI").Single(d => Backdafuckup.Xen.Xapi.XapiRecord.Str(d, "name_label") == "app-irp disk 0 (instant recovery)");
            var file = await ReadFileAsync(export, recovery.DatastoreId!, $"{Backdafuckup.Xen.Xapi.XapiRecord.Str(vdi, "uuid")}.vhd");
            var vhd = await Backdafuckup.Lvhd.VhdChainReader.OpenAsync([new FileBytes(file)], Ct);
            var content = new byte[image.Length];
            await vhd.ReadAsync(0, content, Ct);
            Assert.Equal(image, content);

            (await client.PostAsync($"/api/instant-recoveries/{sessionId}/stop", null, Ct)).EnsureSuccessStatusCode();
            await WaitForRecoveryAsync(sessionId, Backdafuckup.Server.Data.InstantRecoveryState.Stopped);
        }
        finally
        {
            await proxy.StopAsync();
        }
    }

}
