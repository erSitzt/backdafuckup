using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using Backdafuckup.Contracts;
using Backdafuckup.Proxy;
using Backdafuckup.Server.Agents;
using Backdafuckup.Server.Engine;
using Backdafuckup.Storage;
using Backdafuckup.Storage.Remote;
using Backdafuckup.Storage.S3;
using Backdafuckup.Testing.ObjectStores;
using Backdafuckup.Testing.Proxy;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>
/// Repositories on object storage with S3 Object Lock (spec 2026-12-09-2316, P6), against a real S3 service: the
/// bucket test says whether a bucket can keep restore points immutable, compliance has to be confirmed, a restore point
/// cannot be deleted before its time, and one deleted outside this server raises the alarm and stays in the catalog.
/// </summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public async Task An_s3_repository_with_object_lock_keeps_restore_points_immutable_and_raises_the_alarm_when_one_is_deleted_outside()
    {
        var client = await SignedInClientAsync();
        await using var s3 = await S3TestServer.StartRustFsAsync(Ct);
        await s3.CreateBucketAsync("bdfu-plain", Ct);
        await s3.CreateBucketAsync("bdfu-lock", Ct, objectLock: true);
        ObjectStoreRequestDto Request(string bucket) => new()
        {
            Endpoint = s3.Endpoint.ToString(), Bucket = bucket, Prefix = "immutable", AccessKey = S3TestServer.AccessKey, SecretKey = S3TestServer.SecretKey,
            TrustMode = "Pinned", PinnedSpkiSha256 = [s3.SpkiSha256], ObjectLockMode = "Compliance", ImmutableDays = 1, ConfirmCompliance = true,
        };

        // A bucket without Object Lock: the test says so, and a repository with it is refused there.
        var plain = await Read<ObjectStoreProbeDto>(client.PostAsJsonAsync("/api/repositories/object-store/probe", Request("bdfu-plain") with { ConfirmCompliance = false }, Ct));
        Assert.Equal(("Empty", false), (plain.State, plain.ObjectLockEnabled));
        Assert.Contains("no S3 Object Lock", plain.ObjectLockProblem, StringComparison.Ordinal);
        var refused = await client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Not lockable", Path = "", ObjectStore = Request("bdfu-plain") }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("no S3 Object Lock", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        // A bucket with it: fine (tested before compliance is confirmed); compliance is added only when confirmed.
        var locked = await Read<ObjectStoreProbeDto>(client.PostAsJsonAsync("/api/repositories/object-store/probe", Request("bdfu-lock") with { ConfirmCompliance = false }, Ct));
        Assert.Equal(("Empty", true, true, (string?)null, (string?)null), (locked.State, locked.ObjectLockEnabled, locked.VersioningEnabled, locked.DefaultRetention, locked.ObjectLockProblem));
        var unconfirmed = await client.PostAsJsonAsync(
            "/api/repositories", new CreateRepositoryDto { Name = "Unconfirmed", Path = "", ObjectStore = Request("bdfu-lock") with { ConfirmCompliance = false } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, unconfirmed.StatusCode);
        Assert.Contains(nameof(ObjectStoreRequestDto.ConfirmCompliance), await unconfirmed.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        var created = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Immutable S3", Path = "", ObjectStore = Request("bdfu-lock") }, Ct));
        Assert.Equal((3, "compliance", 1), (created.Format, created.ObjectStore!.ObjectLockMode, created.ObjectStore.ImmutableDays));

        var before = DateTimeOffset.UtcNow;
        var image = System.Security.Cryptography.RandomNumberGenerator.GetBytes(2 << 20);
        var point = await BackUpImageAsync(client, "immutable-vm", image, configureJob: j => j with { Name = "Into immutable S3", RepositoryId = created.Id, RetentionPoints = 1 });
        var stored = (await client.GetFromJsonAsync<RestorePointDto>($"/api/restore-points/{point.Id}", Ct))!;
        Assert.InRange(stored.ImmutableUntilUtc!.Value, before.AddDays(1), DateTimeOffset.UtcNow.AddDays(1).AddMinutes(1));

        // Not deletable before its time, here or with the repository's keys at the bucket.
        var early = await client.DeleteAsync($"/api/restore-points/{point.Id}", Ct);
        Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
        Assert.Contains("immutable until", await early.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        // Retention keeps one point: the next run postpones the immutable one and says so.
        var again = await Read<StartedDto>(client.PostAsJsonAsync($"/api/jobs/{point.JobId}/run", new RunJobDto(), Ct));
        Assert.Equal("Succeeded", (await WaitForSessionAsync(client, again.SessionId)).Session.State);
        var lines = (await client.GetFromJsonAsync<List<LogEntryDto>>($"/api/sessions/{again.SessionId}/log", Ct))!.Select(l => l.Message).ToList();
        Assert.Contains(lines, l => l.StartsWith("Retention: restore point of immutable-vm", StringComparison.Ordinal) && l.Contains("is immutable until", StringComparison.Ordinal));
        Assert.Equal(2, (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={point.JobId}", Ct))!.Count);

        await using var outside = new S3ObjectStore(s3.Settings("bdfu-lock", "immutable"));
        ObjectInfo? manifest = null;
        await foreach (var o in outside.ListAsync("restore-points/", Ct).Where(o => o.Key.EndsWith("/manifest.json", StringComparison.Ordinal)))
        {
            if (System.Text.Encoding.UTF8.GetString((await outside.TryGetAsync(o.Key, Ct))!).Contains(point.Id.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                manifest = o;
            }
        }

        Assert.NotNull(manifest);
        var version = (await outside.HeadVersionAsync(manifest.Key, null, Ct))!;
        Assert.Equal(ObjectLockMode.Compliance, version.Retention!.Mode);
        await Assert.ThrowsAsync<ObjectLockedException>(() => outside.DeleteVersionAsync(manifest.Key, version.VersionId, Ct));

        // A plain delete there hides it (a delete marker): when the repository opens next, the alarm says so, the
        // restore point stays in the catalog, and its locked version is still there.
        var beforeTheAttack = DateTimeOffset.UtcNow;
        await Task.Delay(1500, Ct);
        await outside.DeleteAsync(manifest.Key, Ct);
        var manager = _factory!.Services.GetRequiredService<RepositoryManager>();
        await manager.CloseAsync(created.Id);
        await manager.GetAsync(created.Id, Ct);
        var listed = Assert.Single((await client.GetFromJsonAsync<List<RepositoryDto>>("/api/repositories", Ct))!, r => r.Id == created.Id);
        Assert.Contains("1 restore point(s) the catalog knows are gone", listed.LastError, StringComparison.Ordinal);
        Assert.Contains("Roll back", listed.LastError, StringComparison.Ordinal);
        Assert.Equal("Available", (await client.GetFromJsonAsync<RestorePointDto>($"/api/restore-points/{point.Id}", Ct))!.State);
        Assert.NotNull(await outside.TryGetVersionAsync(manifest.Key, version.VersionId, Ct));

        // Its repo.json deleted there too: the test says the repository looks attacked, its access keys can still be
        // changed (the first thing to do), and the next open names the attack on its row.
        await outside.DeleteAsync(LocalDirectoryRepository.DescriptorFileName, Ct);
        var attacked = await Read<ObjectStoreProbeDto>(client.PostAsJsonAsync("/api/repositories/object-store/probe", Request("bdfu-lock"), Ct));
        Assert.Equal("Attacked", attacked.State);
        Assert.Contains("whose repo.json was deleted at", attacked.Message, StringComparison.Ordinal);
        var rekeyed = await client.PutAsJsonAsync($"/api/repositories/{created.Id}/object-store", Request("bdfu-lock") with { ObjectLockMode = null }, Ct);
        Assert.True(rekeyed.IsSuccessStatusCode, await rekeyed.Content.ReadAsStringAsync(Ct));
        Assert.IsType<RepositoryTamperedException>((await Assert.ThrowsAsync<RepositoryUnavailableException>(() => manager.GetAsync(created.Id, Ct))).InnerException);
        listed = Assert.Single((await client.GetFromJsonAsync<List<RepositoryDto>>("/api/repositories", Ct))!, r => r.Id == created.Id);
        Assert.Contains("repo.json of", listed.LastError, StringComparison.Ordinal);
        Assert.Contains("looks attacked", listed.LastError, StringComparison.Ordinal);

        // Rolled back to before the deletion: the preview says what comes back, the rollback brings it, the alarm is gone.
        var future = await client.PostAsJsonAsync($"/api/repositories/{created.Id}/object-store/rollback", new ObjectStoreRollbackRequestDto(DateTimeOffset.UtcNow.AddHours(1), Preview: true), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, future.StatusCode);
        var preview = await Read<ObjectStoreRollbackDto>(client.PostAsJsonAsync($"/api/repositories/{created.Id}/object-store/rollback", new ObjectStoreRollbackRequestDto(beforeTheAttack, Preview: true), Ct));
        Assert.Equal((true, 1, 2), (preview.Preview, preview.RestorePoints, preview.VersionsRemoved));
        Assert.Null(await outside.HeadAsync(manifest.Key, Ct));
        var rolled = await Read<ObjectStoreRollbackDto>(client.PostAsJsonAsync($"/api/repositories/{created.Id}/object-store/rollback", new ObjectStoreRollbackRequestDto(beforeTheAttack, Preview: false), Ct));
        Assert.Equal((false, 1), (rolled.Preview, rolled.RestorePoints));
        Assert.NotNull(await outside.HeadAsync(manifest.Key, Ct));
        Assert.Null(manager.TryGetOpen(created.Id));
        Assert.Equal(image, await ReadDiskAsync(point.Id));
        listed = Assert.Single((await client.GetFromJsonAsync<List<RepositoryDto>>("/api/repositories", Ct))!, r => r.Id == created.Id);
        Assert.DoesNotContain("are gone", listed.LastError ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("looks attacked", listed.LastError ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task An_s3_repository_with_object_lock_on_a_proxy_needs_an_agent_that_keeps_the_lock_on_create_and_open()
    {
        var client = await SignedInClientAsync();
        await using var s3 = await S3TestServer.StartRustFsAsync(Ct);
        await s3.CreateBucketAsync("bdfu-lock-proxy", Ct, objectLock: true);
        await _factory!.Services.GetRequiredService<AgentSettingsStore>().SetServerUrlAsync("https://localhost/", Ct);
        var created = await Read<ProxyInstallDto>(client.PostAsJsonAsync("/api/proxies", new CreateProxyDto("lock-proxy"), Ct));
        var enrolled = await Read<EnrollProxyResponseDto>(client.PostAsJsonAsync("/api/agent/proxies/enroll", new EnrollProxyRequestDto(created.Proxy.Id, created.InstallToken, "lock-proxy"), Ct));
        var proxyId = created.Proxy.Id;
        var log = new ConcurrentQueue<string>();
        var request = new ObjectStoreRequestDto
        {
            Endpoint = s3.Endpoint.ToString(), Bucket = "bdfu-lock-proxy", Prefix = "dmz", AccessKey = S3TestServer.AccessKey, SecretKey = S3TestServer.SecretKey,
            TrustMode = "Pinned", PinnedSpkiSha256 = [s3.SpkiSha256], ObjectLockMode = "Governance", ImmutableDays = 2,
        };

        // The proxy's agent in this process, with S3: a current one, or one from before S3 Object Lock.
        async Task<(ProxyRepositoryRole Role, CancellationTokenSource Stop, Task Running)> StartAsync(bool old)
        {
            async Task<WebSocket> ConnectAsync(Uri uri, string agentKey, CancellationToken ct)
            {
                var socket = await ConnectAgentSocketAsync(uri, agentKey, ct);
                return old ? new WithoutCapability(socket, ProxyAgentProtocol.CapabilityRepositoryObjectLock) : socket;
            }

            var role = new ProxyRepositoryRole(
                new RepositoryHost(log: log.Enqueue, objectStores: S3ObjectStore.FromArgs, objectStoreCache: Path.Combine(_root, "lock-proxy-object-stores")),
                (session, lane, lanes, ct) => ConnectAsync(new Uri(_factory.Server.BaseAddress, ProxyAgentProtocol.RepositoryPath(proxyId, session, lane, lanes)), enrolled.AgentKey, ct),
                log.Enqueue) { MaxPause = TimeSpan.FromMilliseconds(300) };
            var agent = new ProxyAgentClient(
                new ProxyAgentSettings(_factory.Server.BaseAddress, proxyId, enrolled.AgentKey),
                new ProxyHostInfo("lock-proxy.corp.example", null, null, ["10.0.0.96"], "0.3.0", null),
                new FileBlockDevices(), ConnectAsync, log.Enqueue, repositories: role);
            var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var running = agent.RunAsync(stop.Token);
            await Until(async () => (await client.GetFromJsonAsync<List<ProxyDto>>("/api/proxies", Ct))!.Single(p => p.Id == proxyId) is { Online: true } proxy
                && proxy.Capabilities.Contains(ProxyAgentProtocol.CapabilityRepositoryObjectStore)
                && proxy.Capabilities.Contains(ProxyAgentProtocol.CapabilityRepositoryObjectLock) != old);
            return (role, stop, running);
        }

        static async Task StopAsync((ProxyRepositoryRole Role, CancellationTokenSource Stop, Task Running) agent)
        {
            await agent.Stop.CancelAsync();
            await agent.Running;
            await agent.Role.DisposeAsync();
            agent.Stop.Dispose();
        }

        // An agent that would write it unlocked is refused before anything is written.
        var old = await StartAsync(old: true);
        var refused = await client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Locked on the proxy", Path = "", HostProxyId = proxyId, ObjectStore = request }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("cannot hold repositories with S3 Object Lock yet", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        await using (var bucket = new S3ObjectStore(s3.Settings("bdfu-lock-proxy", "dmz")))
        {
            Assert.Empty(await bucket.ListVersionsAsync(string.Empty, Ct).ToListAsync(Ct));
        }

        await StopAsync(old);

        // A current agent creates it and locks what it writes; governance needs no confirmation.
        var current = await StartAsync(old: false);
        var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Locked on the proxy", Path = "", HostProxyId = proxyId, ObjectStore = request }, Ct));
        Assert.Equal((3, "governance", 2), (repository.Format, repository.ObjectStore!.ObjectLockMode, repository.ObjectStore.ImmutableDays));
        var image = System.Security.Cryptography.RandomNumberGenerator.GetBytes(1 << 20);
        var point = await BackUpImageAsync(client, "lock-proxy-vm", image, configureJob: j => j with { Name = "Into the proxy's lock", RepositoryId = repository.Id });
        var stored = (await client.GetFromJsonAsync<RestorePointDto>($"/api/restore-points/{point.Id}", Ct))!;
        Assert.InRange(stored.ImmutableUntilUtc!.Value, DateTimeOffset.UtcNow.AddDays(2).AddMinutes(-10), DateTimeOffset.UtcNow.AddDays(2).AddMinutes(1));
        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync($"/api/restore-points/{point.Id}", Ct)).StatusCode);

        // Deleted outside, rolled back by the proxy (which reaches the bucket): the restore point reads again through it.
        var beforeTheAttack = DateTimeOffset.UtcNow;
        await Task.Delay(1500, Ct);
        await using (var outside = new S3ObjectStore(s3.Settings("bdfu-lock-proxy", "dmz")))
        {
            foreach (var manifest in await outside.ListAsync("restore-points/", Ct).Where(o => o.Key.EndsWith("/manifest.json", StringComparison.Ordinal)).ToListAsync(Ct))
            {
                await outside.DeleteAsync(manifest.Key, Ct);
            }

            await outside.DeleteAsync(LocalDirectoryRepository.DescriptorFileName, Ct);
        }

        // Its access keys can be changed there all the same: the proxy finds it attacked, the row says so.
        var rekeyed = await client.PutAsJsonAsync($"/api/repositories/{repository.Id}/object-store", request with { ObjectLockMode = null }, Ct);
        Assert.True(rekeyed.IsSuccessStatusCode, await rekeyed.Content.ReadAsStringAsync(Ct));
        var row = Assert.Single((await client.GetFromJsonAsync<List<RepositoryDto>>("/api/repositories", Ct))!, r => r.Id == repository.Id);
        Assert.Contains("looks attacked", row.LastError, StringComparison.Ordinal);

        var rolled = await Read<ObjectStoreRollbackDto>(client.PostAsJsonAsync($"/api/repositories/{repository.Id}/object-store/rollback", new ObjectStoreRollbackRequestDto(beforeTheAttack, Preview: false), Ct));
        Assert.Equal((1, 2), (rolled.RestorePoints, rolled.VersionsRemoved));
        Assert.Contains(log, l => l.Contains("Rolled back to", StringComparison.Ordinal));
        Assert.Equal(image, await ReadDiskAsync(point.Id));
        await StopAsync(current);

        // Opened again through an agent from before S3 Object Lock: refused with the reason.
        old = await StartAsync(old: true);
        var manager = _factory.Services.GetRequiredService<RepositoryManager>();
        await manager.CloseAsync(repository.Id);
        var unavailable = await Assert.ThrowsAsync<RepositoryUnavailableException>(() => manager.GetAsync(repository.Id, Ct));
        Assert.Contains("kept with S3 Object Lock", unavailable.Message, StringComparison.Ordinal);
        await StopAsync(old);
    }
}
