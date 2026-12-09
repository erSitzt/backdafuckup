using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using Backdafuckup.Contracts;
using Backdafuckup.Core.Repository;
using Backdafuckup.Proxy;
using Backdafuckup.Server.Agents;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;
using Backdafuckup.Storage;
using Backdafuckup.Storage.Crypto;
using Backdafuckup.Storage.Remote;
using Backdafuckup.Storage.S3;
using Backdafuckup.Tape.Crypto;
using Backdafuckup.Testing.ObjectStores;
using Backdafuckup.Testing.Proxy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>Encrypted repositories with keys of the shared key list (spec 2026-12-09-2316, P3).</summary>
public sealed partial class ApiIntegrationTests
{
    private const string RepositoryPassphrase = "correct horse battery staple";

    [Fact]
    public async Task An_encrypted_repository_backs_up_and_restores_and_its_key_stays_while_it_is_used()
    {
        var client = await SignedInClientAsync();
        var key = await Read<TapeKeyDto>(client.PostAsJsonAsync("/api/keys", new CreateTapeKeyDto("Repositories", RepositoryPassphrase), Ct));
        var path = Path.Combine(_root, "encrypted");
        var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Encrypted", Path = path, EncryptionKeyId = key.Id }, Ct));
        Assert.Equal((3, key.Id, key.Fingerprint), (repository.Format, repository.EncryptionKeyId, repository.EncryptionFingerprint));
        var unknown = await client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Other", Path = Path.Combine(_root, "other"), EncryptionKeyId = Guid.NewGuid() }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);

        // A backup into it, and its disk back.
        const string vmName = "secret-machine-42";
        var image = RandomNumberGenerator.GetBytes(3 << 20);
        var (vmUuid, disks) = _pool.AddVm(vmName, image.LongLength);
        _pool.WriteDisk(disks[0], 0, image);
        var connection = await Read<ConnectionDto>(client.PostAsJsonAsync("/api/connections", new CreateConnectionDto { DisplayName = "Lab pool", Address = "xcp1", UserName = "root", Password = "secret" }, Ct));
        var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
        {
            Name = "Encrypted",
            ConnectionId = connection.Id,
            RepositoryId = repository.Id,
            RetentionPoints = 7,
            Schedule = new ScheduleDto("Daily", "22:00", [], "Europe/Berlin"),
            Objects = [new JobObjectDto(vmUuid, vmName)],
            RetryCount = 0,
        }, Ct));
        var run = await Read<StartedDto>(client.PostAsJsonAsync($"/api/jobs/{job.Id}/run", new RunJobDto(), Ct));
        var session = await WaitForSessionAsync(client, run.SessionId);
        Assert.True(session.Session.State == "Succeeded", session.Session.Summary);
        var point = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!);

        var opened = await _factory!.Services.GetRequiredService<RepositoryManager>().GetAsync(repository.Id, Ct);
        await using (var reader = await opened.OpenRestorePointAsync(point.Id, Ct))
        {
            var index = await reader.ReadDiskIndexAsync(reader.Manifest.Disks[0].Key, Ct);
            var restored = new byte[index.DiskSize];
            for (var i = 0; i < index.Entries.Length; i++)
            {
                if (!index.Entries[i].IsZero)
                {
                    await reader.Chunks.ReadAsync(index.Entries[i], restored.AsMemory(i * index.ChunkSize, (int)Math.Min(index.ChunkSize, index.DiskSize - ((long)i * index.ChunkSize))), Ct);
                }
            }

            Assert.Equal(image, restored);
        }

        // Nothing in its directory names the machine (closed, so that its lock file can be read too).
        await _factory.Services.GetRequiredService<RepositoryManager>().CloseAsync(repository.Id);
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            Assert.DoesNotContain(vmName, Path.GetRelativePath(path, file), StringComparison.Ordinal);
            if (Path.GetFileName(file) != LocalDirectoryRepository.DescriptorFileName)
            {
                Assert.True((await File.ReadAllBytesAsync(file, Ct)).AsSpan().IndexOf(Encoding.UTF8.GetBytes(vmName)) < 0, $"{file} names the machine.");
            }
        }

        // The key is in use: it stays, and the list says by what. The older path of the list still answers.
        var listed = (await client.GetFromJsonAsync<List<TapeKeyDto>>("/api/keys", Ct))!.Single(k => k.Id == key.Id);
        Assert.Equal(["Encrypted"], listed.Repositories);
        var delete = await client.DeleteAsync($"/api/keys/{key.Id}", Ct);
        Assert.Equal(HttpStatusCode.Conflict, delete.StatusCode);
        Assert.Contains("Encrypted", await delete.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Contains((await client.GetFromJsonAsync<List<TapeKeyDto>>("/api/tape/keys", Ct))!, k => k.Id == key.Id);
    }

    [Fact]
    public async Task A_server_without_the_key_says_which_it_needs_and_adds_the_repository_once_the_key_is_added_by_passphrase_or_key_file()
    {
        var client = await SignedInClientAsync();

        // Two repositories another server made, each with a key of its own, as a new server finds them.
        var byPassphrase = Path.Combine(_root, "foreign-a");
        var (pointA, fingerprintA, _) = await ForeignEncryptedRepositoryAsync(byPassphrase, "first passphrase of the old server");
        var byKeyFile = Path.Combine(_root, "foreign-b");
        var (pointB, fingerprintB, kekB) = await ForeignEncryptedRepositoryAsync(byKeyFile, "second passphrase of the old server");

        var refused = await client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "A", Path = byPassphrase }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        var why = await refused.Content.ReadAsStringAsync(Ct);
        Assert.Contains(fingerprintA, why, StringComparison.Ordinal);
        Assert.Contains("Settings → Keys", why, StringComparison.Ordinal);
        Assert.Contains((await client.GetFromJsonAsync<List<WantedKeyDto>>("/api/keys/wanted", Ct))!, w => w.Fingerprint == fingerprintA);

        // By its passphrase: the repository's repo.json said how the key was made. A wrong passphrase matches nothing.
        var wrong = await client.PostAsJsonAsync("/api/keys", new CreateTapeKeyDto("Wrong", "not the passphrase at all", Existing: true), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        var keyA = await Read<TapeKeyDto>(client.PostAsJsonAsync("/api/keys", new CreateTapeKeyDto("Old server A", "first passphrase of the old server", Existing: true), Ct));
        Assert.Equal(fingerprintA, keyA.Fingerprint);
        Assert.DoesNotContain((await client.GetFromJsonAsync<List<WantedKeyDto>>("/api/keys/wanted", Ct))!, w => w.Fingerprint == fingerprintA);
        var a = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "A", Path = byPassphrase }, Ct));
        Assert.Equal((keyA.Id, fingerprintA), (a.EncryptionKeyId, a.EncryptionFingerprint));

        // By its key file.
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "B", Path = byKeyFile }, Ct)).StatusCode);
        var parameters = await KdfOfAsync(byKeyFile);
        var keyFile = Encoding.UTF8.GetString(Backdafuckup.Tape.Format.TapeJson.Serialize(TapeKeyFile.Create(kekB, parameters)));
        var keyB = await Read<TapeKeyDto>(client.PostAsJsonAsync("/api/keys", new CreateTapeKeyDto("Old server B", null, keyFile, Existing: true), Ct));
        Assert.Equal(fingerprintB, keyB.Fingerprint);
        var b = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "B", Path = byKeyFile }, Ct));
        Assert.Equal((keyB.Id, fingerprintB), (b.EncryptionKeyId, b.EncryptionFingerprint));

        // Their restore points are in the catalog and read back whole.
        var manager = _factory!.Services.GetRequiredService<RepositoryManager>();
        foreach (var (repositoryId, pointId) in new[] { (a.Id, pointA), (b.Id, pointB) })
        {
            var verify = await (await manager.GetAsync(repositoryId, Ct)).VerifyAsync(pointId, VerifyDepth.Full, null, Ct);
            Assert.True(verify.Ok, string.Join("; ", verify.Problems));
            Assert.Contains((await client.GetFromJsonAsync<List<RestorePointDto>>("/api/restore-points", Ct))!, p => p.Id == pointId && p.RepositoryId == repositoryId);
        }
    }

    [Fact]
    public async Task A_catalogued_encrypted_repository_whose_key_is_gone_names_it_and_opens_once_the_key_is_back()
    {
        var client = await SignedInClientAsync();
        var key = await Read<TapeKeyDto>(client.PostAsJsonAsync("/api/keys", new CreateTapeKeyDto("Lost", RepositoryPassphrase), Ct));
        var keyFile = await (await client.PostAsync($"/api/keys/{key.Id}/file", null, Ct)).Content.ReadAsStringAsync(Ct);
        var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Keyless", Path = Path.Combine(_root, "keyless"), EncryptionKeyId = key.Id }, Ct));

        // As after a catalog restored without its keys.
        var manager = _factory!.Services.GetRequiredService<RepositoryManager>();
        await manager.CloseAsync(repository.Id);
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync(Ct))
        {
            await db.Repositories.Where(r => r.Id == repository.Id).ExecuteUpdateAsync(u => u.SetProperty(r => r.EncryptionKeyId, (Guid?)null), Ct);
            await db.TapeKeys.Where(k => k.Id == key.Id).ExecuteDeleteAsync(Ct);
        }

        var unavailable = await Assert.ThrowsAsync<RepositoryUnavailableException>(() => manager.GetAsync(repository.Id, Ct));
        Assert.Contains(key.Fingerprint, unavailable.Message, StringComparison.Ordinal);
        Assert.Contains("Settings → Keys", unavailable.Message, StringComparison.Ordinal);
        Assert.Contains((await client.GetFromJsonAsync<List<WantedKeyDto>>("/api/keys/wanted", Ct))!, w => w.Fingerprint == key.Fingerprint);

        var back = await Read<TapeKeyDto>(client.PostAsJsonAsync("/api/keys", new CreateTapeKeyDto("Back", null, keyFile, Existing: true), Ct));
        Assert.Equal(key.Fingerprint, back.Fingerprint);
        await manager.GetAsync(repository.Id, Ct);
        await using (var db = await dbFactory.CreateDbContextAsync(Ct))
        {
            Assert.Equal(back.Id, (await db.Repositories.SingleAsync(r => r.Id == repository.Id, Ct)).EncryptionKeyId);
        }
    }

    [Fact]
    public async Task An_encrypted_repository_on_a_proxy_works_through_its_agent_and_an_agent_without_encryption_is_refused_on_create_and_open()
    {
        var client = await SignedInClientAsync();
        await _factory!.Services.GetRequiredService<AgentSettingsStore>().SetServerUrlAsync("https://localhost/", Ct);
        var key = await Read<TapeKeyDto>(client.PostAsJsonAsync("/api/keys", new CreateTapeKeyDto("Proxies", RepositoryPassphrase), Ct));
        var created = await Read<ProxyInstallDto>(client.PostAsJsonAsync("/api/proxies", new CreateProxyDto("crypt-proxy"), Ct));
        var enrolled = await Read<EnrollProxyResponseDto>(client.PostAsJsonAsync("/api/agent/proxies/enroll", new EnrollProxyRequestDto(created.Proxy.Id, created.InstallToken, "crypt-proxy"), Ct));
        var proxyId = created.Proxy.Id;
        var directory = Path.Combine(_root, "crypt-on-proxy");
        var log = new ConcurrentQueue<string>();

        // The proxy's agent in this process: a current one, or one from before repository encryption.
        async Task<(ProxyRepositoryRole Role, CancellationTokenSource Stop, Task Running)> StartAsync(bool old)
        {
            async Task<WebSocket> ConnectAsync(Uri uri, string agentKey, CancellationToken ct)
            {
                var socket = await ConnectAgentSocketAsync(uri, agentKey, ct);
                return old ? new WithoutEncryptionCapability(socket) : socket;
            }

            var role = new ProxyRepositoryRole(
                new RepositoryHost(log: log.Enqueue),
                (session, lane, lanes, ct) => ConnectAsync(new Uri(_factory.Server.BaseAddress, ProxyAgentProtocol.RepositoryPath(proxyId, session, lane, lanes)), enrolled.AgentKey, ct),
                log.Enqueue) { MaxPause = TimeSpan.FromMilliseconds(300) };
            var agent = new ProxyAgentClient(
                new ProxyAgentSettings(_factory.Server.BaseAddress, proxyId, enrolled.AgentKey),
                new ProxyHostInfo("crypt-proxy.corp.example", null, null, ["10.26.16.95"], "0.3.0", null),
                new FileBlockDevices(), ConnectAsync, log.Enqueue, repositories: role);
            var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var running = agent.RunAsync(stop.Token);
            await Until(async () => (await client.GetFromJsonAsync<List<ProxyDto>>("/api/proxies", Ct))!.Single(p => p.Id == proxyId) is { Online: true } proxy
                && proxy.Capabilities.Contains(ProxyAgentProtocol.CapabilityRepositoryEncryption) != old);
            return (role, stop, running);
        }

        static async Task StopAsync((ProxyRepositoryRole Role, CancellationTokenSource Stop, Task Running) agent)
        {
            await agent.Stop.CancelAsync();
            await agent.Running;
            await agent.Role.DisposeAsync();
            agent.Stop.Dispose();
        }

        // An agent that cannot encrypt is refused before it creates anything.
        var old = await StartAsync(old: true);
        var refused = await client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Crypt", Path = directory, HostProxyId = proxyId, EncryptionKeyId = key.Id }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("cannot hold encrypted repositories yet", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.False(Directory.Exists(directory));
        await StopAsync(old);

        // A current agent creates it, takes a backup into it and verifies it; the proxy's disk names nothing.
        var current = await StartAsync(old: false);
        var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Crypt", Path = directory, HostProxyId = proxyId, EncryptionKeyId = key.Id }, Ct));
        Assert.Equal((3, key.Id, key.Fingerprint), (repository.Format, repository.EncryptionKeyId, repository.EncryptionFingerprint));
        const string vmName = "crypt-on-proxy-vm";
        var (vm, disks) = _pool.AddVm(vmName, 4 << 20);
        _pool.WriteDisk(disks[0], 0, RandomNumberGenerator.GetBytes(2 << 20));
        var connection = await Read<ConnectionDto>(client.PostAsJsonAsync("/api/connections", new CreateConnectionDto { DisplayName = "Lab pool", Address = "xcp1", UserName = "root", Password = "secret" }, Ct));
        var job = (await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
        {
            Name = "To the encrypted proxy", ConnectionId = connection.Id, RepositoryId = repository.Id, RetentionPoints = 7, RetryCount = 0,
            Schedule = new ScheduleDto("Daily", "22:00", [], "Europe/Berlin"), Objects = [new JobObjectDto(vm, vmName)],
        }, Ct))).Id;
        var backup = await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsJsonAsync($"/api/jobs/{job}/run", new RunJobDto(), Ct))).SessionId);
        Assert.True(backup.Session.State == "Succeeded", backup.Session.Summary);
        var point = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job}", Ct))!);
        Assert.True((await Read<VerifyResultDto>(client.PostAsync($"/api/restore-points/{point.Id}/verify?full=true", null, Ct))).Ok);
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Where(f => Path.GetFileName(f) != ".owner.lock"))
        {
            Assert.DoesNotContain(vmName, Path.GetRelativePath(directory, file), StringComparison.Ordinal);
            Assert.True((await File.ReadAllBytesAsync(file, Ct)).AsSpan().IndexOf(Encoding.UTF8.GetBytes(vmName)) < 0, $"{file} names the machine.");
        }

        await StopAsync(current);

        // Opened again through an agent that cannot decrypt: refused with the reason, instead of opened without its key.
        old = await StartAsync(old: true);
        var manager = _factory.Services.GetRequiredService<RepositoryManager>();
        await manager.CloseAsync(repository.Id);
        var unavailable = await Assert.ThrowsAsync<RepositoryUnavailableException>(() => manager.GetAsync(repository.Id, Ct));
        Assert.Contains("cannot open encrypted repositories yet", unavailable.Message, StringComparison.Ordinal);
        await StopAsync(old);
    }

    [Fact]
    public async Task An_encrypted_scale_out_repository_encrypts_each_extent_with_its_key_refuses_others_and_moves_chains_between_them()
    {
        var client = await SignedInClientAsync();
        var key = await Read<TapeKeyDto>(client.PostAsJsonAsync("/api/keys", new CreateTapeKeyDto("Scale", RepositoryPassphrase), Ct));
        var crypt = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Crypt", Path = Path.Combine(_root, "crypt"), EncryptionKeyId = key.Id }, Ct));

        // A chain in it.
        const string vmName = "scale-crypt-vm";
        var (vm, disks) = _pool.AddVm(vmName, 4 << 20);
        _pool.WriteDisk(disks[0], 0, RandomNumberGenerator.GetBytes(4 << 20));
        var connection = await Read<ConnectionDto>(client.PostAsJsonAsync("/api/connections", new CreateConnectionDto { DisplayName = "Lab pool", Address = "xcp1", UserName = "root", Password = "secret" }, Ct));
        var job = (await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
        {
            Name = "Into the encrypted scale-out", ConnectionId = connection.Id, RepositoryId = crypt.Id, RetentionPoints = 7, RetryCount = 0,
            Schedule = new ScheduleDto("Daily", "22:00", [], "Europe/Berlin"), Objects = [new JobObjectDto(vm, vmName)],
        }, Ct))).Id;
        var backup = await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsJsonAsync($"/api/jobs/{job}/run", new RunJobDto(), Ct))).SessionId);
        Assert.True(backup.Session.State == "Succeeded", backup.Session.Summary);
        var points = (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job}", Ct))!;
        var vmNativeId = Assert.Single(points).VmNativeId;

        // Extents do not mix: a directory holding a repository without encryption, or with another key, is refused.
        var plainPath = Path.Combine(_root, "plain-extent");
        await using (await LocalDirectoryRepository.CreateAsync(plainPath, Ct))
        {
        }

        var plain = await client.PostAsJsonAsync($"/api/repositories/{crypt.Id}/extents", new AddExtentDto { Name = "E2", Path = plainPath, ScaleOutName = "Crypt scale" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, plain.StatusCode);
        Assert.Contains("without encryption", await plain.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        var otherPath = Path.Combine(_root, "other-key-extent");
        var (_, otherFingerprint, _) = await ForeignEncryptedRepositoryAsync(otherPath, "the passphrase of another key");
        var other = await client.PostAsJsonAsync($"/api/repositories/{crypt.Id}/extents", new AddExtentDto { Name = "E2", Path = otherPath, ScaleOutName = "Crypt scale" }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, other.StatusCode);
        Assert.Contains($"encrypted with key {otherFingerprint}", await other.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        async Task MoveAsync(Guid scaleOutId, Guid from, Guid to)
        {
            var move = await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsJsonAsync($"/api/repositories/{scaleOutId}/moves",
                new StartMovesDto([new ChainMoveDto(job, vmNativeId, from, to)]), Ct))).SessionId);
            Assert.True(move.Session.State == "Succeeded", move.Session.Summary);
            foreach (var point in (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job}", Ct))!)
            {
                Assert.Equal(to, point.RepositoryId);
                var verify = await Read<VerifyResultDto>(client.PostAsync($"/api/restore-points/{point.Id}/verify?full=true", null, Ct));
                Assert.True(verify.Ok, string.Join("; ", verify.Problems));
            }
        }

        // An extent on a proxy and one on this server: each encrypted with the key, under a master key of its own.
        var proxy = await StartSourceProxyAsync(client, "crypt-extent-proxy");
        try
        {
            var proxyPath = Path.Combine(_root, "crypt-proxy-extent");
            var added = await client.PostAsJsonAsync($"/api/repositories/{crypt.Id}/extents", new AddExtentDto { Name = "E2", Path = proxyPath, ScaleOutName = "Crypt scale", HostProxyId = proxy.Id }, Ct);
            Assert.True(added.IsSuccessStatusCode, await added.Content.ReadAsStringAsync(Ct));
            var serverPath = Path.Combine(_root, "crypt-e3");
            var scale = (await client.GetFromJsonAsync<List<RepositoryDto>>("/api/repositories", Ct))!.Single(r => r.Name == "Crypt scale");
            var added3 = await client.PostAsJsonAsync($"/api/repositories/{scale.Id}/extents", new AddExtentDto { Name = "E3", Path = serverPath }, Ct);
            Assert.True(added3.IsSuccessStatusCode, await added3.Content.ReadAsStringAsync(Ct));
            var repositories = (await client.GetFromJsonAsync<List<RepositoryDto>>("/api/repositories", Ct))!;
            var e2 = repositories.Single(r => r.Name == "E2");
            var e3 = repositories.Single(r => r.Name == "E3");
            Assert.All(new[] { scale, e2, e3 }, r => Assert.Equal((key.Id, key.Fingerprint), (r.EncryptionKeyId, r.EncryptionFingerprint)));
            var descriptors = new List<RepositoryDescriptor>();
            foreach (var path in new[] { Path.Combine(_root, "crypt"), proxyPath, serverPath })
            {
                descriptors.Add(await LocalDirectoryRepository.ReadDescriptorAsync(path, Ct));
            }

            Assert.All(descriptors, d => Assert.Equal(key.Fingerprint, d.Encryption?.Fingerprint));
            Assert.Equal(3, descriptors.Select(d => d.RepositoryId).Distinct().Count());

            // The chain moves to the proxy, to this server and back to its first extent, and reads back whole each time.
            await MoveAsync(scale.Id, crypt.Id, e2.Id);
            await MoveAsync(scale.Id, e2.Id, e3.Id);
            foreach (var file in new[] { proxyPath, serverPath }.SelectMany(p => Directory.EnumerateFiles(p, "*", SearchOption.AllDirectories)).Where(f => Path.GetFileName(f) != ".owner.lock"))
            {
                Assert.DoesNotContain(vmName, file, StringComparison.Ordinal);
                Assert.True((await File.ReadAllBytesAsync(file, Ct)).AsSpan().IndexOf(Encoding.UTF8.GetBytes(vmName)) < 0, $"{file} names the machine.");
            }

            await MoveAsync(scale.Id, e3.Id, crypt.Id);
        }
        finally
        {
            await proxy.StopAsync();
        }
    }

    [Fact]
    public async Task An_encrypted_repository_on_s3_shows_the_provider_nothing_and_comes_back_from_its_bucket_with_its_key()
    {
        var client = await SignedInClientAsync();
        await using var s3 = await S3TestServer.StartRustFsAsync(Ct);
        await s3.CreateBucketAsync("bdfu-crypt", Ct);
        var request = new ObjectStoreRequestDto
        {
            Endpoint = s3.Endpoint.ToString(), Bucket = "bdfu-crypt", Prefix = "offsite", AccessKey = S3TestServer.AccessKey, SecretKey = S3TestServer.SecretKey,
            TrustMode = "Pinned", PinnedSpkiSha256 = [s3.SpkiSha256],
        };
        var key = await Read<TapeKeyDto>(client.PostAsJsonAsync("/api/keys", new CreateTapeKeyDto("Offsite", RepositoryPassphrase), Ct));
        var keyFile = await (await client.PostAsync($"/api/keys/{key.Id}/file", null, Ct)).Content.ReadAsStringAsync(Ct);
        var created = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Encrypted S3", Path = "", ObjectStore = request, EncryptionKeyId = key.Id }, Ct));
        Assert.Equal(("ObjectStore", 3, key.Fingerprint), (created.Kind, created.Format, created.EncryptionFingerprint));

        const string vmName = "s3-secret-vm";
        var image = RandomNumberGenerator.GetBytes(4 << 20);
        var point = await BackUpImageAsync(client, vmName, image, configureJob: j => j with { Name = "Into encrypted S3", RepositoryId = created.Id });
        Assert.Equal(image, await ReadDiskAsync(point.Id));

        // The bucket: opaque names, sealed bytes; only repo.json is readable, and it names the key's fingerprint.
        await using (var store = new S3ObjectStore(s3.Settings("bdfu-crypt", "offsite")))
        {
            var keys = await store.ListAsync(string.Empty, Ct).Select(o => o.Key).ToListAsync(Ct);
            Assert.Contains(keys, k => k.StartsWith("packs/", StringComparison.Ordinal));
            foreach (var objectKey in keys)
            {
                Assert.DoesNotContain(vmName, objectKey, StringComparison.Ordinal);
                var bytes = (await store.TryGetAsync(objectKey, Ct))!;
                Assert.True(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(vmName)) < 0, $"{objectKey} names the machine.");
                Assert.True(bytes.AsSpan().IndexOf(image.AsSpan(1 << 20, 64)) < 0, $"{objectKey} holds the disk's content.");
            }

            Assert.Contains(key.Fingerprint, Encoding.UTF8.GetString((await store.TryGetAsync("repo.json", Ct))!), StringComparison.Ordinal);
        }

        // Removed and added again: the key of its fingerprint opens it.
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/jobs/{point.JobId}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/repositories/{created.Id}", Ct)).StatusCode);
        var probe = await Read<ObjectStoreProbeDto>(client.PostAsJsonAsync("/api/repositories/object-store/probe", request, Ct));
        Assert.Equal(("Repository", key.Fingerprint), (probe.State, probe.EncryptionFingerprint));
        var again = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Encrypted S3 again", Path = "", ObjectStore = request }, Ct));
        Assert.Equal((created.RepositoryUuid, key.Id), (again.RepositoryUuid, again.EncryptionKeyId));
        var imported = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>("/api/restore-points", Ct))!, p => p.RepositoryId == again.Id);
        Assert.Equal(image, await ReadDiskAsync(imported.Id));

        // A server without the key: refused with the fingerprint; with the key file it comes back.
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/repositories/{again.Id}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/keys/{key.Id}", Ct)).StatusCode);
        var refused = await client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Encrypted S3 third", Path = "", ObjectStore = request }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains(key.Fingerprint, await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        var back = await Read<TapeKeyDto>(client.PostAsJsonAsync("/api/keys", new CreateTapeKeyDto("Offsite again", null, keyFile, Existing: true), Ct));
        var third = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Encrypted S3 third", Path = "", ObjectStore = request }, Ct));
        Assert.Equal(back.Id, third.EncryptionKeyId);
        Assert.Equal(image, await ReadDiskAsync(Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>("/api/restore-points", Ct))!, p => p.RepositoryId == third.Id).Id));
    }

    /// <summary>An agent's socket as of an agent from before repository encryption: its hello does not announce it.</summary>
    private sealed class WithoutEncryptionCapability(WebSocket inner) : WebSocket
    {
        private static readonly byte[] Announced = Encoding.UTF8.GetBytes(ProxyAgentProtocol.CapabilityRepositoryEncryption);
        private static readonly byte[] Unknown = Encoding.UTF8.GetBytes(ProxyAgentProtocol.CapabilityRepositoryEncryption[..^1] + "0");

        public override WebSocketCloseStatus? CloseStatus => inner.CloseStatus;

        public override string? CloseStatusDescription => inner.CloseStatusDescription;

        public override WebSocketState State => inner.State;

        public override string? SubProtocol => inner.SubProtocol;

        public override void Abort() => inner.Abort();

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            inner.CloseAsync(closeStatus, statusDescription, cancellationToken);

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            inner.CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

        public override void Dispose() => inner.Dispose();

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            inner.ReceiveAsync(buffer, cancellationToken);

        public override ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
            inner.ReceiveAsync(buffer, cancellationToken);

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
            inner.SendAsync(Rewritten(buffer), messageType, endOfMessage, cancellationToken).AsTask();

        public override ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
            inner.SendAsync(Rewritten(buffer), messageType, endOfMessage, cancellationToken);

        public override ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, WebSocketMessageFlags messageFlags, CancellationToken cancellationToken) =>
            inner.SendAsync(Rewritten(buffer), messageType, messageFlags, cancellationToken);

        private static ReadOnlyMemory<byte> Rewritten(ReadOnlyMemory<byte> buffer)
        {
            var at = buffer.Span.IndexOf(Announced);
            if (at < 0)
            {
                return buffer;
            }

            var copy = buffer.ToArray();
            Unknown.CopyTo(copy, at);
            return copy;
        }
    }

    /// <summary>An encrypted repository as another server made it: a key from <paramref name="passphrase"/> (cheap Argon2id), one restore point.</summary>
    private async Task<(Guid PointId, string Fingerprint, byte[] Kek)> ForeignEncryptedRepositoryAsync(string path, string passphrase)
    {
        var parameters = new TapeKdfParameters(8192, 1, 1, RandomNumberGenerator.GetBytes(16));
        var kek = TapeKeys.DeriveKek(passphrase, parameters);
        var fingerprint = TapeKeys.Fingerprint(kek);
        var repositoryId = Guid.CreateVersion7();
        using var key = RepositoryKey.FromKek(kek, repositoryId);
        var setup = new RepositoryEncryptionSetup(
            repositoryId, key, fingerprint, TapeKdfParameters.Name, parameters.MemoryKiB, parameters.Iterations, parameters.Parallelism, Convert.ToBase64String(parameters.Salt));
        await using var repository = await LocalDirectoryRepository.CreateAsync(path, Ct, 64 * 1024, 3, null, 64L << 20, setup);
        return (await WriteRestorePointAsync(repository, "vm-foreign", RandomNumberGenerator.GetBytes(64 * 1024 * 5)), fingerprint, kek);
    }

    /// <summary>How the key of the encrypted repository at <paramref name="path"/> was derived, as its repo.json says.</summary>
    private async Task<TapeKdfParameters> KdfOfAsync(string path)
    {
        var encryption = (await LocalDirectoryRepository.ReadDescriptorAsync(path, Ct)).Encryption!;
        return new TapeKdfParameters(encryption.MemoryKiB, encryption.Iterations, encryption.Parallelism, Convert.FromBase64String(encryption.Salt));
    }
}
