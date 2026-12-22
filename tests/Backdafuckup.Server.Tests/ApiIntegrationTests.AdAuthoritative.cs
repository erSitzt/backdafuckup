using System.Net;
using System.Net.Http.Json;
using System.Text;
using Backdafuckup.Agent.Protocol;
using Backdafuckup.Agent.Tests;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Security;
using Backdafuckup.Testing;

namespace Backdafuckup.Server.Tests;

public sealed partial class ApiIntegrationTests
{
    /// <summary>
    /// An authoritative restore from the check to the exchanged database, through the real agent: only for administrators,
    /// only with the domain controller's name typed, and not from a restore point without the consistent copy.
    /// </summary>
    [Fact]
    public async Task An_ad_authoritative_restore_exchanges_the_database_of_the_domain_controller()
    {
        var client = await SignedInClientAsync();
        var (forest, sandbox, anna) = AuthoritativeForest("dc7-sandbox");
        var (explore, agentId) = await OpenAuthoritativeAsync(client, forest, sandbox, "dc7", ifm: true);
        var url = $"/api/ad/explores/{explore.Id}/authoritative";

        var check = await Read<AdAuthoritativeCheckResultDto>(client.PostAsJsonAsync(url + "/check", new AdAuthoritativeRequestDto([anna]), Ct));
        Assert.True(check.Possible, string.Join(" ", check.Checks.Where(c => c.State == AdCheckStates.Refused).Select(c => c.Text)));
        Assert.Equal(["selection", "partners", "same-dc", "age", "replication", "unreplicated", "space", "roles", "copy", "other-work"], check.Checks.Select(c => c.Id));
        Assert.Equal((1, 1, false), (check.Users, check.PasswordsBack, check.OnlyDc));
        Assert.Equal([InMemoryAdForest.Dc2], check.Partners);

        // A restore operator may restore objects the ordinary way, but not stop AD DS.
        var restorer = await ClientWithRoleAsync("ad-restorer", AppRoles.RestoreOperator);
        Assert.Equal(HttpStatusCode.Forbidden, (await restorer.PostAsJsonAsync(url + "/check", new AdAuthoritativeRequestDto([anna]), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await restorer.PostAsJsonAsync(url, new AdAuthoritativeRequestDto([anna], "dc1"), Ct)).StatusCode);

        foreach (var wrong in new[] { null, "dc2", "bdfu-lab.local" })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(url, new AdAuthoritativeRequestDto([anna], wrong), Ct)).StatusCode);
        }

        Assert.Empty(forest.Database.Steps);
        forest.Database.Before = step => forest.Now = DateTime.UtcNow;
        var started = await Read<StartedDto>(client.PostAsJsonAsync(url, new AdAuthoritativeRequestDto([anna], "DC1"), Ct));
        var session = await WaitForSessionAsync(client, started.SessionId);

        Assert.True(session.Session.State == "Succeeded", session.Session.Summary);
        Assert.StartsWith("1 object(s) restored authoritatively", session.Session.Summary, StringComparison.Ordinal);
        Assert.Equal("CN=Anna," + InMemoryAdForest.Domain, Assert.Single(session.Tasks).ObjectName);
        Assert.Equal("backup", forest.Database.Content);
        Assert.Contains($"restore object \"<GUID={anna:D}>\"", forest.Database.Commands!);
        Assert.Equal("1", forest.Partner.Find(anna)!.Text("pwdLastSet"));

        // Only the explore session's own copy is left.
        Assert.Equal([explore.Id.ToString("D")], Directory.GetDirectories(Path.Combine(sandbox, "C", "ProgramData", "backdafuckup", "ad")).Select(Path.GetFileName));
        Assert.Equal(["edb.log", "ntds.dit"], forest.Database.Left);
        Assert.NotEqual(Guid.Empty, agentId);
    }

    [Fact]
    public async Task An_ad_authoritative_restore_needs_the_consistent_copy_and_reports_a_failure_of_the_agent()
    {
        var client = await SignedInClientAsync();
        var (forest, sandbox, anna) = AuthoritativeForest("dc8-sandbox");
        var (explore, _) = await OpenAuthoritativeAsync(client, forest, sandbox, "dc8", ifm: false);
        var url = $"/api/ad/explores/{explore.Id}/authoritative";

        var check = await Read<AdAuthoritativeCheckResultDto>(client.PostAsJsonAsync(url + "/check", new AdAuthoritativeRequestDto([anna]), Ct));
        Assert.False(check.Possible);
        Assert.Equal("copy", Assert.Single(check.Checks, c => c.State == AdCheckStates.Refused).Id);
        var refused = await client.PostAsJsonAsync(url, new AdAuthoritativeRequestDto([anna], "dc1"), Ct);
        Assert.False(refused.IsSuccessStatusCode);
        Assert.Contains("consistent copy", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Empty(forest.Database.Steps);
    }

    [Fact]
    public async Task An_ad_authoritative_restore_that_fails_on_the_domain_controller_leaves_its_own_database()
    {
        var client = await SignedInClientAsync();
        var (forest, sandbox, anna) = AuthoritativeForest("dc9-sandbox");
        var (explore, _) = await OpenAuthoritativeAsync(client, forest, sandbox, "dc9", ifm: true);
        forest.Database.NtdsutilFindsNothing = true;

        var started = await Read<StartedDto>(client.PostAsJsonAsync($"/api/ad/explores/{explore.Id}/authoritative", new AdAuthoritativeRequestDto([anna], "dc1"), Ct));
        var session = await WaitForSessionAsync(client, started.SessionId);

        Assert.Equal("Failed", session.Session.State);
        Assert.Contains("runs with its own database again", session.Session.Summary, StringComparison.Ordinal);
        Assert.Equal("own", forest.Database.Content);
    }

    private (InMemoryAdForest Forest, string Sandbox, Guid Anna) AuthoritativeForest(string name)
    {
        var sandbox = Path.Combine(_root, name);
        var forest = new InMemoryAdForest(sandbox, (backup, live) => new FakeAdEnvironment(sandbox, backup, live, windowsSandbox: true)) { Now = DateTime.UtcNow };
        return (forest, sandbox, forest.Add("CN=Anna," + InMemoryAdForest.Domain, "user", "1", "2"));
    }

    private async Task<(AdExploreDto Explore, Guid AgentId)> OpenAuthoritativeAsync(HttpClient client, InMemoryAdForest forest, string sandbox, string vmName, bool ifm)
    {
        var dit = Encoding.UTF8.GetBytes("backup");
        var image = WindowsTestDisk.Create(
        [
            new WindowsTestDisk.Volume('C', 16, new Dictionary<string, byte[]>
            {
                ["Windows/NTDS/ntds.dit"] = dit,
                ["Windows/NTDS/edb.chk"] = Pattern(8192, 0x22),
                ["Windows/NTDS/edb.log"] = Pattern(65536, 0x11),
                ["ProgramData/backdafuckup/ad-ifm/Active Directory/ntds.dit"] = dit,
            }),
        ]);
        (Backdafuckup.Server.Data.AgentEntity Agent, CancellationTokenSource Stop, Task Running)? dc = null;
        var point = await BackUpImageAsync(client, vmName, image, async vm => dc = await StartAgentAsync(vm, new SandboxRestoreFileSystem(sandbox), ad: forest.Env, ifm: ifm));
        var account = await Read<WindowsCredentialDto>(client.PostAsJsonAsync("/api/credentials", new SaveWindowsCredentialDto(@"CORP\Administrator", "secret", null), Ct));
        var opened = await Read<AdExploreDto>(client.PostAsJsonAsync("/api/ad/explores", new OpenAdExploreDto(point.Id, dc!.Value.Agent.Id, account.Id), Ct));
        var explore = await WaitForExploreAsync(client, opened.Id);
        Assert.True(explore.State == AdExploreStates.Ready, explore.Error);
        return (explore, dc.Value.Agent.Id);
    }
}
