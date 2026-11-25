using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using Backdafuckup.Contracts;
using Backdafuckup.DataMover;
using Backdafuckup.Nbd;
using Backdafuckup.Proxy;
using Backdafuckup.Server.Agents;
using Backdafuckup.Server.Data;
using Backdafuckup.Storage.Remote;
using Backdafuckup.Testing.Proxy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>
/// Data movers, stage 4 (spec 2026-11-24-1246): the proxy that holds the repository reads the source itself, the
/// hypervisor's NBD export or the disks on an array snapshot LUN open there, and backs the disks up there; when it cannot
/// read the source, the server reads it and says why.
/// </summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task An_xcpng_vm_is_read_over_nbd_by_the_proxy_that_holds_the_repository_and_backed_up_there()
    {
        var client = await SignedInClientAsync();
        var proxy = await StartSourceProxyAsync(client, "nbd-proxy");
        try
        {
            var (vm, disks) = _pool.AddVm("app-nbd", 8L << 20);
            _pool.WriteDisk(disks[0], 1L << 20, RandomNumberGenerator.GetBytes(2 << 20));
            var job = await XenJobIntoProxyAsync(client, proxy.Id, vm, "app-nbd");

            // Full: the endpoints are handed to the proxy, which connects and backs the disk up into the repository it holds.
            var full = await RunVsphereJobAsync(client, job);
            Assert.Contains(full.Log, l => l.Contains("the proxy that holds the repository connects to it itself", StringComparison.Ordinal));
            Assert.Contains(full.Log, l => l.Contains("backed up on proxy nbd-proxy, which reads it over NBD itself, into the repository it holds: its data does not pass this server", StringComparison.Ordinal));
            Assert.Contains(full.Log, l => l.Contains("via nbd-direct", StringComparison.Ordinal));
            Assert.Contains(proxy.Log, l => l.Contains("over NBD from 127.0.0.1:", StringComparison.Ordinal));
            await AssertXenPointMatchesAsync(client, job, disks[0]);

            // Incremental: only what changed, read by the proxy against the previous index it holds.
            _pool.WriteDisk(disks[0], 5L << 20, RandomNumberGenerator.GetBytes(64 << 10));
            var incremental = await RunVsphereJobAsync(client, job);
            Assert.Contains(incremental.Log, l => l.Contains("via nbd-direct", StringComparison.Ordinal));
            var latest = await AssertXenPointMatchesAsync(client, job, disks[0]);
            Assert.True(Assert.Single(latest.Disks).ReadBytes <= 1L << 20, $"read {Assert.Single(latest.Disks).ReadBytes} bytes");
            Assert.True((await Read<VerifyResultDto>(client.PostAsync($"/api/restore-points/{latest.Id}/verify?full=true", null, Ct))).Ok);
        }
        finally
        {
            await proxy.StopAsync();
        }
    }

    [Fact]
    public async Task A_proxy_that_reaches_no_nbd_endpoint_leaves_the_disk_to_the_server_and_says_why()
    {
        var client = await SignedInClientAsync();
        var tries = 0;
        var proxy = await StartSourceProxyAsync(client, "far-proxy", connectNbd: (options, _) =>
        {
            Interlocked.Increment(ref tries);
            return Task.FromException<NbdClient>(new NbdException($"cannot connect to {options.Host}:{options.Port}", new SocketException((int)SocketError.TimedOut)));
        });
        try
        {
            var (vm, disks) = _pool.AddVm("app-far", 4L << 20);
            _pool.WriteDisk(disks[0], 0, RandomNumberGenerator.GetBytes(1 << 20));
            var job = await XenJobIntoProxyAsync(client, proxy.Id, vm, "app-far");

            var run = await RunVsphereJobAsync(client, job);
            Assert.Contains(run.Log, l => l.StartsWith("Warning: ", StringComparison.Ordinal) &&
                                          l.Contains("proxy far-proxy cannot read it itself: None of the NBD endpoints the platform offers answers from this proxy", StringComparison.Ordinal) &&
                                          l.Contains("UTC it is not asked again for disks of this pool.", StringComparison.Ordinal));
            Assert.Contains(run.Log, l => l.Contains("no proxy reads it over NBD for proxy far-proxy: it is read by this server, and its data passes this server.", StringComparison.Ordinal));
            Assert.Contains(run.Log, l => l.Contains("NBD: connected to 127.0.0.1:", StringComparison.Ordinal));
            Assert.DoesNotContain(run.Log, l => l.Contains("via nbd-direct", StringComparison.Ordinal));
            await AssertXenPointMatchesAsync(client, job, disks[0]);

            // The next run does not ask the proxy again (each try costs the connect timeouts of every endpoint).
            var asked = Volatile.Read(ref tries);
            var next = await RunVsphereJobAsync(client, job);
            Assert.Contains(next.Log, l => l.Contains("proxy far-proxy could not reach the NBD exports at its last try", StringComparison.Ordinal));
            Assert.Equal(asked, Volatile.Read(ref tries));
            await AssertXenPointMatchesAsync(client, job, disks[0]);
        }
        finally
        {
            await proxy.StopAsync();
        }
    }

    [Fact]
    public async Task Another_proxy_reads_the_nbd_export_and_sends_the_disk_to_the_holder_that_cannot()
    {
        var client = await SignedInClientAsync();
        var holderTries = 0;
        var holder = await StartSourceProxyAsync(client, "repo-no-nbd", connectNbd: (options, _) =>
        {
            Interlocked.Increment(ref holderTries);
            return Task.FromException<NbdClient>(new NbdException($"cannot connect to {options.Host}:{options.Port}", new SocketException((int)SocketError.TimedOut)));
        }, addresses: ["127.0.0.1"]);
        var reader = await StartSourceProxyAsync(client, "nbd-reader");
        try
        {
            var (vm, disks) = _pool.AddVm("app-third", 8L << 20);
            _pool.WriteDisk(disks[0], 1L << 20, RandomNumberGenerator.GetBytes(2 << 20));
            var job = await XenJobIntoProxyAsync(client, holder.Id, vm, "app-third");

            // The holder cannot reach the pool's NBD; the other proxy reads it and writes into the holder's repository through its data port.
            var run = await RunVsphereJobAsync(client, job);
            Assert.Contains(run.Log, l => l.StartsWith("Warning: ", StringComparison.Ordinal) && l.Contains("proxy repo-no-nbd cannot read it itself", StringComparison.Ordinal));
            Assert.Contains(run.Log, l => l.Contains(
                "backed up on proxy nbd-reader, which reads it over NBD and sends it to proxy repo-no-nbd directly, into the repository held there: its data does not pass this server", StringComparison.Ordinal));
            Assert.Contains(run.Log, l => l.Contains("via nbd-direct", StringComparison.Ordinal));
            Assert.Contains(reader.Log, l => l.Contains("over NBD from 127.0.0.1:", StringComparison.Ordinal));
            Assert.Contains(holder.Log, l => l.Contains("Proxy to proxy: a connection writes into restore point", StringComparison.Ordinal));
            await AssertXenPointMatchesAsync(client, job, disks[0]);

            // The next run goes to the reading proxy at once; the holder is not asked again.
            var tried = Volatile.Read(ref holderTries);
            _pool.WriteDisk(disks[0], 5L << 20, RandomNumberGenerator.GetBytes(64 << 10));
            var next = await RunVsphereJobAsync(client, job);
            Assert.Contains(next.Log, l => l.Contains("proxy repo-no-nbd could not reach the NBD exports at its last try", StringComparison.Ordinal));
            Assert.Contains(next.Log, l => l.Contains("backed up on proxy nbd-reader, which reads it over NBD and sends it to proxy repo-no-nbd directly", StringComparison.Ordinal));
            Assert.Equal(tried, Volatile.Read(ref holderTries));
            await AssertXenPointMatchesAsync(client, job, disks[0]);
        }
        finally
        {
            await reader.StopAsync();
            await holder.StopAsync();
        }
    }

    [Fact]
    public async Task A_proxy_left_out_of_automatic_selection_reads_only_for_jobs_that_name_it()
    {
        var client = await SignedInClientAsync();
        var holder = await StartSourceProxyAsync(client, "repo-no-nbd2", connectNbd: (options, _) =>
            Task.FromException<NbdClient>(new NbdException($"cannot connect to {options.Host}:{options.Port}", new SocketException((int)SocketError.TimedOut))), addresses: ["127.0.0.1"]);
        var reader = await StartSourceProxyAsync(client, "production-proxy");
        try
        {
            var excluded = await Read<ProxyDto>(client.PutAsJsonAsync($"/api/proxies/{reader.Id}/automatic", new SetProxyAutomaticDto(true), Ct));
            Assert.True(excluded.ExcludeFromAutomatic);
            var (vm, disks) = _pool.AddVm("app-named", 8L << 20);
            _pool.WriteDisk(disks[0], 1L << 20, RandomNumberGenerator.GetBytes(2 << 20));
            var job = await XenJobIntoProxyAsync(client, holder.Id, vm, "app-named");

            // Automatic: the holder cannot reach NBD, and the only other proxy is left out, so the disk goes through this server.
            var run = await RunVsphereJobAsync(client, job);
            Assert.DoesNotContain(run.Log, l => l.Contains("production-proxy", StringComparison.Ordinal));
            Assert.DoesNotContain(reader.Log, l => l.Contains("over NBD from", StringComparison.Ordinal));
            await AssertXenPointMatchesAsync(client, job, disks[0]);

            // A job that names it uses it.
            var saved = (await client.GetFromJsonAsync<System.Text.Json.Nodes.JsonObject>($"/api/jobs/{job}", Ct))!;
            saved["proxyIds"] = new System.Text.Json.Nodes.JsonArray(holder.Id.ToString(), reader.Id.ToString());
            (await client.PutAsJsonAsync($"/api/jobs/{job}", saved, Ct)).EnsureSuccessStatusCode();
            _pool.WriteDisk(disks[0], 5L << 20, RandomNumberGenerator.GetBytes(64 << 10));
            var named = await RunVsphereJobAsync(client, job);
            Assert.Contains(named.Log, l => l.Contains("backed up on proxy production-proxy, which reads it over NBD and sends it to proxy repo-no-nbd2 directly", StringComparison.Ordinal));
            await AssertXenPointMatchesAsync(client, job, disks[0]);

            // Back on: automatic selection may pick it again.
            Assert.False((await Read<ProxyDto>(client.PutAsJsonAsync($"/api/proxies/{reader.Id}/automatic", new SetProxyAutomaticDto(false), Ct))).ExcludeFromAutomatic);
        }
        finally
        {
            await reader.StopAsync();
            await holder.StopAsync();
        }
    }

    [Fact]
    public async Task A_vm_on_a_lun_sr_is_read_from_the_array_snapshot_by_the_proxy_that_holds_the_repository()
    {
        var client = await SignedInClientAsync();
        var array = Alletra;
        array.AddVolume("xcp-sr1", SrWwn, 256);
        array.AddHost("proxy01", ProxyIqn);
        array.AddIscsiPort("0:2:1", "10.26.101.10", "iqn.2000-05.com.3pardata:20210002ac000001");
        var (srRef, srUuid) = _pool.AddLunSr("LUN SR", "3" + SrWwn.ToLowerInvariant());
        var (vmUuid, disks) = _pool.AddVm("app-san", 16L << 20);
        _pool.MoveVdi(disks[0], srRef);
        _pool.WriteDisk(disks[0], 2L << 20, RandomNumberGenerator.GetBytes(3 << 20));
        byte[]? captured = null;
        SanProxies.LunBuilder = LvhdLunBuilder(srRef, srUuid, data => captured = data);

        // The SAN proxy holds the repository: the LUNs it has open are read there, by its agent.
        var proxy = await StartSourceProxyAsync(client, "proxy01", devices: handle => SanProxies.Open.GetValueOrDefault(handle));
        SanProxies.ProxyId = proxy.Id;
        SanProxies.Capabilities.Add(ProxyAgentProtocol.CapabilityDirectSources);
        try
        {
            var connection = await PoolConnectionAsync(client);
            var system = await Read<StorageSystemDto>(client.PostAsJsonAsync("/api/storage-systems", new CreateStorageSystemDto
            {
                Name = "Alletra", Address = "array01.corp.example", UserName = array.User, Password = array.Password,
            }, Ct));
            var volume = (await client.GetFromJsonAsync<List<StorageVolumeDto>>($"/api/storage-systems/{system.Id}/volumes", Ct))!.Single(v => v.VolumeName == "xcp-sr1");
            await client.PutAsJsonAsync($"/api/storage-systems/{system.Id}/volumes/{volume.Id}", new SetStorageVolumeDto(true), Ct);
            await using (var db = await _factory!.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(Ct))
            {
                // No verify mode (it compares samples here, with the VM snapshot): what the server reads of the LUN is its metadata.
                var entity = await db.StorageSystems.SingleAsync(s => s.Id == system.Id, Ct);
                entity.Options = new StorageSystemOptions { ExperimentalReaders = true, BatchWindowSeconds = 0, ProbationRuns = 0, MinSecondsAfterVmSnapshot = 0 };
                await db.SaveChangesAsync(Ct);
            }

            var job = await XenJobIntoProxyAsync(client, proxy.Id, vmUuid, "app-san", fromStorageSnapshots: true, connectionId: connection);

            // Full: read and stored on the proxy; the server reads the LUN's metadata only (to find the disk and check it).
            var full = await RunVsphereJobAsync(client, job);
            Assert.Contains(full.Log, l => l.Contains("backed up on proxy proxy01, which reads it from the array snapshot LUN itself, into the repository it holds", StringComparison.Ordinal));
            Assert.Contains(full.Log, l => l.Contains("via array-lvhd-direct", StringComparison.Ordinal));
            Assert.Contains(proxy.Log, l => l.Contains("from its VHD chain on array snapshot bdfu-", StringComparison.Ordinal));
            var serverRead = SanProxies.ServerReadBytes;
            Assert.True(serverRead < 256 << 10, $"the server read {serverRead} bytes of the LUN"); // 8 KB measured: LVM metadata, VHD footers, headers, block tables
            await AssertArrayPointMatchesAsync(client, job, captured!);

            // Incremental: the changed blocks, and the unchanged regions checked on the proxy against the previous restore point.
            _pool.WriteDisk(disks[0], 9L << 20, Enumerable.Repeat((byte)0x5a, 64 << 10).ToArray());
            var incremental = await RunVsphereJobAsync(client, job);
            Assert.Contains(incremental.Log, l => l.Contains("via array-lvhd-direct", StringComparison.Ordinal));
            Assert.Contains(incremental.Log, l => l.Contains("unchanged region(s) read from the array snapshot match the previous restore point", StringComparison.Ordinal));
            Assert.True(SanProxies.ServerReadBytes - serverRead < 256 << 10, $"the server read {SanProxies.ServerReadBytes - serverRead} bytes of the LUN");
            var latest = await AssertArrayPointMatchesAsync(client, job, captured!);
            Assert.True((await Read<VerifyResultDto>(client.PostAsync($"/api/restore-points/{latest.Id}/verify?full=true", null, Ct))).Ok);
            Assert.Empty(array.Vluns);
        }
        finally
        {
            await proxy.StopAsync();
        }
    }

    [Fact]
    public async Task The_repositorys_proxy_is_named_when_another_proxy_reads_the_array_snapshot()
    {
        var client = await SignedInClientAsync();
        var array = Alletra;
        array.AddVolume("xcp-sr1", SrWwn, 256);
        array.AddHost("proxy01", ProxyIqn);
        array.AddIscsiPort("0:2:1", "10.26.101.10", "iqn.2000-05.com.3pardata:20210002ac000001");
        var (srRef, srUuid) = _pool.AddLunSr("LUN SR", "3" + SrWwn.ToLowerInvariant());
        var (vmUuid, disks) = _pool.AddVm("app-elsewhere", 8L << 20);
        _pool.MoveVdi(disks[0], srRef);
        _pool.WriteDisk(disks[0], 0, RandomNumberGenerator.GetBytes(1 << 20));
        byte[]? captured = null;
        SanProxies.LunBuilder = LvhdLunBuilder(srRef, srUuid, data => captured = data);

        // The repository is on another proxy, one without SAN access: the SAN proxy reads, the data passes the server.
        var proxy = await StartSourceProxyAsync(client, "repo-only");
        SanProxies.Others.Add(new Core.Proxies.ProxyInfo(proxy.Id, "repo-only", "repo-only", null, null,
            [ProxyAgentProtocol.CapabilityRepository, ProxyAgentProtocol.CapabilityDirectSources], SanRefusal: "open-iscsi is not installed"));
        try
        {
            var connection = await PoolConnectionAsync(client);
            var system = await Read<StorageSystemDto>(client.PostAsJsonAsync("/api/storage-systems", new CreateStorageSystemDto
            {
                Name = "Alletra", Address = "array01.corp.example", UserName = array.User, Password = array.Password,
            }, Ct));
            var volume = (await client.GetFromJsonAsync<List<StorageVolumeDto>>($"/api/storage-systems/{system.Id}/volumes", Ct))!.Single(v => v.VolumeName == "xcp-sr1");
            await client.PutAsJsonAsync($"/api/storage-systems/{system.Id}/volumes/{volume.Id}", new SetStorageVolumeDto(true), Ct);
            await client.PutAsJsonAsync($"/api/storage-systems/{system.Id}/options", system.Options with { ExperimentalReaders = true, BatchWindowSeconds = 0 }, Ct);
            var job = await XenJobIntoProxyAsync(client, proxy.Id, vmUuid, "app-elsewhere", fromStorageSnapshots: true, connectionId: connection);

            var run = await RunVsphereJobAsync(client, job);
            Assert.Contains(run.Log, l => l.Contains("Proxy repo-only, which holds the repository, does not read from", StringComparison.Ordinal) &&
                                          l.Contains("(open-iscsi is not installed): proxy proxy01 does, and the data passes this server.", StringComparison.Ordinal));
            Assert.Contains(run.Log, l => l.Contains("via array-lvhd:", StringComparison.Ordinal));
            await AssertArrayPointMatchesAsync(client, job, captured!);
        }
        finally
        {
            await proxy.StopAsync();
        }
    }

    /// <summary>The fake pool as a connection (before a storage system, whose volumes are matched with its SRs).</summary>
    private async Task<Guid> PoolConnectionAsync(HttpClient client) =>
        (await Read<ConnectionDto>(client.PostAsJsonAsync("/api/connections", new CreateConnectionDto { DisplayName = "Lab pool", Address = "xcp1", UserName = "root", Password = "secret" }, Ct))).Id;

    /// <summary>A job of one XCP-ng VM of the fake pool into a repository on the proxy.</summary>
    private async Task<Guid> XenJobIntoProxyAsync(HttpClient client, Guid proxyId, string vmUuid, string vmName, bool fromStorageSnapshots = false, Guid? connectionId = null)
    {
        var connection = connectionId ?? await PoolConnectionAsync(client);
        var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories",
            new CreateRepositoryDto { Name = $"On the proxy ({vmName})", Path = Path.Combine(_root, $"on-proxy-{vmName}"), HostProxyId = proxyId }, Ct));
        return (await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
        {
            Name = $"Direct {vmName}", ConnectionId = connection, RepositoryId = repository.Id, RetentionPoints = 7, RetryCount = 0,
            Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"), Objects = [new JobObjectDto(vmUuid, vmName)], FromStorageSnapshots = fromStorageSnapshots,
        }, Ct))).Id;
    }

    /// <summary>The job's newest restore point holds the pool disk's content now.</summary>
    private async Task<RestorePointDto> AssertXenPointMatchesAsync(HttpClient client, Guid jobId, string vdiUuid)
    {
        var point = (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={jobId}", Ct))!.OrderByDescending(p => p.CreatedUtc).First();
        var repository = await _factory!.Services.GetRequiredService<Backdafuckup.Server.Engine.RepositoryManager>().GetAsync(point.RepositoryId, Ct);
        await using var reader = await repository.OpenRestorePointAsync(point.Id, Ct);
        var image = await RestorePointDiskImage.OpenAsync(reader, Assert.Single(reader.Manifest.Disks).Key, Ct);
        var content = new byte[image.Capacity];
        await image.ReadAsync(0, content, Ct);
        Assert.True(content.AsSpan().SequenceEqual(_pool.DiskContent(vdiUuid)), $"the disk of restore point {point.Id} differs");
        return point;
    }

    /// <summary>The job's newest restore point holds what the array snapshot's chain read as.</summary>
    private async Task<RestorePointDto> AssertArrayPointMatchesAsync(HttpClient client, Guid jobId, byte[] expected)
    {
        var point = (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={jobId}", Ct))!.OrderByDescending(p => p.CreatedUtc).First();
        var repository = await _factory!.Services.GetRequiredService<Backdafuckup.Server.Engine.RepositoryManager>().GetAsync(point.RepositoryId, Ct);
        await using var reader = await repository.OpenRestorePointAsync(point.Id, Ct);
        Assert.Equal("lvhd", reader.Manifest.ArraySnapshot!.Method);
        var image = await RestorePointDiskImage.OpenAsync(reader, Assert.Single(reader.Manifest.Disks).Key, Ct);
        var content = new byte[image.Capacity];
        await image.ReadAsync(0, content, Ct);
        Assert.True(content.AsSpan().SequenceEqual(expected), $"the disk of restore point {point.Id} differs from the array snapshot");
        return point;
    }

    /// <summary>A proxy whose agent runs in this process with its repository role, backing up what it reads itself.</summary>
    private sealed record SourceProxy(Guid Id, Func<Task> StopAsync, ConcurrentQueue<string> Log);

    private async Task<SourceProxy> StartSourceProxyAsync(
        HttpClient client, string name, Func<string, IOpenDevice?>? devices = null, Func<NbdConnectOptions, CancellationToken, Task<NbdClient>>? connectNbd = null,
        IReadOnlyList<string>? addresses = null)
    {
        await _factory!.Services.GetRequiredService<AgentSettingsStore>().SetServerUrlAsync("https://localhost/", Ct);
        var created = await Read<ProxyInstallDto>(client.PostAsJsonAsync("/api/proxies", new CreateProxyDto(name), Ct));
        var key = (await Read<EnrollProxyResponseDto>(client.PostAsJsonAsync("/api/agent/proxies/enroll", new EnrollProxyRequestDto(created.Proxy.Id, created.InstallToken, name), Ct))).AgentKey;
        var id = created.Proxy.Id;
        var log = new ConcurrentQueue<string>();
        ProxyAgentClient? agent = null;
        var role = new ProxyRepositoryRole(
            new RepositoryHost(
                log: log.Enqueue, direct: new ProxyDirectDiskBackup(handle => devices?.Invoke(handle) ?? agent?.Device(handle), log.Enqueue, connectNbd: connectNbd),
                connectData: ProxyDataPort.ConnectAsync),
            (session, lane, lanes, ct) => ConnectAgentSocketAsync(new Uri(_factory.Server.BaseAddress, ProxyAgentProtocol.RepositoryPath(id, session, lane, lanes)), key, ct),
            log.Enqueue,
            host => Task.FromResult(ProxyDataPort.Open(host, log.Enqueue, 0, System.Net.IPAddress.Loopback))) { MaxPause = TimeSpan.FromMilliseconds(300) };
        agent = new ProxyAgentClient(
            new ProxyAgentSettings(_factory.Server.BaseAddress, id, key), new ProxyHostInfo($"{name}.corp.example", null, null, addresses ?? ["10.26.16.95"], "test", null),
            new FileBlockDevices(), ConnectAgentSocketAsync, log.Enqueue, repositories: role);
        var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = agent.RunAsync(stop.Token);
        var online = await WaitAsync(async () => (await client.GetFromJsonAsync<List<ProxyDto>>("/api/proxies", Ct))!.SingleOrDefault(p => p.Id == id && p.Online));
        Assert.Contains(ProxyAgentProtocol.CapabilityDirectSources, online.Capabilities);
        return new SourceProxy(id, async () =>
        {
            await stop.CancelAsync();
            await running;
            await role.DisposeAsync();
            stop.Dispose();
        }, log);
    }
}
