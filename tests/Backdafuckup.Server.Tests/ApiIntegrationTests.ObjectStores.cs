using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Backdafuckup.Contracts;
using Backdafuckup.Storage.S3;
using Backdafuckup.Testing.ObjectStores;

namespace Backdafuckup.Server.Tests;

/// <summary>
/// Repositories on S3-compatible object storage (spec 2026-11-27-0924), against RustFS in a container with its own
/// certificate: the test of a bucket shows the certificate to pin; backups, incrementals, restores, copies in and out,
/// garbage collection; removed and added again, the repository is imported from the bucket.
/// </summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task A_repository_on_s3_takes_backups_and_copies_and_is_imported_again_from_its_bucket()
    {
        var client = await SignedInClientAsync();
        await using var s3 = await S3TestServer.StartRustFsAsync(Ct);
        await s3.CreateBucketAsync("bdfu-api", Ct);
        var request = new ObjectStoreRequestDto
        {
            Endpoint = s3.Endpoint.ToString(), Bucket = "bdfu-api", Prefix = "site1/repo", AccessKey = S3TestServer.AccessKey, SecretKey = S3TestServer.SecretKey,
        };

        // The certificate is not one of the system's authorities: the test shows it, its key is pinned, then the folder is empty.
        var untrusted = await Read<ObjectStoreProbeDto>(client.PostAsJsonAsync("/api/repositories/object-store/probe", request, Ct));
        Assert.Equal("Untrusted", untrusted.State);
        Assert.Equal(s3.SpkiSha256, untrusted.Certificate!.SpkiSha256);
        request = request with { TrustMode = "Pinned", PinnedSpkiSha256 = [untrusted.Certificate.SpkiSha256] };
        Assert.Equal("Empty", (await Read<ObjectStoreProbeDto>(client.PostAsJsonAsync("/api/repositories/object-store/probe", request, Ct))).State);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/repositories/object-store/probe", request with { Endpoint = "http://example.test" }, Ct)).StatusCode);

        var created = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Offsite S3", Path = "", ObjectStore = request }, Ct));
        Assert.Equal(("ObjectStore", "s3://bdfu-api/site1/repo", 2), (created.Kind, created.Path, created.Format));
        Assert.Equal((S3TestServer.AccessKey, "Pinned"), (created.ObjectStore!.AccessKey, created.ObjectStore.TrustMode));
        var listed = Assert.Single((await client.GetFromJsonAsync<List<RepositoryDto>>("/api/repositories", Ct))!, r => r.Id == created.Id);
        Assert.Equal(S3TestServer.AccessKey, listed.ObjectStore!.AccessKey);

        // A backup job writes into it; the incremental adds only what changed; both read back and verify in full.
        var image = RandomNumberGenerator.GetBytes(6 << 20);
        var first = await BackUpImageAsync(client, "s3vm", image, configureJob: j => j with { Name = "Into S3", RepositoryId = created.Id });
        Assert.Equal(created.Id, first.RepositoryId);
        var changed = (byte[])image.Clone();
        RandomNumberGenerator.Fill(changed.AsSpan(1 << 20, 128 << 10));
        _pool.WriteDisk(DiskOf(first.VmNativeId, changed.LongLength), 0, changed);
        Assert.Equal("Succeeded", (await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsJsonAsync($"/api/jobs/{first.JobId}/run", new RunJobDto(), Ct))).SessionId)).Session.State);
        var points = (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={first.JobId}", Ct))!.OrderBy(p => p.CreatedUtc).ToList();
        Assert.Equal(2, points.Count);
        Assert.Equal(image, await ReadDiskAsync(points[0].Id));
        Assert.Equal(changed, await ReadDiskAsync(points[1].Id));
        Assert.True((await Read<VerifyResultDto>(client.PostAsync($"/api/restore-points/{points[1].Id}/verify?full=true", null, Ct))).Ok);

        // What is in the bucket: packs, the index, the restore points with their manifests, the lease.
        await using (var store = new S3ObjectStore(s3.Settings("bdfu-api", "site1/repo")))
        {
            var keys = await store.ListAsync(string.Empty, Ct).Select(o => o.Key).ToListAsync(Ct);
            Assert.Contains("repo.json", keys);
            Assert.Contains("owner.json", keys);
            Assert.Contains(keys, k => k.StartsWith("packs/", StringComparison.Ordinal));
            Assert.Equal(2, keys.Count(k => k.StartsWith("restore-points/", StringComparison.Ordinal) && k.EndsWith("/manifest.json", StringComparison.Ordinal)));
        }

        // Copies out of it into the local repository, and of a local job into it.
        var local = (await client.GetFromJsonAsync<List<RepositoryDto>>("/api/repositories", Ct))!.Single(r => r.Name == "Local");
        var outward = await Read<CopyJobDto>(client.PostAsJsonAsync("/api/copy-jobs", new CopyJobRequestDto("From S3", [first.JobId!.Value], local.Id), Ct));
        Assert.Equal("Succeeded", (await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsync($"/api/copy-jobs/{outward.Id}/run", null, Ct))).SessionId)).Session.State);
        var copiedOut = (await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?copyJobId={outward.Id}", Ct))!;
        Assert.Equal(2, copiedOut.Count);
        Assert.Equal(changed, await ReadDiskAsync(copiedOut.OrderBy(p => p.CreatedUtc).Last().Id));

        var job = await client.GetFromJsonAsync<JobDto>($"/api/jobs/{first.JobId}", Ct);
        var (localVm, localDisks) = _pool.AddVm("localvm", 4 << 20);
        var localImage = RandomNumberGenerator.GetBytes(4 << 20);
        _pool.WriteDisk(localDisks[0], 0, localImage);
        var localJob = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
        {
            Name = "On the server", ConnectionId = job!.ConnectionId, RepositoryId = local.Id, RetentionPoints = 7, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
            Objects = [new JobObjectDto(localVm, "localvm")], RetryCount = 0,
        }, Ct));
        Assert.Equal("Succeeded", (await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsJsonAsync($"/api/jobs/{localJob.Id}/run", new RunJobDto(), Ct))).SessionId)).Session.State);
        var inward = await Read<CopyJobDto>(client.PostAsJsonAsync("/api/copy-jobs", new CopyJobRequestDto("Into S3", [localJob.Id], created.Id), Ct));
        var copyIn = await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsync($"/api/copy-jobs/{inward.Id}/run", null, Ct))).SessionId);
        Assert.Equal("Succeeded", copyIn.Session.State);
        var copiedIn = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?copyJobId={inward.Id}", Ct))!);
        Assert.Equal(created.Id, copiedIn.RepositoryId);
        Assert.Equal(localImage, await ReadDiskAsync(copiedIn.Id));

        // Garbage collection runs there.
        var gc = await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsync($"/api/repositories/{created.Id}/gc", null, Ct))).SessionId);
        Assert.True(gc.Session.State is "Succeeded" or "Warning", gc.Session.Summary);

        // Changing its settings to a folder that does not hold it is refused.
        var elsewhere = await client.PutAsJsonAsync($"/api/repositories/{created.Id}/object-store", request with { Prefix = "site2/repo", SecretKey = null }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, elsewhere.StatusCode);

        // Removed from the console (the jobs first), the bucket keeps it: added again, its restore points come back.
        await client.DeleteAsync($"/api/copy-jobs/{inward.Id}", Ct);
        await client.DeleteAsync($"/api/copy-jobs/{outward.Id}", Ct);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/jobs/{first.JobId}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/repositories/{created.Id}", Ct)).StatusCode);
        var probe = await Read<ObjectStoreProbeDto>(client.PostAsJsonAsync("/api/repositories/object-store/probe", request, Ct));
        Assert.Equal(("Repository", created.RepositoryUuid, (string?)null), (probe.State, probe.RepositoryId, probe.HeldBy));
        var again = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Offsite S3 again", Path = "", ObjectStore = request }, Ct));
        Assert.Equal(created.RepositoryUuid, again.RepositoryUuid);
        var imported = (await client.GetFromJsonAsync<List<RestorePointDto>>("/api/restore-points", Ct))!.Where(p => p.RepositoryId == again.Id).ToList();
        Assert.Equal(3, imported.Count);
        Assert.Equal(changed, await ReadDiskAsync(imported.Where(p => p.VmNativeId == first.VmNativeId).OrderBy(p => p.CreatedUtc).Last().Id));
    }

    [Fact]
    public async Task A_proxy_holds_an_s3_repository_and_copies_into_it_from_its_directory_on_its_own()
    {
        var client = await SignedInClientAsync();
        await using var s3 = await S3TestServer.StartRustFsAsync(Ct);
        await s3.CreateBucketAsync("bdfu-proxy", Ct);
        long crossed = 0;
        var proxy = await StartPeerProxyAsync(client, "dmz-proxy", ["127.0.0.1"], wrapLane: socket => new CountingWebSocket(socket, n => Interlocked.Add(ref crossed, n)), objectStores: true);
        try
        {
            Assert.Contains("repository-s3-v1", (await client.GetFromJsonAsync<List<ProxyDto>>("/api/proxies", Ct))!.Single(p => p.Id == proxy.Id).Capabilities);
            var directory = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories",
                new CreateRepositoryDto { Name = "Directory on dmz-proxy", Path = Path.Combine(_root, "dmz-directory"), HostProxyId = proxy.Id }, Ct));
            var request = new ObjectStoreRequestDto
            {
                Endpoint = s3.Endpoint.ToString(), Bucket = "bdfu-proxy", Prefix = "offsite", AccessKey = S3TestServer.AccessKey, SecretKey = S3TestServer.SecretKey,
                TrustMode = "Pinned", PinnedSpkiSha256 = [s3.SpkiSha256],
            };
            var bucket = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories",
                new CreateRepositoryDto { Name = "S3 held by dmz-proxy", Path = "", HostProxyId = proxy.Id, ObjectStore = request }, Ct));
            Assert.Equal(("ObjectStore", proxy.Id, "s3://bdfu-proxy/offsite"), (bucket.Kind, bucket.HostProxyId, bucket.Path));
            Assert.Contains(proxy.Log, l => l.Contains("s3://bdfu-proxy/offsite", StringComparison.Ordinal) && l.Contains("created", StringComparison.Ordinal));

            // A backup into the proxy's directory, then a copy job into its bucket: the proxy copies on its own.
            var image = RandomNumberGenerator.GetBytes(8 << 20);
            var point = await BackUpImageAsync(client, "dmzvm", image, configureJob: j => j with { Name = "Into the proxy's directory", RepositoryId = directory.Id });
            var job = await Read<CopyJobDto>(client.PostAsJsonAsync("/api/copy-jobs", new CopyJobRequestDto("Offsite from the proxy", [point.JobId!.Value], bucket.Id), Ct));
            Interlocked.Exchange(ref crossed, 0);
            var run = await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsync($"/api/copy-jobs/{job.Id}/run", null, Ct))).SessionId);
            var lines = (await client.GetFromJsonAsync<List<LogEntryDto>>($"/api/sessions/{run.Session.Id}/log", Ct))!.Select(l => l.Message).ToList();
            Assert.True(run.Session.State == "Succeeded", run.Session.Summary + "\n" + string.Join("\n", lines));
            Assert.Contains(lines, l => l.Contains("go on proxy dmz-proxy, which holds both: the data does not pass this server", StringComparison.Ordinal));
            Assert.True(Volatile.Read(ref crossed) < 512 << 10, $"{Volatile.Read(ref crossed)} bytes crossed the proxy's repository connection during the copy");

            // The copy is in the bucket, and reads back through the proxy.
            var copy = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?copyJobId={job.Id}", Ct))!);
            Assert.Equal(bucket.Id, copy.RepositoryId);
            Assert.Equal(image, await ReadDiskAsync(copy.Id));
            await using var store = new S3ObjectStore(s3.Settings("bdfu-proxy", "offsite"));
            var keys = await store.ListAsync(string.Empty, Ct).Select(o => o.Key).ToListAsync(Ct);
            Assert.Contains(keys, k => k.StartsWith("packs/", StringComparison.Ordinal));
            Assert.Single(keys, k => k.EndsWith("/manifest.json", StringComparison.Ordinal));
            Assert.Contains("owner.json", keys);
        }
        finally
        {
            await proxy.StopAsync();
        }
    }
}
