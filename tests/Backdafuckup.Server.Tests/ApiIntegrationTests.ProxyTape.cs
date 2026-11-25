using System.Net;
using System.Net.Http.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Proxy;
using Backdafuckup.Server.Agents;
using Backdafuckup.Tape.Devices;
using Backdafuckup.Tape.Scsi;
using Backdafuckup.Testing.Proxy;
using Backdafuckup.Testing.Tape;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>A backup proxy serving its machine's tape devices once the console turns tape on for it.</summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task A_proxy_serves_its_tape_devices_only_while_tape_is_on_and_touches_none_before_a_scan()
    {
        var client = await SignedInClientAsync();
        await _factory!.Services.GetRequiredService<AgentSettingsStore>().SetServerUrlAsync("https://localhost/", Ct);
        var created = await Read<ProxyInstallDto>(client.PostAsJsonAsync("/api/proxies", new CreateProxyDto("win-proxy-1"), Ct));
        var enrolled = await Read<EnrollProxyResponseDto>(client.PostAsJsonAsync("/api/agent/proxies/enroll", new EnrollProxyRequestDto(created.Proxy.Id, created.InstallToken, "win-proxy-1"), Ct));
        var proxyId = created.Proxy.Id;
        var hostId = $"proxy:{proxyId:D}";

        // The proxy's machine has a library; the counting host shows whether anything touched it.
        var library = new FakeTapeLibrary(drives: 1, slots: 4, mailSlots: 1) { SerialPrefix = "PX", BecomingReadyPolls = 1 };
        library.AddCartridge("PXT000L9", 2 * TapeGiB);
        var devices = new CountingTapeHost(new FakeTapeHost(library));
        var tapeLog = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var role = new ProxyTapeRole(
            devices, ct => ConnectAgentSocketAsync(new Uri(_factory.Server.BaseAddress, ProxyAgentProtocol.TapePath(proxyId)), enrolled.AgentKey, ct), "the test server", "test", tapeLog.Enqueue)
        {
            MaxPause = TimeSpan.FromMilliseconds(300),
        };
        var agent = new ProxyAgentClient(
            new ProxyAgentSettings(_factory.Server.BaseAddress, proxyId, enrolled.AgentKey),
            new ProxyHostInfo("win-proxy-1.corp.example", null, null, ["10.26.16.92"], "0.3.0", null, Core.Proxies.ProxyPlatforms.Windows, HotAdd: false),
            new FileBlockDevices(), ConnectAgentSocketAsync, _ => { }, tape: role.SetAsync);
        async Task<ProxyDto> Proxy() => (await client.GetFromJsonAsync<List<ProxyDto>>("/api/proxies", Ct))!.Single(p => p.Id == proxyId);
        async Task<TapeHostDto?> Host() => (await client.GetFromJsonAsync<List<TapeHostDto>>("/api/tape/hosts", Ct))!.SingleOrDefault(h => h.Id == hostId);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = agent.RunAsync(stop.Token);
        try
        {
            // Off by default: the agent says it can, but opens no channel; the channel is refused; nothing is a tape host.
            await Until(async () => (await Proxy()).Online);
            Assert.Contains(ProxyAgentProtocol.CapabilityTape, (await Proxy()).Capabilities);
            Assert.False((await Proxy()).TapeEnabled);
            Assert.Null(await Host());
            await Assert.ThrowsAnyAsync<Exception>(() => ConnectAgentSocketAsync(new Uri(_factory.Server.BaseAddress, ProxyAgentProtocol.TapePath(proxyId)), enrolled.AgentKey, Ct));
            Assert.False(role.On);

            // On: the channel connects, the proxy is a tape host, and still no device was touched.
            Assert.True((await Read<ProxyDto>(client.PutAsJsonAsync($"/api/proxies/{proxyId}/tape", new SetProxyTapeDto(true), Ct))).TapeEnabled);
            await Until(async () => (await Host())?.Online == true);
            Assert.Equal("proxy win-proxy-1", (await Host())!.Name);
            Assert.True((await Proxy()).TapeConnected);
            Assert.Equal(0, devices.Touched);

            // A scan reaches the devices through the proxy; the library works like a tape agent's.
            var scan = await Read<TapeScanDto>(client.PostAsync($"/api/tape/hosts/{Uri.EscapeDataString(hostId)}/scan", null, Ct));
            Assert.True(devices.Touched > 0);
            var changer = Assert.Single(scan.Changers);
            var created2 = await Read<TapeLibraryDto>(client.PostAsJsonAsync(
                "/api/tape/libraries", new CreateTapeLibraryDto("Proxy library", hostId, changer.Changer.Serial, [new(changer.Drives[0].Serial!, changer.Drives[0].Element, null)]), Ct));
            Assert.Equal("proxy win-proxy-1", created2.HostName);
            var load = await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsJsonAsync($"/api/tape/libraries/{created2.Id}/actions", new TapeActionDto("load", "PXT000L9"), Ct))).SessionId);
            Assert.True(load.Session.State == "Succeeded", load.Session.Summary);

            // Off is refused while a library uses the proxy; without it, the channel closes and the host goes.
            Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync($"/api/proxies/{proxyId}/tape", new SetProxyTapeDto(false), Ct)).StatusCode);
            var unload = await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsJsonAsync($"/api/tape/libraries/{created2.Id}/actions", new TapeActionDto("unload"), Ct))).SessionId);
            Assert.True(unload.Session.State == "Succeeded", unload.Session.Summary);
            Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/tape/libraries/{created2.Id}", Ct)).StatusCode);
            Assert.False((await Read<ProxyDto>(client.PutAsJsonAsync($"/api/proxies/{proxyId}/tape", new SetProxyTapeDto(false), Ct))).TapeEnabled);
            await Until(() => Task.FromResult(!role.On));
            Assert.Null(await Host());
            Assert.False((await Proxy()).TapeConnected);
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }

    [Fact]
    public async Task A_proxy_connects_an_iscsi_tape_librarys_targets_only_with_tape_on_and_after_showing_the_commands()
    {
        var client = await SignedInClientAsync();
        await _factory!.Services.GetRequiredService<AgentSettingsStore>().SetServerUrlAsync("https://localhost/", Ct);
        var created = await Read<ProxyInstallDto>(client.PostAsJsonAsync("/api/proxies", new CreateProxyDto("vtl-proxy"), Ct));
        var enrolled = await Read<EnrollProxyResponseDto>(client.PostAsJsonAsync("/api/agent/proxies/enroll", new EnrollProxyRequestDto(created.Proxy.Id, created.InstallToken, "vtl-proxy"), Ct));
        var proxyId = created.Proxy.Id;
        var iscsi = new FakeTapeIscsi();
        await using var role = new ProxyTapeRole(
            new FakeTapeHost(new FakeTapeLibrary(drives: 1, slots: 2, mailSlots: 0)),
            ct => ConnectAgentSocketAsync(new Uri(_factory.Server.BaseAddress, ProxyAgentProtocol.TapePath(proxyId)), enrolled.AgentKey, ct), "the test server", "test", _ => { })
        {
            MaxPause = TimeSpan.FromMilliseconds(300),
        };
        var agent = new ProxyAgentClient(
            new ProxyAgentSettings(_factory.Server.BaseAddress, proxyId, enrolled.AgentKey), new ProxyHostInfo("vtl-proxy.corp.example", null, null, ["10.26.16.98"], "test", null),
            new FileBlockDevices(), ConnectAgentSocketAsync, _ => { }, tape: role.SetAsync, tapeIscsi: iscsi);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = agent.RunAsync(stop.Token);
        try
        {
            await Until(async () => (await client.GetFromJsonAsync<List<ProxyDto>>("/api/proxies", Ct))!.Single(p => p.Id == proxyId).Online);
            Assert.Contains(ProxyAgentProtocol.CapabilityTapeIscsi, (await client.GetFromJsonAsync<List<ProxyDto>>("/api/proxies", Ct))!.Single(p => p.Id == proxyId).Capabilities);

            // Tape off: refused before the proxy is asked.
            var off = await client.PostAsJsonAsync($"/api/proxies/{proxyId}/tape/iscsi/discover", new ProxyTapeIscsiDiscoverDto("192.0.2.10"), Ct);
            Assert.Equal(HttpStatusCode.Conflict, off.StatusCode);
            Assert.Contains("Tape is off for proxy vtl-proxy", await off.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
            Assert.Empty(iscsi.Calls);

            Assert.True((await Read<ProxyDto>(client.PutAsJsonAsync($"/api/proxies/{proxyId}/tape", new SetProxyTapeDto(true), Ct))).TapeEnabled);
            var targets = await Read<List<ProxyTapeIscsiTargetDto>>(client.PostAsJsonAsync($"/api/proxies/{proxyId}/tape/iscsi/discover", new ProxyTapeIscsiDiscoverDto("192.0.2.10"), Ct));
            Assert.Equal(["iqn.2025-01.example.vtl:lib2.changer", "iqn.2025-01.example.vtl:lib2.drive1"], targets.Select(t => t.Iqn).ToArray());
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/api/proxies/{proxyId}/tape/iscsi/connect", new ProxyTapeIscsiDto("192.0.2.10", [], false), Ct)).StatusCode);

            var dry = await Read<ProxyTapeIscsiResultDto>(client.PostAsJsonAsync($"/api/proxies/{proxyId}/tape/iscsi/connect",
                new ProxyTapeIscsiDto("192.0.2.10", [.. targets.Select(t => t.Iqn)], DryRun: true), Ct));
            Assert.True(dry.Succeeded);
            Assert.All(dry.Output, l => Assert.StartsWith("would run: ", l, StringComparison.Ordinal));
            Assert.Equal(["connect dry 192.0.2.10"], iscsi.Calls.Skip(1).ToArray());

            var done = await Read<ProxyTapeIscsiResultDto>(client.PostAsJsonAsync($"/api/proxies/{proxyId}/tape/iscsi/connect",
                new ProxyTapeIscsiDto("192.0.2.10", [.. targets.Select(t => t.Iqn)], DryRun: false), Ct));
            Assert.True(done.Succeeded);
            Assert.All(done.Targets, t => Assert.True(t.LoggedIn && t.AtBoot));
            var gone = await Read<ProxyTapeIscsiResultDto>(client.PostAsJsonAsync($"/api/proxies/{proxyId}/tape/iscsi/disconnect",
                new ProxyTapeIscsiDto("192.0.2.10", [.. targets.Select(t => t.Iqn)], DryRun: false), Ct));
            Assert.True(gone.Succeeded);
            Assert.All(gone.Targets, t => Assert.False(t.LoggedIn || t.AtBoot));
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }

    /// <summary>An iSCSI tape library's two targets, connected and disconnected in memory.</summary>
    private sealed class FakeTapeIscsi : ITapeIscsi
    {
        private readonly HashSet<string> _connected = [];

        public List<string> Calls { get; } = [];

        private IReadOnlyList<ProxyTapeIscsiTarget> Targets() =>
            [.. new[] { "iqn.2025-01.example.vtl:lib2.changer", "iqn.2025-01.example.vtl:lib2.drive1" }.Select(t => new ProxyTapeIscsiTarget(t, _connected.Contains(t), _connected.Contains(t)))];

        public Task<IReadOnlyList<ProxyTapeIscsiTarget>> DiscoverAsync(string portal, CancellationToken cancellationToken)
        {
            Calls.Add($"discover {portal}");
            return Task.FromResult(Targets());
        }

        public Task<ProxyTapeIscsiResult> ConnectAsync(string portal, IReadOnlyList<string> targets, bool dryRun, CancellationToken cancellationToken)
        {
            Calls.Add($"connect {(dryRun ? "dry " : string.Empty)}{portal}");
            if (!dryRun)
            {
                _connected.UnionWith(targets);
            }

            return Task.FromResult(new ProxyTapeIscsiResult(true, [.. targets.Select(t => $"{(dryRun ? "would run" : "run")}: iscsiadm -m node -T {t} -p {portal}:3260 --login")], Targets()));
        }

        public Task<ProxyTapeIscsiResult> DisconnectAsync(string portal, IReadOnlyList<string> targets, bool dryRun, CancellationToken cancellationToken)
        {
            Calls.Add($"disconnect {(dryRun ? "dry " : string.Empty)}{portal}");
            if (!dryRun)
            {
                _connected.ExceptWith(targets);
            }

            return Task.FromResult(new ProxyTapeIscsiResult(true, [.. targets.Select(t => $"run: iscsiadm -m node -T {t} -p {portal}:3260 --logout")], Targets()));
        }
    }

    /// <summary>A tape host that counts how often its devices are listed or opened.</summary>
    private sealed class CountingTapeHost(ITapeHost inner) : ITapeHost
    {
        private int _touched;

        public int Touched => _touched;

        public string Name => inner.Name;

        public Task<IReadOnlyList<ScsiDeviceInfo>> DiscoverAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _touched);
            return inner.DiscoverAsync(cancellationToken);
        }

        public Task<IScsiDevice> OpenAsync(string serial, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _touched);
            return inner.OpenAsync(serial, cancellationToken);
        }
    }
}
