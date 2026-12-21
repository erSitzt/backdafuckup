using System.Net;
using System.Net.Http.Json;
using Backdafuckup.Agent.Core;
using Backdafuckup.Agent.Protocol;
using Backdafuckup.Agent.Tests;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Security;
using Backdafuckup.Testing;

namespace Backdafuckup.Server.Tests;

public sealed partial class ApiIntegrationTests
{
    private const string DnsZoneDn = "DC=zone.example,CN=MicrosoftDNS,DC=DomainDnsZones," + AdDomain;

    [Fact]
    public async Task An_ad_explore_shows_dns_zones_and_restores_records_of_a_zone()
    {
        var client = await SignedInClientAsync();
        var image = WindowsTestDisk.Create([new WindowsTestDisk.Volume('C', 16, new Dictionary<string, byte[]> { ["Windows/NTDS/ntds.dit"] = Pattern(1 << 20, 0x5a) })]);
        var sandbox = Path.Combine(_root, "dc4-sandbox");
        var (backup, live) = DnsDirectories();
        var env = new FakeAdEnvironment(sandbox, backup, live, windowsSandbox: true);
        env.DnsSerials["zone.example"] = 30;
        (Backdafuckup.Server.Data.AgentEntity Agent, CancellationTokenSource Stop, Task Running)? dc = null;
        var point = await BackUpImageAsync(client, "dc4", image, async vm => dc = await StartAgentAsync(vm, new SandboxRestoreFileSystem(sandbox), ad: env));
        var account = await Read<WindowsCredentialDto>(client.PostAsJsonAsync("/api/credentials", new SaveWindowsCredentialDto(@"BDFU-LAB\Administrator", "secret", null), Ct));
        var opened = await Read<AdExploreDto>(client.PostAsJsonAsync("/api/ad/explores", new OpenAdExploreDto(point.Id, dc!.Value.Agent.Id, account.Id), Ct));
        var explore = await WaitForExploreAsync(client, opened.Id);
        Assert.True(explore.State == AdExploreStates.Ready, explore.Error);

        // The zones of every partition, a zone's settings, and its names with their records.
        var zone = Assert.Single((await client.GetFromJsonAsync<List<AdDnsZoneDto>>($"/api/ad/explores/{explore.Id}/dns/zones", Ct))!);
        Assert.Equal(("zone.example", AdDnsPartitions.Domain, AdObjectStates.Changed), (zone.Name, zone.Partition, zone.State));
        var view = (await client.GetFromJsonAsync<AdDnsZoneViewDto>($"/api/ad/explores/{explore.Id}/dns/zones/{zone.Guid}", Ct))!;
        var updates = view.Settings.Single(s => s.Changed);
        Assert.Equal(("Dynamic updates", "secure only", "none"), (updates.Name, updates.Backup, updates.Live));
        var page = await Read<AdDnsNamesPageDto>(client.PostAsJsonAsync($"/api/ad/explores/{explore.Id}/dns/zones/{zone.Guid}/names", new AdDnsNamesQueryDto(), Ct));
        Assert.Equal([("@", "unchanged"), ("host1", "unchanged"), ("multi", "changed"), ("gone1", "gone")], page.Names.Select(n => (n.Name, n.State)));
        var multi = page.Names.Single(n => n.Name == "multi");
        Assert.Equal(["both", "backup", "live"], multi.Records.Select(r => r.Where));
        var changed = await Read<AdDnsNamesPageDto>(client.PostAsJsonAsync($"/api/ad/explores/{explore.Id}/dns/zones/{zone.Guid}/names", new AdDnsNamesQueryDto(States: [AdObjectStates.Gone]), Ct));
        Assert.Equal(["gone1"], changed.Names.Select(n => n.Name));

        // A read-only user does not see the directory backup.
        var viewer = await ClientWithRoleAsync("dns-viewer", AppRoles.ReadOnly);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync($"/api/ad/explores/{explore.Id}/dns/zones", Ct)).StatusCode);

        // The preview, then the restore: the missing records added, the live-only one removed, the settings as in the backup.
        var request = new AdRestoreRequestDto([], ConfirmDomain: "bdfu-lab.local", Dns:
        [
            new AdDnsRestoreDto(zone.Guid, Settings: [updates.Id], Names:
            [
                new AdDnsNameRestoreDto("multi", Add: [multi.Records[1].Key], Remove: [multi.Records[2].Key]),
                new AdDnsNameRestoreDto("gone1", Add: [.. page.Names.Single(n => n.Name == "gone1").Records.Select(r => r.Key)]),
            ]),
        ]);
        var plan = await Read<AdRestorePlanDto>(client.PostAsJsonAsync($"/api/ad/explores/{explore.Id}/restore/plan", request, Ct));
        Assert.Equal([("dnsZone", "modify"), ("dnsNode", "modify"), ("dnsNode", "recreate")], plan.Items.Select(i => (i.ObjectClass, i.Action)));
        Assert.Contains(plan.Items[0].Steps, s => s.Text == "SOA serial 30 (DNS server) → 31");
        Assert.Empty(live.Writes);

        var restore = await Read<StartedDto>(client.PostAsJsonAsync($"/api/ad/explores/{explore.Id}/restore", request, Ct));
        var session = await WaitForSessionAsync(client, restore.SessionId);
        var log = (await client.GetFromJsonAsync<List<LogEntryDto>>($"/api/sessions/{restore.SessionId}/log", Ct))!.Select(l => l.Message).ToList();
        Assert.True(session.Session.State == "Succeeded", string.Join("\n", log));
        Assert.Contains("3 of 3 object(s) restored into DC1", session.Session.Summary, StringComparison.Ordinal);
        Assert.Contains(log, m => m.StartsWith("Restoring 1 DNS zone(s) of dc4", StringComparison.Ordinal) && !m.Contains("password", StringComparison.Ordinal));
        Assert.Contains(log, m => m.StartsWith($"modify DC=multi,{DnsZoneDn}: add A 192.0.2.22 (TTL 3600, static); remove A 192.0.2.23", StringComparison.Ordinal));
        Assert.Contains(log, m => m.StartsWith("reload zone.example", StringComparison.Ordinal));
        Assert.Equal(["zone.example"], env.Reloaded);
        Assert.Equal(["192.0.2.21", "192.0.2.22"], Records(live, "multi").Select(r => r.DataText));
        Assert.Equal(["192.0.2.30"], Records(live, "gone1").Select(r => r.DataText));
        Assert.Equal(31u, Records(live, "@").Single(r => r.Type == DnsRecordValue.SoaType).SoaSerial);

        await Ok(client.DeleteAsync($"/api/ad/explores/{explore.Id}", Ct));
        await dc.Value.Stop.CancelAsync();
        await dc.Value.Running;
    }

    private static List<DnsRecordValue> Records(InMemoryDirectory directory, string name) =>
        [.. directory.Find($"DC={name},{DnsZoneDn}", false)!.Values("dnsRecord").Select(v => DnsRecordValue.Parse((byte[])v))];

    /// <summary>A zone in DomainDnsZones: dynamic updates switched off live, one name changed, one gone.</summary>
    private static (InMemoryDirectory Backup, InMemoryDirectory Live) DnsDirectories()
    {
        var backup = new InMemoryDirectory("dc1.bdfu-lab.local:50000", AdDomain);
        var live = new InMemoryDirectory("dc1.bdfu-lab.local:389", AdDomain);
        var ids = new Dictionary<string, Guid>();
        Guid Id(string key) => ids.TryGetValue(key, out var id) ? id : ids[key] = Guid.NewGuid();
        static byte[] A(string address) =>
            new DnsRecordValue { Type = 1, Ttl = 3600, Serial = 5, Data = IPAddress.Parse(address).GetAddressBytes() }.ToBytes();
        static byte[] Be(uint value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];
        byte[] soa = new DnsRecordValue { Type = 6, Ttl = 3600, Serial = 12, Data = [.. Be(12), .. Be(900), .. Be(600), .. Be(86400), .. Be(3600), 1, 0, 0, 1, 0, 0] }.ToBytes();

        foreach (var directory in new[] { backup, live })
        {
            var isLive = directory == live;
            directory.Partitions.Add("DC=DomainDnsZones," + AdDomain);
            directory.Add(AdDomain, Id(AdDomain), ("objectClass", ["top", "domain", "domainDNS"]));
            foreach (var dn in new[] { "DC=DomainDnsZones," + AdDomain, "CN=MicrosoftDNS,DC=DomainDnsZones," + AdDomain })
            {
                directory.Add(dn, Id(dn), ("objectClass", ["top", "container"]));
            }

            directory.Add(DnsZoneDn, Id(DnsZoneDn), ("objectClass", ["top", "dnsZone"]),
                ("dnsProperty", [DnsPropertyValue.Build(0x01, [1, 0, 0, 0]), DnsPropertyValue.Build(0x02, [isLive ? (byte)0 : (byte)2])]));
            var names = new List<(string Name, object[] Records)> { ("@", [soa]), ("host1", [A("192.0.2.10")]), ("multi", isLive ? [A("192.0.2.21"), A("192.0.2.23")] : [A("192.0.2.21"), A("192.0.2.22")]) };
            if (!isLive)
            {
                names.Add(("gone1", [A("192.0.2.30")]));
            }

            foreach (var (name, records) in names)
            {
                directory.Add($"DC={name},{DnsZoneDn}", Id(name), ("objectClass", ["top", "dnsNode"]), ("dnsRecord", records));
            }
        }

        return (backup, live);
    }
}
