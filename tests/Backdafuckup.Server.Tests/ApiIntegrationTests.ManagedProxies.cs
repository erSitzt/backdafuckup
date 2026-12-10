using System.Collections.Concurrent;
using System.Formats.Tar;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Backdafuckup.Contracts;
using Backdafuckup.Proxy;
using Backdafuckup.Server.Agents;
using Backdafuckup.Server.Hosting;
using Backdafuckup.Server.Proxies;
using DiscUtils.Iso9660;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>
/// Managed proxy VMs (spec 2026-12-10-1653) through the API: a vSphere job without any proxy gets one deployed in the
/// fake vCenter, whose seed CD carries the install command; the test plays the VM's agent, which enrolls with the token
/// from the seed and connects with the clone's SMBIOS UUID.
/// </summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task A_vsphere_job_without_a_proxy_gets_a_managed_proxy_vm_which_is_kept_reused_and_removed_per_run()
    {
        var client = await SignedInClientAsync();
        var lab = Vsphere;
        var (_, vmId, disks) = lab.AddVm("app01", 32L << 20);
        lab.Write(disks[0], 1L << 20, RandomNumberGenerator.GetBytes(1 << 20));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var agents = new ConcurrentBag<Task>();
        var (vcenter, repository) = await PrepareManagedProxiesAsync(client, stop.Token, agents);
        try
        {
            // Settings are checked: on without a placement is refused.
            var refused = await client.PutAsJsonAsync($"/api/connections/{vcenter.Id}/managed-proxies", new ManagedProxySettingsDto(true, ManagedProxyLifecycleDto.Kept, []), Ct);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            var settings = new ManagedProxySettingsDto(true, ManagedProxyLifecycleDto.Kept, [Placement(lab)], NtpServers: ["ntp.corp.example"]);
            Assert.Empty((await Read<ManagedProxyTestDto>(client.PostAsJsonAsync($"/api/connections/{vcenter.Id}/managed-proxies/test", settings, Ct))).Problems);
            await Read<ManagedProxiesDto>(client.PutAsJsonAsync($"/api/connections/{vcenter.Id}/managed-proxies", settings, Ct));

            var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
            {
                Name = "vSphere", ConnectionId = vcenter.Id, RepositoryId = repository.Id, RetentionPoints = 7, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
                Objects = [new JobObjectDto(vmId, "app01")], RetryCount = 0,
            }, Ct));

            // First run: no proxy at all, so a managed one is deployed, enrolls, and reads the disks.
            var first = await RunVsphereJobAsync(client, job.Id);
            Assert.Contains(first.Log, l => l.Contains("deploying managed proxy bdfu-proxy-", StringComparison.Ordinal));
            Assert.Contains(first.Log, l => l.Contains("is ready after", StringComparison.Ordinal));
            Assert.Contains(first.Log, l => l.Contains("reads them", StringComparison.Ordinal) && l.Contains("managed proxy bdfu-proxy-", StringComparison.Ordinal));
            var point = Assert.Single((await client.GetFromJsonAsync<List<RestorePointDto>>($"/api/restore-points?jobId={job.Id}", Ct))!);
            await AssertRestorePointMatchesAsync(point, disks);

            var managed = await client.GetFromJsonAsync<ManagedProxiesDto>($"/api/connections/{vcenter.Id}/managed-proxies", Ct);
            var proxy = Assert.Single(managed!.Proxies);
            Assert.Equal(("ready", true, 0, "debian13-test"), (proxy.State, proxy.Online, proxy.Leases, proxy.ImageVersion));
            Assert.Contains(lab.DeletedDatastoreFiles, f => f.Contains("bdfu-seed-", StringComparison.Ordinal));
            var listed = (await client.GetFromJsonAsync<List<ProxyDto>>("/api/proxies", Ct))!.Single(p => p.Id == proxy.ProxyId);
            Assert.Equal((vcenter.Id, "ready", true), (listed.ManagedConnectionId, listed.ManagedState, listed.ExcludeFromAutomatic));

            // Second run: the same proxy VM serves it; kept, so the cleanup leaves it.
            var second = await RunVsphereJobAsync(client, job.Id);
            Assert.Contains(second.Log, l => l.Contains($"Managed proxy {proxy.Name} serves the backup of app01", StringComparison.Ordinal));
            Assert.Single(lab.Events, e => e.StartsWith("clone bdfu-proxy-template-", StringComparison.Ordinal));
            var broker = _factory!.Services.GetRequiredService<ManagedProxyBroker>();
            await broker.SweepAsync(orphans: true, Ct);
            Assert.True(lab.Vcenter.Exists(("VirtualMachine", proxy.VmId!)));

            // A restore as a new VM takes the same managed proxy to write the disks.
            var restore = await RestoreVsphereAsync(client, new RestoreRequestDto
            {
                RestorePointId = point.Id, Mode = RestoreModeDto.AlternateLocation, VmName = "app01-copy", RegenerateMacs = true, PowerOn = false,
                TargetFolderId = lab.TestFolder.Value, TargetResourcePoolId = lab.ResourcePool.Value,
            });
            Assert.Contains(restore.Log, l => l.Contains($"managed proxy {proxy.Name} (VM {proxy.Name}) writes them", StringComparison.Ordinal));
            var copyDisk = Assert.Single(lab.VmDisks(lab.FindVm("app01-copy")!.Value));
            Assert.True(lab.Content(copyDisk.Uuid).AsSpan().SequenceEqual(lab.Content(disks[0])), "the restored disk differs");
            Assert.Single(lab.Events, e => e.StartsWith("clone bdfu-proxy-template-", StringComparison.Ordinal));

            // Per run without grace: the cleanup removes it, VM and record.
            await Read<ManagedProxiesDto>(client.PutAsJsonAsync($"/api/connections/{vcenter.Id}/managed-proxies",
                settings with { Lifecycle = ManagedProxyLifecycleDto.PerRun, GraceMinutes = 0 }, Ct));
            await broker.SweepAsync(orphans: false, Ct);
            Assert.False(lab.Vcenter.Exists(("VirtualMachine", proxy.VmId!)));
            Assert.Empty((await client.GetFromJsonAsync<ManagedProxiesDto>($"/api/connections/{vcenter.Id}/managed-proxies", Ct))!.Proxies);

            // The next run deploys a new one from the same template; removing it through the proxy list removes its VM.
            var third = await RunVsphereJobAsync(client, job.Id);
            Assert.Contains(third.Log, l => l.Contains("deploying managed proxy", StringComparison.Ordinal));
            Assert.Single(lab.Events, e => e.StartsWith("template ", StringComparison.Ordinal));
            var again = Assert.Single((await client.GetFromJsonAsync<ManagedProxiesDto>($"/api/connections/{vcenter.Id}/managed-proxies", Ct))!.Proxies);
            Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/proxies/{again.ProxyId}", Ct)).StatusCode);
            Assert.False(lab.Vcenter.Exists(("VirtualMachine", again.VmId!)));
            Assert.DoesNotContain((await client.GetFromJsonAsync<List<ProxyDto>>("/api/proxies", Ct))!, p => p.Id == again.ProxyId);
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(agents);
        }
    }

    [Fact]
    public async Task A_managed_proxy_vm_that_never_enrolls_fails_the_run_and_is_removed_again()
    {
        var client = await SignedInClientAsync();
        var lab = Vsphere;
        var (_, vmId, _) = lab.AddVm("app02", 16L << 20);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var (vcenter, repository) = await PrepareManagedProxiesAsync(client, stop.Token, agents: null);
        _factory!.Services.GetRequiredService<ManagedProxyOptions>().EnrollTimeout = TimeSpan.FromSeconds(1);
        await Read<ManagedProxiesDto>(client.PutAsJsonAsync($"/api/connections/{vcenter.Id}/managed-proxies",
            new ManagedProxySettingsDto(true, ManagedProxyLifecycleDto.Kept, [Placement(lab) with { Network = new ManagedProxyNetworkDto(false, ["192.0.2.50/24"], "192.0.2.1", ["192.0.2.53"]) }]), Ct));
        var job = await Read<IdOnly>(client.PostAsJsonAsync("/api/jobs", new SaveJobDto
        {
            Name = "vSphere", ConnectionId = vcenter.Id, RepositoryId = repository.Id, RetentionPoints = 7, Schedule = new ScheduleDto("None", "22:00", [], "Europe/Berlin"),
            Objects = [new JobObjectDto(vmId, "app02")], RetryCount = 0,
        }, Ct));

        var run = await RunVsphereJobAsync(client, job.Id, expected: "Failed");
        Assert.Contains(run.Log, l => l.Contains("did not connect within 1 s", StringComparison.Ordinal) && l.Contains("from 192.0.2.50/24", StringComparison.Ordinal));
        Assert.Contains(run.Log, l => l.Contains("no managed proxy VM could be had", StringComparison.Ordinal));
        Assert.Contains(lab.Events, e => e.StartsWith("destroy bdfu-proxy-", StringComparison.Ordinal) && !e.Contains("template", StringComparison.Ordinal));
        Assert.Contains(lab.DeletedDatastoreFiles, f => f.Contains("bdfu-seed-", StringComparison.Ordinal));
        Assert.Empty((await client.GetFromJsonAsync<ManagedProxiesDto>($"/api/connections/{vcenter.Id}/managed-proxies", Ct))!.Proxies);
        Assert.Empty((await client.GetFromJsonAsync<List<ProxyDto>>("/api/proxies", Ct))!);
        await stop.CancelAsync();
    }

    private static ManagedProxyPlacementDto Placement(Testing.Vim.FakeVsphereLab lab) =>
        new(lab.Cluster.Value, lab.Datastore.Value, lab.Network.Value, new ManagedProxyNetworkDto(true), lab.TestFolder.Value, lab.ResourcePool.Value);

    /// <summary>
    /// The server address and agent package a managed proxy needs, a small test image instead of Debian's, the vCenter and a
    /// repository; with <paramref name="agents"/>, a VM that powers on with a seed runs the agent the seed installs.
    /// </summary>
    private async Task<(ConnectionDto Vcenter, RepositoryDto Repository)> PrepareManagedProxiesAsync(HttpClient client, CancellationToken stop, ConcurrentBag<Task>? agents)
    {
        await _factory!.Services.GetRequiredService<AgentSettingsStore>().SetServerUrlAsync("https://localhost/", Ct);
        Directory.CreateDirectory(Path.Combine(_root, "proxy"));
        await File.WriteAllBytesAsync(Path.Combine(_root, "proxy", "backdafuckup-proxy"), [0x7f, (byte)'E', (byte)'L', (byte)'F'], Ct);
        await File.WriteAllTextAsync(Path.Combine(_root, "proxy", "backdafuckup-proxy.service"), "[Unit]\nDescription=backdafuckup backup proxy\n", Ct);

        var options = _factory.Services.GetRequiredService<ManagedProxyOptions>();
        options.PollInterval = TimeSpan.FromMilliseconds(50);
        options.ReconnectWait = TimeSpan.FromSeconds(2);
        options.EnrollTimeout = TimeSpan.FromSeconds(30);

        // The image: a plain tar with a 1 MiB disk.raw, pinned by its SHA-512 like the real build.
        var images = _factory.Services.GetRequiredService<ManagedProxyImages>();
        Directory.CreateDirectory(images.Directory);
        var tar = Path.Combine(images.Directory, "test-image.tar");
        await using (var file = File.Create(tar))
        await using (var writer = new TarWriter(file, TarEntryFormat.Ustar))
        {
            var entry = new UstarTarEntry(TarEntryType.RegularFile, "disk.raw") { DataStream = new MemoryStream(RandomNumberGenerator.GetBytes(1 << 20)) };
            await writer.WriteEntryAsync(entry, Ct);
        }

        images.Release = new ManagedProxyImageRelease("debian13-test", "test-image.tar", new Uri("https://cloud.example/test-image.tar"),
            Convert.ToHexStringLower(SHA512.HashData(await File.ReadAllBytesAsync(tar, Ct))), "disk.raw");

        var lab = Vsphere;
        if (agents is not null)
        {
            lab.OnPoweredOn = vm =>
            {
                if (lab.CdromImage(vm) is not { } seed)
                {
                    return;
                }

                var uuid = lab.Vcenter.Get(vm, "config.uuid")!.Value;
                agents.Add(Task.Run(() => RunSeededAgentAsync(seed, uuid, lab, stop), CancellationToken.None));
            };
        }

        var vcenter = await Read<ConnectionDto>(client.PostAsJsonAsync("/api/connections", new CreateConnectionDto
        {
            Kind = "VSphere", DisplayName = "Lab vCenter", Address = "vcenter.corp.example", UserName = lab.Vcenter.UserName, Password = lab.Vcenter.Password,
        }, Ct));
        var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Local", Path = Path.Combine(_root, "repo") }, Ct));
        return (vcenter, repository);
    }

    /// <summary>What cloud-init would do in the VM: run the install command from the seed (here: enroll with its token) and start the agent.</summary>
    private async Task RunSeededAgentAsync(byte[] seed, string smbiosUuid, Testing.Vim.FakeVsphereLab lab, CancellationToken stop)
    {
        using var iso = new CDReader(new MemoryStream(seed), joliet: true);
        Assert.Equal(ManagedProxySeed.VolumeLabel, iso.VolumeLabel);
        string userData;
        using (var reader = new StreamReader(iso.OpenFile("user-data", FileMode.Open)))
        {
            userData = await reader.ReadToEndAsync(stop);
        }

        Assert.StartsWith("#cloud-config\n", userData, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(userData["#cloud-config\n".Length..]);
        var command = json.RootElement.GetProperty("runcmd").EnumerateArray().Last().GetString()!;
        var token = Regex.Match(command, "Bearer ([^' ]+)'").Groups[1].Value;
        var proxyId = Guid.Parse(Regex.Match(command, "/api/agent/proxies/([0-9a-f-]{36})/").Groups[1].Value);
        var hostName = json.RootElement.GetProperty("hostname").GetString()!;

        using var anonymous = _factory!.CreateClient();
        var key = (await Read<EnrollProxyResponseDto>(anonymous.PostAsJsonAsync("/api/agent/proxies/enroll", new EnrollProxyRequestDto(proxyId, token, hostName), stop))).AgentKey;
        var agent = new ProxyAgentClient(
            new ProxyAgentSettings(_factory.Server.BaseAddress, proxyId, key),
            new ProxyHostInfo($"{hostName}.corp.example", smbiosUuid, null, ["192.0.2.60"], "test", null),
            lab.ProxyDevices, ConnectAgentSocketAsync, _ => { });
        try
        {
            await agent.RunAsync(stop);
        }
        catch (OperationCanceledException)
        {
        }
    }
}
