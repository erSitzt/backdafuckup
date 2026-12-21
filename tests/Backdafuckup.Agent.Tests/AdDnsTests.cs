using System.Net;
using System.Text;
using Backdafuckup.Agent.Core;
using Backdafuckup.Agent.Protocol;

namespace Backdafuckup.Agent.Tests;

/// <summary>Active Directory-integrated DNS: the codecs, reading zones and names of a backup, and restoring them.</summary>
public sealed class AdDnsTests : IDisposable
{
    private const string Domain = "DC=corp,DC=example";
    private const string DomainZones = "DC=DomainDnsZones," + Domain;
    private const string ForestZones = "DC=ForestDnsZones," + Domain;
    private const string DomainDns = "CN=MicrosoftDNS," + DomainZones;
    private const string ForestDns = "CN=MicrosoftDNS," + ForestZones;
    private const string LegacyDns = "CN=MicrosoftDNS,CN=System," + Domain;
    private const string Zone = "DC=corp.example," + DomainDns;
    private const string OldZone = "DC=old.example," + DomainDns;
    private const string GoneZone = "DC=gone.example," + ForestDns;
    private const string RootHints = "DC=RootDNSServers," + LegacyDns;
    private static readonly AdAccount Admin = new() { UserName = @"CORP\admin", Password = "secret" };
    private static readonly DateTime Now = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
    private static readonly uint Registered = DnsRecordValue.Hours(new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc));

    private readonly string _root = Path.Combine(Path.GetTempPath(), "bdfu-agent-tests", Guid.NewGuid().ToString("N"));
    private readonly InMemoryDirectory _backup = new("dc1.corp.example:50000", Domain);
    private readonly InMemoryDirectory _live = new("dc1.corp.example:389", Domain);
    private readonly FakeAdEnvironment _env;
    private readonly Dictionary<string, Guid> _ids = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _log = [];

    public AdDnsTests()
    {
        Directory.CreateDirectory(_root);
        _env = new FakeAdEnvironment(_root, _backup, _live);
        _env.DnsSerials["corp.example"] = 40;
        Seed();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void A_record_value_reads_as_the_specification_lays_it_out()
    {
        // [MS-DNSP] 2.3.2.2: length, type, version 5, rank 0xF0, flags, serial (LE), TTL (BE), reserved, timestamp (LE), data.
        byte[] value = [4, 0, 1, 0, 5, 0xF0, 0, 0, 7, 0, 0, 0, 0, 0, 0x0E, 0x10, 0, 0, 0, 0, 0x10, 0x27, 0, 0, 192, 0, 2, 10];
        var record = DnsRecordValue.Parse(value);

        Assert.Equal(1, record.Type);
        Assert.Equal(7u, record.Serial);
        Assert.Equal(3600u, record.Ttl);
        Assert.Equal(10000u, record.Timestamp);
        Assert.False(record.Static);
        Assert.Equal(new DateTime(1602, 2, 21, 16, 0, 0, DateTimeKind.Utc), record.TimestampUtc);
        Assert.Equal("A 192.0.2.10 (TTL 3600, dynamic)", record.Describe());
        Assert.Equal(value, record.ToBytes());

        // A service record: priority, weight and port big-endian, then the target as a counted name.
        var srv = DnsRecordValue.Parse(Record(33, [0, 0, 0, 100, 1, 0x85, .. Name("dc1.corp.example")]));
        Assert.Equal("SRV", srv.TypeName);
        Assert.Equal("0 100 389 dc1.corp.example", srv.DataText);
        Assert.Equal("\"hello world\" \"two\"", DnsRecordValue.Parse(Record(16, [11, .. Encoding.ASCII.GetBytes("hello world"), 3, .. Encoding.ASCII.GetBytes("two")])).DataText);
        Assert.Equal("2001:db8::10", DnsRecordValue.Parse(Record(28, IPAddress.Parse("2001:db8::10").GetAddressBytes())).DataText);
        Assert.Equal("10 mail.corp.example", DnsRecordValue.Parse(Record(15, [0, 10, .. Name("mail.corp.example")])).DataText);
        Assert.Equal("host1.corp.example", DnsRecordValue.Parse(Record(5, Name("host1.corp.example"))).DataText);

        // A type without a text form, and data that does not fit its type, show as hex.
        Assert.Equal("TYPE99", DnsRecordValue.Parse(Record(99, [0xab, 0xcd, 0xef])).TypeName);
        Assert.Equal("\\# 3 abcdef", DnsRecordValue.Parse(Record(99, [0xab, 0xcd, 0xef])).DataText);
        Assert.Equal("\\# 3 c00002", DnsRecordValue.Parse(Record(1, [192, 0, 2])).DataText);

        Assert.Throws<FormatException>(() => DnsRecordValue.Parse([4, 0, 1, 0]));
        Assert.Throws<FormatException>(() => DnsRecordValue.Parse([.. value[..24], 192]));
        Assert.Null(DnsRecordValue.TryParse("not bytes"));
    }

    [Fact]
    public void An_soa_record_is_one_per_zone_and_compared_without_its_serial()
    {
        var soa = DnsRecordValue.Parse(Soa(20));
        Assert.Equal("6", soa.Key);
        Assert.Equal(20u, soa.SoaSerial);
        Assert.Equal("dc1.corp.example hostmaster.corp.example 20 900 600 86400 3600", soa.DataText);
        Assert.True(soa.SameAs(DnsRecordValue.Parse(Soa(41))));

        var raised = soa.With(41, 0);
        Assert.Equal(41u, raised.Serial);
        Assert.Equal(41u, raised.SoaSerial);
        Assert.Equal(20u, soa.SoaSerial);

        // Other records keep their data: the same record is the same type and data, with the same TTL and kind.
        var a = DnsRecordValue.Parse(A("192.0.2.10"));
        Assert.Equal(a.Data, a.With(41, Registered).Data);
        Assert.False(a.SameAs(DnsRecordValue.Parse(A("192.0.2.10", ttl: 600))));
        Assert.False(a.SameAs(DnsRecordValue.Parse(A("192.0.2.10", timestamp: Registered))));
        Assert.True(DnsRecordValue.Parse(A("192.0.2.10", timestamp: Registered)).SameAs(DnsRecordValue.Parse(A("192.0.2.10", timestamp: Registered + 24))));

        var tombstone = DnsRecordValue.Tombstone(9, Now);
        Assert.Equal(DnsRecordValue.TombstoneType, tombstone.Type);
        Assert.Equal("deleted 2026-12-21 10:00 UTC", tombstone.DataText);
    }

    [Fact]
    public void A_zone_setting_reads_by_id_and_keeps_the_bytes_after_its_data()
    {
        var value = Setting(0x02, (byte)2);
        Assert.Equal(25, value.Length);
        var setting = DnsPropertyValue.Parse(value);
        Assert.Equal(2u, setting.Id);
        Assert.Equal([2], setting.Data);
        Assert.Same(value, setting.Raw);
        Assert.Equal("Dynamic updates", setting.Name);
        Assert.Equal("secure only", setting.Text);

        Assert.Equal("primary", DnsPropertyValue.Parse(Setting(0x01, 1u)).Text);
        Assert.Equal("7 day(s)", DnsPropertyValue.Parse(Setting(0x10, 168u)).Text);
        Assert.Equal("off", DnsPropertyValue.Parse(Setting(0x40, 0u)).Text);
        Assert.Equal("192.0.2.1, 192.0.2.2", DnsPropertyValue.Parse(DnsPropertyValue.Build(0x81, [2, 0, 0, 0, 192, 0, 2, 1, 192, 0, 2, 2])).Text);
        Assert.Equal("(empty)", DnsPropertyValue.Parse(DnsPropertyValue.Build(0x92, [])).Text);
        Assert.Equal("Property 0x123", DnsPropertyValue.Parse(DnsPropertyValue.Build(0x123, [1])).Name);

        // Times: the secure time in seconds since 1601, the scavenging time in hours since 1601 (as read on a lab DC).
        var secure = (ulong)(new DateTime(2026, 12, 21, 9, 55, 0, DateTimeKind.Utc) - new DateTime(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
        Assert.Equal("Secure time: 2026-12-21 09:55 UTC", Describe(DnsPropertyValue.Build(0x08, BitConverter.GetBytes(secure))));
        Assert.Equal("Can be scavenged after: 2026-12-28 09:00 UTC", Describe(Setting(0x12, DnsRecordValue.Hours(new DateTime(2026, 12, 28, 9, 0, 0, DateTimeKind.Utc)))));
        Assert.Throws<FormatException>(() => DnsPropertyValue.Parse([1, 0, 0, 0]));
    }

    [Fact]
    public void An_soa_query_asks_for_the_zone_and_reads_the_serial_of_the_answer()
    {
        var query = DnsSoaQuery.Build("corp.example", 0x1234);
        Assert.Equal([0x12, 0x34, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 4, .. "corp"u8, 7, .. "example"u8, 0, 0, 6, 0, 1], query);

        // The answer repeats the question and points back to its name (compression); the serial follows the two names.
        byte[] answer =
        [
            0x12, 0x34, 0x85, 0x80, 0, 1, 0, 1, 0, 0, 0, 0, .. query[12..],
            0xC0, 12, 0, 6, 0, 1, 0, 0, 0x0E, 0x10, 0, 33, 3, .. "dc1"u8, 0xC0, 12, 4, .. "host"u8, 0xC0, 12, 0, 0, 0, 41, 0, 0, 3, 0x84, 0, 0, 2, 0x58, 0, 1, 0x51, 0x80, 0, 0, 0x0E, 0x10,
        ];
        Assert.Equal(41u, DnsSoaQuery.Serial(answer, 0x1234));
        Assert.Null(DnsSoaQuery.Serial(answer, 0x4321));

        // Refused (rcode 5): the server does not answer for the zone.
        byte[] refused = [0x12, 0x34, 0x81, 0x85, 0, 1, 0, 0, 0, 0, 0, 0, .. query[12..]];
        Assert.Null(DnsSoaQuery.Serial(refused, 0x1234));

        // Cut off in the answer: no serial, no exception.
        Assert.Null(DnsSoaQuery.Serial(answer[..^18], 0x1234));
        Assert.Null(DnsSoaQuery.Serial(answer[..40], 0x1234));

        // The root zone is the empty name; a name with an empty label is none to ask for.
        Assert.Equal([0x12, 0x34, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 6, 0, 1], DnsSoaQuery.Build(".", 0x1234));
        Assert.Throws<ArgumentException>(() => DnsSoaQuery.Build("..TrustAnchors", 0x1234));
    }

    [Fact]
    public void Names_in_a_records_data_are_the_same_whatever_their_case()
    {
        var backup = DnsRecordValue.Parse(Record(12, Name("PC01.corp.example")));
        var live = DnsRecordValue.Parse(Record(12, Name("pc01.corp.example")));
        Assert.Equal(backup.Key, live.Key);
        Assert.True(backup.SameAs(live));

        // The port of an SRV record is not part of a name.
        var srv = DnsRecordValue.Parse(Record(33, [0, 0, 0, 100, 0, 0x41, .. Name("dc1.corp.example")]));
        var other = DnsRecordValue.Parse(Record(33, [0, 0, 0, 100, 0, 0x61, .. Name("DC1.corp.example")]));
        Assert.NotEqual(srv.Key, other.Key);
        Assert.NotEqual(DnsRecordValue.Parse(A("192.0.2.65")).Key, DnsRecordValue.Parse(A("192.0.2.97")).Key);
    }

    [Fact]
    public void The_zones_of_every_partition_are_listed_with_their_live_state()
    {
        var zones = Dns().Zones();

        Assert.Equal(["corp.example", "old.example", "gone.example", "RootDNSServers"], zones.Select(z => z.Name));
        var corp = zones[0];
        Assert.Equal((AdDnsPartitions.Domain, DomainZones, AdObjectStates.Changed, Zone), (corp.Partition, corp.NamingContext, corp.State, corp.LiveDn));
        Assert.Equal(_ids[Zone], corp.Guid);
        Assert.Equal(AdObjectStates.Deleted, zones[1].State);
        Assert.Contains("CN=Deleted Objects," + DomainZones, zones[1].LiveDn, StringComparison.Ordinal);
        Assert.Equal((AdDnsPartitions.Forest, AdObjectStates.Gone), (zones[2].Partition, zones[2].State));
        Assert.Null(zones[2].LiveDn);
        Assert.Equal((AdDnsPartitions.Legacy, AdObjectStates.Unchanged, true), (zones[3].Partition, zones[3].State, zones[3].RootHints));
        Assert.All(zones, z => Assert.Null(z.Unavailable));
        Assert.All(zones, z => Assert.Null(z.LiveElsewhere));
    }

    [Fact]
    public void A_zone_in_a_partition_the_dc_does_not_hold_is_unavailable_and_not_restored()
    {
        _live.Partitions.Remove(ForestZones);

        var gone = Assert.Single(Dns().Zones(), z => z.Name == "gone.example");
        Assert.Equal(AdObjectStates.Gone, gone.State);
        Assert.Equal($"The DC dc1.corp.example:389 does not hold the naming context {ForestZones}: open the backup on a DC that is a DNS server for this zone.", gone.Unavailable);

        var item = Assert.Single(Restorer().Run(Request(new AdDnsChoice { Zone = _ids[GoneZone], Restore = true }), write: true, _log.Add));
        Assert.Equal(AdRestoreOutcomes.Skipped, item.Outcome);
        Assert.Equal(gone.Unavailable, item.Reason);
        Assert.Empty(_live.Writes);
    }

    [Fact]
    public void A_deleted_zone_whose_name_is_live_in_another_partition_is_not_restored_beside_it()
    {
        _live.Add("DC=gone.example," + DomainDns, Guid.NewGuid(), ("objectClass", ["top", "dnsZone"]));

        var gone = Assert.Single(Dns().Zones(), z => z.Name == "gone.example");
        Assert.Equal("DC=gone.example," + DomainDns, gone.LiveElsewhere);

        var item = Assert.Single(Restorer().Run(Request(new AdDnsChoice { Zone = _ids[GoneZone], Restore = true }), write: true, _log.Add));
        Assert.Equal(AdRestoreOutcomes.Skipped, item.Outcome);
        Assert.Contains("live in another partition (DC=gone.example," + DomainDns, item.Reason, StringComparison.Ordinal);
        Assert.Empty(_live.Writes);
    }

    [Fact]
    public void A_zones_settings_are_compared_by_id()
    {
        var view = Dns().Zone(_ids[Zone]);

        Assert.Equal("corp.example", view.Zone.Name);
        Assert.Equal([0x01u, 0x02u, 0x40u], view.Settings.Select(s => s.Id));
        var updates = view.Settings[1];
        Assert.Equal(("Dynamic updates", "secure only", "nonsecure and secure", true), (updates.Name, updates.Backup, updates.Live, updates.Changed));
        Assert.Equal(("primary", "primary", false), (view.Settings[0].Backup, view.Settings[0].Live, view.Settings[0].Changed));

        // A gone zone has no live side.
        var gone = Dns().Zone(_ids[GoneZone]);
        Assert.All(gone.Settings, s => Assert.Equal((null, false), (s.Live, s.Changed)));
        Assert.Throws<AdDirectoryException>(() => Dns().Zone(Guid.NewGuid()));
    }

    [Fact]
    public void A_zones_names_show_their_records_in_the_backup_and_live()
    {
        var (names, cookie, scanned) = Dns().Names(_ids[Zone], null, [], 100, null);

        // "empty" was tombstoned already in the backup: it has no records to restore.
        Assert.Equal(["@", "host1", "ttl1", "multi", "dyn1", "del1", "gone1"], names.Select(n => n.Name));
        Assert.Null(cookie);
        Assert.Equal(8, scanned);
        Assert.Equal(AdObjectStates.Unchanged, Name(names, "@").State);
        Assert.Equal(["SOA", "NS"], Name(names, "@").Records.Select(r => r.Type));
        Assert.Equal("dc1.corp.example hostmaster.corp.example 20 900 600 86400 3600", Name(names, "@").Records[0].Data);
        Assert.Equal(AdObjectStates.Unchanged, Name(names, "host1").State);

        var ttl = Assert.Single(Name(names, "ttl1").Records);
        Assert.Equal(AdObjectStates.Changed, Name(names, "ttl1").State);
        Assert.Equal((AdDnsRecordPlaces.Both, true, 3600u, 600u), (ttl.Where, ttl.Changed, ttl.BackupTtl, ttl.LiveTtl));

        var multi = Name(names, "multi");
        Assert.Equal(AdObjectStates.Changed, multi.State);
        Assert.Equal([("192.0.2.21", AdDnsRecordPlaces.Both), ("192.0.2.22", AdDnsRecordPlaces.Backup), ("192.0.2.23", AdDnsRecordPlaces.Live)],
            multi.Records.Select(r => (r.Data, r.Where)));
        Assert.Equal(Key("192.0.2.22"), multi.Records[1].Key);

        var dyn = Name(names, "dyn1");
        Assert.Equal((AdObjectStates.Deleted, true), (dyn.State, dyn.Tombstoned));
        var dynamic = Assert.Single(dyn.Records);
        Assert.Equal((AdDnsRecordPlaces.Backup, false, 1200u), (dynamic.Where, dynamic.BackupStatic, dynamic.BackupTtl));
        Assert.Equal(new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc), dynamic.BackupTimestamp);

        var deleted = Name(names, "del1");
        Assert.Equal((AdObjectStates.Deleted, false), (deleted.State, deleted.Tombstoned));
        Assert.Contains("CN=Deleted Objects," + DomainZones, deleted.LiveDn, StringComparison.Ordinal);
        Assert.Equal((AdObjectStates.Gone, null), (Name(names, "gone1").State, Name(names, "gone1").LiveDn));

        // Search text, state filter and paging.
        Assert.Equal(["multi"], Dns().Names(_ids[Zone], "ult", [], 100, null).Names.Select(n => n.Name));
        Assert.Equal(["dyn1", "del1"], Dns().Names(_ids[Zone], null, [AdObjectStates.Deleted], 100, null).Names.Select(n => n.Name));
        var first = Dns().Names(_ids[Zone], null, [], 3, null);
        Assert.Equal((3, 3), (first.Names.Count, first.Scanned));
        Assert.NotNull(first.Cookie);
        Assert.Equal(["multi", "dyn1", "del1"], Dns().Names(_ids[Zone], null, [], 3, first.Cookie).Names.Select(n => n.Name));
    }

    [Fact]
    public void A_name_is_matched_by_its_name_when_the_dns_server_created_it_anew()
    {
        // host1 was deleted and registered again: a new object of the same name.
        var live = _live.Find("DC=host1," + Zone, false)!;
        _live.Records.Remove(live);
        _live.Add("DC=host1," + Zone, Guid.NewGuid(), ("objectClass", ["top", "dnsNode"]), ("dnsRecord", [A("192.0.2.10")]));

        var host = Name(Dns().Names(_ids[Zone], "host1", [], 100, null).Names, "host1");
        Assert.Equal((AdObjectStates.Unchanged, "DC=host1," + Zone), (host.State, host.LiveDn));
    }

    [Fact]
    public void A_plan_lists_the_record_writes_and_the_serial_and_writes_nothing()
    {
        var items = Restorer().Run(Request(Names()), write: false, _log.Add);

        Assert.Empty(_live.Writes);
        Assert.Empty(_env.Reloaded);
        Assert.Empty(_log);
        Assert.All(items, i => Assert.Equal(AdRestoreOutcomes.Planned, i.Outcome));

        var zone = Item(items, Zone);
        Assert.Equal(("dnsZone", AdRestoreActions.Modify, AdObjectStates.Changed), (zone.ObjectClass, zone.Action, zone.State));
        Assert.Equal([("modify", "DC=@," + Zone, "SOA serial 40 (DNS server) → 41"), ("reload", "corp.example", "the DNS server on dc1.bdfu-lab.local reads the zone from the directory")],
            zone.Steps.Select(s => (s.Operation, s.Target, s.Text)));

        var multi = Item(items, "DC=multi," + Zone);
        Assert.Equal(("dnsNode", AdRestoreActions.Modify), (multi.ObjectClass, multi.Action));
        Assert.Equal(("modify", "DC=multi," + Zone, "add A 192.0.2.22 (TTL 3600, static); remove A 192.0.2.23 (TTL 3600, static)"), Single(multi));
        Assert.Equal(("modify", "DC=ttl1," + Zone, "replace A 192.0.2.50 (TTL 3600, static)"), Single(Item(items, "DC=ttl1," + Zone)));
        Assert.Equal(("modify", "DC=dyn1," + Zone, "add A 192.0.2.11 (TTL 1200, dynamic); no longer tombstoned"), Single(Item(items, "DC=dyn1," + Zone)));

        var deleted = Item(items, "DC=del1," + Zone);
        Assert.Equal(AdRestoreActions.Reanimate, deleted.Action);
        Assert.Equal([("reanimate", $"back from Deleted Objects to DC=del1,{Zone}"), ("modify", "add A 192.0.2.40 (TTL 3600, static)")], deleted.Steps.Select(s => (s.Operation, s.Text)));

        var gone = Item(items, "DC=gone1," + Zone);
        Assert.Equal(AdRestoreActions.Recreate, gone.Action);
        Assert.Equal(("add", "DC=gone1," + Zone, "new name gone1: add A 192.0.2.30 (TTL 3600, static)"), Single(gone));
    }

    [Fact]
    public void A_restore_writes_the_chosen_records_with_the_next_serial_and_the_dns_server_reads_the_zone()
    {
        var items = Restorer().Run(Request(Names()), write: true, _log.Add);

        Assert.All(items, i => Assert.Equal(AdRestoreOutcomes.Done, i.Outcome));
        Assert.All(items.SelectMany(i => i.Steps), s => Assert.True(s.Done));

        // The kept live record stays as it was; the restored one gets the serial and stays static.
        Assert.Equal([("192.0.2.21", 5u, 0u), ("192.0.2.22", 41u, 0u)], Records("multi").Select(r => (r.DataText, r.Serial, r.Timestamp)));
        Assert.Equal([(3600u, 41u)], Records("ttl1").Select(r => (r.Ttl, r.Serial)));

        // A dynamic record comes back with the current time, so it lives a whole aging interval.
        var dynamic = Assert.Single(Records("dyn1"));
        Assert.Equal(("192.0.2.11", 1200u, DnsRecordValue.Hours(Now), 41u), (dynamic.DataText, dynamic.Ttl, dynamic.Timestamp, dynamic.Serial));
        Assert.Equal("FALSE", _live.Find("DC=dyn1," + Zone, false)!.Text("dNSTombstoned"));

        // The deleted name is back with its objectGUID; the gone one is new.
        var del = _live.Find("DC=del1," + Zone, false)!;
        Assert.Equal(_ids["DC=del1," + Zone], del.Guid);
        Assert.Equal(["192.0.2.40"], Records("del1").Select(r => r.DataText));
        Assert.Equal(["192.0.2.30"], Records("gone1").Select(r => r.DataText));
        Assert.Equal("dnsNode", _live.Find("DC=gone1," + Zone, false)!.ObjectClass);

        // Not chosen: untouched.
        Assert.Equal(["192.0.2.60"], Records("newlive").Select(r => r.DataText));

        // The SOA has the DNS server's serial + 1, and the server read the zone at once.
        var apex = Records("@");
        Assert.Equal(("SOA", 41u, 41u), (apex[0].TypeName, apex[0].Serial, apex[0].SoaSerial!.Value));
        Assert.Equal(("NS", 5u), (apex[1].TypeName, apex[1].Serial));
        Assert.Equal(["corp.example"], _env.Reloaded);
        Assert.Contains("reload corp.example: the DNS server on dc1.bdfu-lab.local reads the zone from the directory", _log);
        Assert.Contains($"modify DC=multi,{Zone}: add A 192.0.2.22 (TTL 3600, static); remove A 192.0.2.23 (TTL 3600, static)", _log);
    }

    [Fact]
    public void By_default_the_live_records_stay_beside_the_restored_ones()
    {
        var choice = new AdDnsChoice { Zone = _ids[Zone], Names = [new AdDnsNameChoice { Name = "multi", Add = [Key("192.0.2.22")] }] };

        Restorer().Run(Request(choice), write: true, _log.Add);

        Assert.Equal(["192.0.2.21", "192.0.2.23", "192.0.2.22"], Records("multi").Select(r => r.DataText));
    }

    [Fact]
    public void Only_live_only_records_are_removed()
    {
        var choice = new AdDnsChoice { Zone = _ids[Zone], Names = [new AdDnsNameChoice { Name = "multi", Remove = [Key("192.0.2.21"), Key("192.0.2.23")] }] };

        var item = Item(Restorer().Run(Request(choice), write: true, _log.Add), "DC=multi," + Zone);

        // .21 is in the backup too: it stays.
        Assert.Equal("remove A 192.0.2.23 (TTL 3600, static)", item.Steps.Single().Text);
        Assert.Equal(["192.0.2.21"], Records("multi").Select(r => r.DataText));
    }

    [Fact]
    public void A_name_whose_records_are_all_removed_is_tombstoned_as_the_dns_server_does()
    {
        _live.Find("DC=multi," + Zone, false)!.Attributes["dnsRecord"] = [A("192.0.2.23")];
        var choice = new AdDnsChoice { Zone = _ids[Zone], Names = [new AdDnsNameChoice { Name = "multi", Remove = [Key("192.0.2.23")] }] };

        var item = Item(Restorer().Run(Request(choice), write: true, _log.Add), "DC=multi," + Zone);

        Assert.Equal("remove A 192.0.2.23 (TTL 3600, static); no records left: tombstoned", item.Steps.Single().Text);
        var tombstone = Assert.Single(Records("multi"));
        Assert.Equal((DnsRecordValue.TombstoneType, 41u, "deleted 2026-12-21 10:00 UTC"), (tombstone.Type, tombstone.Serial, tombstone.DataText));
        Assert.Equal("TRUE", _live.Find("DC=multi," + Zone, false)!.Text("dNSTombstoned"));
    }

    [Fact]
    public void Nothing_is_written_for_records_that_are_as_in_the_backup()
    {
        var choice = new AdDnsChoice { Zone = _ids[Zone], Names = [new AdDnsNameChoice { Name = "host1", Add = [Key("192.0.2.10")] }, new AdDnsNameChoice { Name = "nosuch", Add = ["1:00"] }] };

        var items = Restorer().Run(Request(choice), write: true, _log.Add);

        Assert.Empty(_live.Writes);
        Assert.Empty(_env.Reloaded);
        Assert.Equal(AdRestoreOutcomes.Skipped, Item(items, "DC=host1," + Zone).Outcome);
        Assert.Equal("The backup has no name 'nosuch' with records in zone corp.example.", Item(items, "nosuch").Reason);
        Assert.Equal(AdRestoreOutcomes.Skipped, Item(items, Zone).Outcome);
    }

    [Fact]
    public void Chosen_settings_are_written_as_in_the_backup()
    {
        var choice = new AdDnsChoice { Zone = _ids[Zone], Settings = [0x01, 0x02] };

        var zone = Item(Restorer().Run(Request(choice), write: true, _log.Add), Zone);

        Assert.Equal(AdRestoreOutcomes.Done, zone.Outcome);
        Assert.Equal([("modify", "Dynamic updates: nonsecure and secure → secure only"), ("reload", "the DNS server on dc1.bdfu-lab.local reads the zone from the directory")],
            zone.Steps.Select(s => (s.Operation, s.Text)));
        var settings = AdDns.Settings(_live.Find(Zone, false)!);
        Assert.Equal([(0x01u, "primary"), (0x40u, "off"), (0x02u, "secure only")], settings.Select(s => (s.Id, s.Text)));
        Assert.Equal(["corp.example"], _env.Reloaded);
    }

    [Fact]
    public void A_failed_reload_is_a_warning_the_dns_server_reads_the_change_later()
    {
        _env.ReloadFails = "dnscmd /zoneupdatefromds corp.example ended with exit code 9601: zone does not exist";
        var choice = new AdDnsChoice { Zone = _ids[Zone], Names = [new AdDnsNameChoice { Name = "gone1", Add = [Key("192.0.2.30")] }] };

        var zone = Item(Restorer().Run(Request(choice), write: true, _log.Add), Zone);

        Assert.Equal(AdRestoreOutcomes.Done, zone.Outcome);
        Assert.Contains("did not read zone corp.example from the directory now (dnscmd /zoneupdatefromds corp.example ended with exit code 9601", Assert.Single(zone.Warnings), StringComparison.Ordinal);
        Assert.False(zone.Steps.Single(s => s.Operation == "reload").Done);
    }

    [Fact]
    public void Without_an_answer_from_the_dns_server_the_serial_follows_the_directorys()
    {
        _env.DnsSerials.Clear();
        var choice = new AdDnsChoice { Zone = _ids[Zone], Names = [new AdDnsNameChoice { Name = "gone1", Add = [Key("192.0.2.30")] }] };

        var zone = Item(Restorer().Run(Request(choice), write: false, _log.Add), Zone);

        Assert.Equal("SOA serial 20 → 21", zone.Steps[0].Text);
        Assert.Contains("did not answer a query for the serial of zone corp.example", Assert.Single(zone.Warnings), StringComparison.Ordinal);
    }

    [Fact]
    public void Live_values_the_agent_cannot_read_are_kept()
    {
        byte[] unknown = [1, 2, 3];
        _live.Find("DC=multi," + Zone, false)!.Attributes["dnsRecord"] = [A("192.0.2.21"), A("192.0.2.23"), unknown];
        _live.Find(Zone, false)!.Attributes["dnsProperty"] = [.. _live.Find(Zone, false)!.Values("dnsProperty"), unknown];
        var choice = new AdDnsChoice { Zone = _ids[Zone], Settings = [0x02], Names = [new AdDnsNameChoice { Name = "multi", Add = [Key("192.0.2.22")], Remove = [Key("192.0.2.23")] }] };

        Restorer().Run(Request(choice), write: true, _log.Add);

        Assert.Contains(_live.Find("DC=multi," + Zone, false)!.Values("dnsRecord"), v => v is byte[] b && b.SequenceEqual(unknown));
        Assert.Contains(_live.Find(Zone, false)!.Values("dnsProperty"), v => v is byte[] b && b.SequenceEqual(unknown));
        Assert.Equal(["secure only"], AdDns.Settings(_live.Find(Zone, false)!).Where(p => p.Id == 2).Select(p => p.Text));
    }

    [Fact]
    public void Without_the_recycle_bin_a_deleted_name_is_reanimated_not_created_anew()
    {
        // Without the Recycle Bin a deletion leaves a tombstone, which carries isRecycled too.
        var deleted = _live.Find(_ids["DC=del1," + Zone])!;
        deleted.Attributes["isRecycled"] = ["TRUE"];
        var choice = new AdDnsChoice { Zone = _ids[Zone], Names = [new AdDnsNameChoice { Name = "del1", Add = [Key("192.0.2.40")] }] };

        var item = Item(new AdDnsRestorer(new AdDns(_backup, _live, recycleBin: false), _env, () => Now).Run(Request(choice), write: true, _log.Add), "DC=del1," + Zone);

        Assert.Equal((AdRestoreActions.Reanimate, AdRestoreOutcomes.Done), (item.Action, item.Outcome));
        Assert.Equal(_ids["DC=del1," + Zone], _live.Find("DC=del1," + Zone, false)!.Guid);
    }

    [Fact]
    public void A_restored_apex_brings_the_new_serial_with_its_soa()
    {
        var apex = _live.Find("DC=@," + Zone, false)!;
        apex.Attributes["dnsRecord"] = [DnsRecordValue.Tombstone(19, Now.AddDays(-1)).ToBytes()];
        apex.Attributes["dNSTombstoned"] = ["TRUE"];
        var choice = new AdDnsChoice { Zone = _ids[Zone], Names = [new AdDnsNameChoice { Name = "@", Add = ["6", DnsRecordValue.Parse(Record(2, Name("dc1.corp.example"))).Key] }] };

        var plan = Restorer().Run(Request(choice), write: false, _log.Add);
        Assert.Empty(Item(plan, Zone).Warnings);
        Assert.Equal(["reload"], Item(plan, Zone).Steps.Select(s => s.Operation));

        Restorer().Run(Request(choice), write: true, _log.Add);
        Assert.Equal(41u, Records("@").Single(r => r.Type == DnsRecordValue.SoaType).SoaSerial);
    }

    [Fact]
    public void A_deleted_zone_comes_back_with_its_settings_and_names()
    {
        var items = Restorer().Run(Request(new AdDnsChoice { Zone = _ids[OldZone], Restore = true }), write: true, _log.Add);

        var zone = Item(items, OldZone);
        Assert.Equal((AdRestoreActions.Reanimate, AdRestoreOutcomes.Done, OldZone), (zone.Action, zone.Outcome, zone.LiveDn));
        Assert.Equal(["reanimate", "modify"], zone.Steps.Select(s => s.Operation));
        Assert.Equal("The DNS server on dc1.bdfu-lab.local loads the restored zone old.example at its next poll of the directory (every 3 minutes by default).", Assert.Single(zone.Warnings));
        Assert.Empty(_env.Reloaded);

        var live = _live.Find(OldZone, false)!;
        Assert.Equal(_ids[OldZone], live.Guid);
        Assert.Equal(["secure only"], AdDns.Settings(live).Where(s => s.Id == 2).Select(s => s.Text));
        Assert.All(items.Skip(1), i => Assert.Equal(AdRestoreActions.Reanimate, i.Action));
        Assert.Equal(_ids["DC=www," + OldZone], _live.Find("DC=www," + OldZone, false)!.Guid);
        Assert.Equal([("192.0.2.70", 8u)], Records("www", OldZone).Select(r => (r.DataText, r.Serial)));
        Assert.Equal(8u, Records("@", OldZone).Single(r => r.Type == DnsRecordValue.SoaType).SoaSerial);

        // Only when chosen: a deleted zone is not restored by its names alone.
        var again = Restorer().Run(Request(new AdDnsChoice { Zone = _ids[GoneZone] }), write: true, _log.Add);
        Assert.Contains("The zone is gone in dc1.corp.example:389: choose to restore the whole zone.", Assert.Single(again).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_gone_zone_is_created_anew_with_its_settings_and_names()
    {
        var items = Restorer().Run(Request(new AdDnsChoice { Zone = _ids[GoneZone], Restore = true }), write: true, _log.Add);

        var zone = Item(items, GoneZone);
        Assert.Equal((AdRestoreActions.Recreate, AdRestoreOutcomes.Done), (zone.Action, zone.Outcome));
        Assert.Equal(AdRestoreOutcomes.Done, Item(items, "DC=api," + GoneZone).Outcome);
        Assert.Equal(["add"], zone.Steps.Select(s => s.Operation));
        Assert.Contains("new objectGUID", zone.Warnings[0], StringComparison.Ordinal);
        var live = _live.Find(GoneZone, false)!;
        Assert.Equal(_backup.Find(GoneZone, false)!.Values("dnsProperty"), live.Values("dnsProperty"));
        Assert.Equal(["192.0.2.80"], Records("api", GoneZone).Select(r => r.DataText));
        Assert.Equal(4u, Records("@", GoneZone).Single(r => r.Type == DnsRecordValue.SoaType).SoaSerial);
        Assert.Equal([AdRestoreActions.Recreate, AdRestoreActions.Recreate], items.Skip(1).Select(i => i.Action));
    }

    [Fact]
    public void A_gone_zone_without_settings_is_added_without_the_attribute()
    {
        // LDAP refuses an attribute without values.
        _backup.Find(GoneZone, false)!.Attributes.Remove("dnsProperty");

        var zone = Item(Restorer().Run(Request(new AdDnsChoice { Zone = _ids[GoneZone], Restore = true }), write: true, _log.Add), GoneZone);

        Assert.Equal(("add", "new zone gone.example with 0 setting(s)"), (zone.Steps.Single().Operation, zone.Steps.Single().Text));
        Assert.False(_live.Find(GoneZone, false)!.Attributes.ContainsKey("dnsProperty"));
    }

    [Fact]
    public void A_write_the_directory_refuses_fails_that_name_and_the_rest_goes_on()
    {
        _live.FailWrite = dn => dn.StartsWith("DC=multi,", StringComparison.Ordinal);

        var items = Restorer().Run(Request(Names()), write: true, _log.Add);

        var multi = Item(items, "DC=multi," + Zone);
        Assert.Equal(AdRestoreOutcomes.Failed, multi.Outcome);
        Assert.Contains("InsufficientAccessRights (50)", multi.Reason, StringComparison.Ordinal);
        Assert.Equal(AdRestoreOutcomes.Done, Item(items, "DC=gone1," + Zone).Outcome);
        Assert.Equal(AdRestoreOutcomes.Done, Item(items, Zone).Outcome);
    }

    [Fact]
    public async Task The_dns_jobs_run_on_the_agent()
    {
        _backup.Add(Domain, Id(Domain), ("objectClass", ["top", "domainDNS"]));
        var log = new AgentLog(Path.Combine(_root, "agent.log"));
        var mounts = new AdMounts(_env, log, _root);
        var mountId = Guid.NewGuid();
        File.WriteAllText(Path.Combine(mounts.Prepare(mountId, 1, _ => { }).Folder, "ntds.dit"), "database");
        mounts.Mount(mountId, Admin, TimeSpan.FromMinutes(60), TimeSpan.FromSeconds(5), _ => { }, Ct);
        var server = new AdTests.JobServer();
        using var http = new HttpClient(server) { BaseAddress = new Uri("https://backup.test/") };

        async Task<AdJobResult> Job(AdJobRequest request)
        {
            request.JobId = Guid.NewGuid();
            request.MountId = mountId;
            request.Account = Admin;
            server.Requests[request.JobId] = request;
            await new AdJobRunner(http, request.JobId, mounts, log).RunAsync(Ct);
            var result = server.Results[request.JobId];
            Assert.True(result.Success, result.Error);
            return result;
        }

        Assert.Equal(4, (await Job(new AdJobRequest { Kind = AdJobKinds.DnsZones })).DnsZones.Count);
        Assert.Equal(3, (await Job(new AdJobRequest { Kind = AdJobKinds.DnsZone, ObjectGuid = _ids[Zone] })).DnsZone!.Settings.Count);
        var names = await Job(new AdJobRequest { Kind = AdJobKinds.DnsNames, ObjectGuid = _ids[Zone], PageSize = 4 });
        Assert.Equal(4, names.DnsNames.Count);
        Assert.NotNull(names.Cookie);
        Assert.Equal(3, (await Job(new AdJobRequest { Kind = AdJobKinds.DnsNames, ObjectGuid = _ids[Zone], PageSize = 4, Cookie = names.Cookie })).DnsNames.Count);

        var plan = await Job(new AdJobRequest { Kind = AdJobKinds.Plan, Dns = [Names()] });
        Assert.Equal(6, plan.Restore!.Count);
        Assert.Empty(_live.Writes);
        var restore = await Job(new AdJobRequest { Kind = AdJobKinds.Restore, Dns = [Names()] });
        Assert.All(restore.Restore!, i => Assert.Equal(AdRestoreOutcomes.Done, i.Outcome));
        Assert.Contains(restore.Log, l => l.StartsWith("Restoring 1 DNS zone(s) into dc1.corp.example:389 as CORP\\admin", StringComparison.Ordinal));
    }

    private AdDns Dns() => new(_backup, _live, recycleBin: true);

    private AdDnsRestorer Restorer() => new(Dns(), _env, () => Now);

    private static AdJobRequest Request(params AdDnsChoice[] choices) => new() { Kind = AdJobKinds.Plan, Dns = [.. choices] };

    /// <summary>Records of corp.example's names: add the missing ones, remove a live-only one, bring back deleted and gone names.</summary>
    private AdDnsChoice Names() => new()
    {
        Zone = _ids[Zone],
        Names =
        [
            new AdDnsNameChoice { Name = "ttl1", Add = [Key("192.0.2.50")] },
            new AdDnsNameChoice { Name = "multi", Add = [Key("192.0.2.22")], Remove = [Key("192.0.2.23")] },
            new AdDnsNameChoice { Name = "dyn1", Add = [Key("192.0.2.11")] },
            new AdDnsNameChoice { Name = "del1", Add = [Key("192.0.2.40")] },
            new AdDnsNameChoice { Name = "gone1", Add = [Key("192.0.2.30")] },
        ],
    };

    private static string Key(string address) => DnsRecordValue.Parse(A(address)).Key;

    private static AdDnsName Name(List<AdDnsName> names, string name) => names.Single(n => n.Name == name);

    private static AdRestoreItem Item(List<AdRestoreItem> items, string dn) => items.Single(i => i.Dn == dn);

    private static (string, string, string) Single(AdRestoreItem item)
    {
        var step = Assert.Single(item.Steps);
        return (step.Operation, step.Target, step.Text);
    }

    private List<DnsRecordValue> Records(string name, string zone = Zone) =>
        _live.Find($"DC={name},{zone}", false)!.Values("dnsRecord").Select(v => DnsRecordValue.Parse((byte[])v)).ToList();

    private static byte[] Record(ushort type, byte[] data, uint ttl = 3600, uint timestamp = 0, uint serial = 5) =>
        new DnsRecordValue { Type = type, Ttl = ttl, Timestamp = timestamp, Serial = serial, Data = data }.ToBytes();

    private static byte[] A(string address, uint ttl = 3600, uint timestamp = 0) => Record(1, IPAddress.Parse(address).GetAddressBytes(), ttl, timestamp);

    /// <summary>A DNS_COUNT_NAME: the length of the labels (with the closing zero), their count, the labels.</summary>
    private static byte[] Name(string name)
    {
        var labels = name.Split('.');
        byte[] raw = [.. labels.SelectMany(l => (byte[])[(byte)l.Length, .. Encoding.ASCII.GetBytes(l)]), 0];
        return [(byte)raw.Length, (byte)labels.Length, .. raw];
    }

    private static byte[] Soa(uint serial) =>
        Record(6, [.. Be(serial), .. Be(900), .. Be(600), .. Be(86400), .. Be(3600), .. Name("dc1.corp.example"), .. Name("hostmaster.corp.example")]);

    private static string Describe(byte[] setting)
    {
        var property = DnsPropertyValue.Parse(setting);
        return property.Name + ": " + property.Text;
    }

    private static byte[] Be(uint value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];

    private static byte[] Setting(uint id, uint value) => DnsPropertyValue.Build(id, BitConverter.GetBytes(value));

    private static byte[] Setting(uint id, byte value) => DnsPropertyValue.Build(id, [value]);

    private Guid Id(string key) => _ids.TryGetValue(key, out var id) ? id : _ids[key] = Guid.NewGuid();

    private void Node(InMemoryDirectory directory, string zone, string name, object[] records, bool tombstoned = false)
    {
        var attributes = new List<(string, object[])> { ("objectClass", ["top", "dnsNode"]), ("dnsRecord", records) };
        if (tombstoned)
        {
            attributes.Add(("dNSTombstoned", ["TRUE"]));
        }

        directory.Add($"DC={name},{zone}", Id($"DC={name},{zone}"), [.. attributes]);
    }

    /// <summary>In Deleted Objects with all its attributes (Recycle Bin), as a DNS server's deletion leaves it.</summary>
    private void Deleted(InMemoryDirectory directory, string dn, string rdn, string context, string objectClass, string attribute, object[] values) =>
        directory.Add($"{rdn}\\0ADEL:{Id(dn):D},CN=Deleted Objects,{context}", Id(dn),
            ("objectClass", ["top", objectClass]), (attribute, values), ("isDeleted", ["TRUE"]));

    private void Seed()
    {
        foreach (var directory in new[] { _backup, _live })
        {
            var live = directory == _live;
            directory.Partitions.AddRange([DomainZones, ForestZones]);
            foreach (var dn in new[] { "CN=System," + Domain, LegacyDns, DomainZones, DomainDns, "CN=Deleted Objects," + DomainZones, ForestZones, ForestDns })
            {
                directory.Add(dn, Id(dn), ("objectClass", ["top", "container"]));
            }

            directory.Add(Zone, Id(Zone), ("objectClass", ["top", "dnsZone"]), ("dnsProperty", [Setting(0x01, 1u), Setting(0x02, live ? (byte)1 : (byte)2), Setting(0x40, 0u)]));
            Node(directory, Zone, "@", [Soa(20), Record(2, Name("dc1.corp.example"))]);
            Node(directory, Zone, "host1", [A("192.0.2.10")]);
            Node(directory, Zone, "ttl1", [A("192.0.2.50", ttl: live ? 600u : 3600u)]);
            Node(directory, Zone, "multi", live ? [A("192.0.2.21"), A("192.0.2.23")] : [A("192.0.2.21"), A("192.0.2.22")]);
            if (live)
            {
                Node(directory, Zone, "dyn1", [DnsRecordValue.Tombstone(19, Now.AddDays(-2)).ToBytes()], tombstoned: true);
                Deleted(directory, "DC=del1," + Zone, "DC=del1", DomainZones, "dnsNode", "dnsRecord", [A("192.0.2.40")]);
                Node(directory, Zone, "newlive", [A("192.0.2.60")]);

                // old.example was deleted through the DNS tools: renamed, then deleted with its names.
                Deleted(directory, OldZone, "DC=..Deleted-old.example", DomainZones, "dnsZone", "dnsProperty", [Setting(0x01, 1u), Setting(0x02, (byte)1)]);
                Deleted(directory, "DC=@," + OldZone, "DC=@", DomainZones, "dnsNode", "dnsRecord", [Soa(7)]);
                Deleted(directory, "DC=www," + OldZone, "DC=www", DomainZones, "dnsNode", "dnsRecord", [A("192.0.2.70")]);
            }
            else
            {
                Node(directory, Zone, "dyn1", [A("192.0.2.11", ttl: 1200, timestamp: Registered)]);
                Node(directory, Zone, "del1", [A("192.0.2.40")]);
                Node(directory, Zone, "gone1", [A("192.0.2.30")]);
                Node(directory, Zone, "empty", [DnsRecordValue.Tombstone(3, Now.AddDays(-30)).ToBytes()], tombstoned: true);

                directory.Add(OldZone, Id(OldZone), ("objectClass", ["top", "dnsZone"]), ("dnsProperty", [Setting(0x01, 1u), Setting(0x02, (byte)2)]));
                Node(directory, OldZone, "@", [Soa(7)]);
                Node(directory, OldZone, "www", [A("192.0.2.70")]);

                directory.Add(GoneZone, Id(GoneZone), ("objectClass", ["top", "dnsZone"]), ("dnsProperty", [Setting(0x01, 1u), Setting(0x02, (byte)0)]));
                Node(directory, GoneZone, "@", [Soa(3)]);
                Node(directory, GoneZone, "api", [A("192.0.2.80")]);
            }

            directory.Add(RootHints, Id(RootHints), ("objectClass", ["top", "dnsZone"]), ("dnsProperty", [Setting(0x01, 0u)]));
            Node(directory, RootHints, "@", [Record(2, Name("a.root-servers.example"))]);
        }
    }
}
