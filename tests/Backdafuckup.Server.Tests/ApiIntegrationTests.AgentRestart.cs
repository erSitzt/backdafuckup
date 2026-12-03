using System.Net;
using System.Net.Http.Json;
using Backdafuckup.Agent.Core;
using Backdafuckup.Agent.Protocol;
using Backdafuckup.Contracts;
using Backdafuckup.Proxy;
using Backdafuckup.Server.Agents;
using Backdafuckup.Server.Proxies;
using Backdafuckup.Testing.Proxy;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>Addresses that change while a proxy runs, and restarting proxy and guest agents from the console.</summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task A_proxy_reports_a_network_card_added_while_it_runs_and_restarts_on_request_unless_busy()
    {
        var client = await SignedInClientAsync();
        await _factory!.Services.GetRequiredService<AgentSettingsStore>().SetServerUrlAsync("https://localhost/", Ct);
        var created = await Read<ProxyInstallDto>(client.PostAsJsonAsync("/api/proxies", new CreateProxyDto("net-proxy"), Ct));
        var enrolled = await Read<EnrollProxyResponseDto>(client.PostAsJsonAsync("/api/agent/proxies/enroll", new EnrollProxyRequestDto(created.Proxy.Id, created.InstallToken, "net-proxy"), Ct));
        var proxyId = created.Proxy.Id;
        async Task<ProxyDto> Proxy() => (await client.GetFromJsonAsync<List<ProxyDto>>("/api/proxies", Ct))!.Single(p => p.Id == proxyId);

        // Not connected: nothing to restart.
        var offline = await client.PostAsync($"/api/proxies/{proxyId}/restart", null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, offline.StatusCode);
        Assert.Contains("is not connected", await offline.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        IReadOnlyList<string> addresses = ["10.26.16.95"];
        string? otherWork = null;
        var restarts = 0;
        var agent = new ProxyAgentClient(
            new ProxyAgentSettings(_factory.Server.BaseAddress, proxyId, enrolled.AgentKey),
            new ProxyHostInfo("net-proxy.corp.example", null, null, ["10.26.16.95"], "test", null, ReadNetwork: () => new ProxyHostNetwork(Volatile.Read(ref addresses), null)),
            new FileBlockDevices(), ConnectAgentSocketAsync, _ => { }, restart: () => Interlocked.Increment(ref restarts), otherWork: () => Volatile.Read(ref otherWork));

        var poll = ProxyAgents.NetworkPollInterval;
        ProxyAgents.NetworkPollInterval = TimeSpan.FromMilliseconds(200);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = agent.RunAsync(stop.Token);
        try
        {
            await Until(async () => (await Proxy()).Online);
            Assert.Equal(["10.26.16.95"], (await Proxy()).Addresses);

            // A card added on the machine: the console shows its address within the poll, without a reconnect.
            Volatile.Write(ref addresses, ["10.26.16.95", "192.0.2.15"]);
            await Until(async () => (await Proxy()).Addresses.Count == 2);
            Assert.Equal(["10.26.16.95", "192.0.2.15"], (await Proxy()).Addresses);

            // Busy: the agent refuses and says why; nothing restarts.
            Volatile.Write(ref otherWork, "a tape drive is in use");
            var refused = await client.PostAsync($"/api/proxies/{proxyId}/restart", null, Ct);
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Contains("a tape drive is in use", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
            await Task.Delay(TimeSpan.FromSeconds(1.5), Ct);
            Assert.Equal(0, Volatile.Read(ref restarts));

            // Idle: answered, then the agent ends (here: counted) a moment later.
            Volatile.Write(ref otherWork, null);
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/proxies/{proxyId}/restart", null, Ct)).StatusCode);
            await Until(() => Task.FromResult(Volatile.Read(ref restarts) == 1));
        }
        finally
        {
            ProxyAgents.NetworkPollInterval = poll;
            await stop.CancelAsync();
            await running;
        }
    }

    [Fact]
    public async Task A_guest_agent_restarts_on_request_but_not_while_a_vm_backup_holds_it()
    {
        var client = await SignedInClientAsync();
        var directory = Path.Combine(_root, "agent-restart");
        Directory.CreateDirectory(directory);
        var paths = new AgentPaths(directory);
        var secret = await _factory!.Services.GetRequiredService<AgentSettingsStore>().GetEnrollmentSecretAsync(Ct);
        var vmUuid = Guid.NewGuid().ToString();
        await File.WriteAllTextAsync(paths.ConfigFile, System.Text.Json.JsonSerializer.Serialize(
            new AgentConfig { ServerUrl = "https://localhost/", EnrollmentSecret = secret }, Backdafuckup.Agent.Core.AgentJson.Options), Ct);
        var runner = new AgentRunner(paths, new SimulatedHost(vmUuid), new SimulatedVss(), new AgentLog(paths.LogFile), _ => _factory.Server.CreateHandler(), TimeSpan.FromMilliseconds(200));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = Task.Run(() => runner.RunAsync(stop.Token), Ct);

        var agents = _factory.Services.GetRequiredService<AgentService>();
        var agent = await agents.WaitForVmAsync(vmUuid, TimeSpan.FromSeconds(30), Ct) ?? throw new TimeoutException("The agent did not come online.");
        var quiescer = new AgentQuiescer(_factory.Services.GetRequiredService<AgentRegistry>(), agents.Options, agent.Id, "agent on SQL01 (10.0.0.5)");

        // While a VM backup holds the guest frozen, the agent refuses and names it.
        await using (var freeze = await quiescer.FreezeAsync(new ListLog([]), Ct))
        {
            var refused = await client.PostAsync($"/api/agents/{agent.Id}/restart", null, Ct);
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Contains("a VM backup", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
            Assert.False(running.IsCompleted);
            await freeze.ThawAsync(snapshotTaken: true, Ct);
        }

        // Idle: answered, then the agent ends with the exit code its service restarts it on.
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"/api/agents/{agent.Id}/restart", null, Ct)).StatusCode);
        Assert.Equal(AgentProtocol.RestartExitCode, await running.WaitAsync(TimeSpan.FromSeconds(30), Ct));
    }
}
