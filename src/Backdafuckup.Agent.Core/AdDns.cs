using System;
using System.Collections.Generic;
using System.Linq;
using Backdafuckup.Agent.Protocol;

namespace Backdafuckup.Agent.Core;

/// <summary>
/// Active Directory-integrated DNS in a backup's directory and the live one: the zones (dnsZone) of every naming context
/// that holds them, their settings (dnsProperty) and their names (dnsNode, records in dnsRecord). A zone or name is
/// matched by its place (the same DN) first, else by objectGUID among deleted objects: DNS servers re-create names, so
/// the name, not the object, is what a zone keeps.
/// </summary>
public sealed class AdDns
{
    internal const string RootHintsZone = "RootDNSServers";
    internal const string DeletedPrefix = "..Deleted-";
    private const int LookupBatch = 50;
    private static readonly StringComparer Ignore = StringComparer.OrdinalIgnoreCase;
    private static readonly string[] ZoneAttributes = { "objectGUID", "name", "dnsProperty", "isDeleted", "isRecycled" };
    private static readonly string[] NodeAttributes = { "objectGUID", "name", "dnsRecord", "dNSTombstoned", "isDeleted", "isRecycled" };

    private readonly IAdDirectory _backup;
    private readonly IAdDirectory _live;
    private readonly bool _recycleBin;
    private HashSet<string>? _liveContexts;

    /// <param name="recycleBin">The live directory has the Recycle Bin (else a recycled object is an ordinary tombstone).</param>
    public AdDns(IAdDirectory backup, IAdDirectory live, bool recycleBin = true)
    {
        _backup = backup;
        _live = live;
        _recycleBin = recycleBin;
    }

    internal IAdDirectory Live => _live;

    /// <summary>The zones of the backup with their live state: domain partition first, then forest, legacy and custom.</summary>
    public List<AdDnsZone> Zones()
    {
        var zones = new List<ZoneMatch>();
        foreach (var (context, container, partition) in Containers(_backup))
        {
            zones.AddRange(SearchAll(_backup, container, "(objectClass=dnsZone)", AdScope.OneLevel, ZoneAttributes).Select(z => Classify(z, context, partition)));
        }

        var liveZones = zones.Any(NotLive) ? LiveZones() : new List<(string Name, string Dn)>();
        foreach (var zone in zones.Where(NotLive))
        {
            zone.Info.LiveElsewhere = Elsewhere(zone, liveZones);
        }

        return zones.Select(z => z.Info).OrderBy(z => Order(z.Partition)).ThenBy(z => z.RootHints).ThenBy(z => z.Name, Ignore).ToList();
    }

    /// <summary>One zone with its settings, backup against live.</summary>
    public AdDnsZoneView Zone(Guid guid)
    {
        var zone = FindZone(guid);
        var backup = Settings(zone.Backup);
        var live = zone.Live is null ? new List<DnsPropertyValue>() : Settings(zone.Live);
        var settings = backup.Select(p => p.Id).Union(live.Select(p => p.Id)).OrderBy(id => id).Select(id =>
        {
            var left = backup.Where(p => p.Id == id).ToList();
            var right = live.Where(p => p.Id == id).ToList();
            return new AdDnsSetting
            {
                Id = id,
                Name = DnsText.PropertyName(id),
                Backup = left.Count == 0 ? null : string.Join("; ", left.Select(p => p.Text)),
                Live = zone.Live is null || right.Count == 0 ? null : string.Join("; ", right.Select(p => p.Text)),
                Changed = zone.Live is not null && !SameSetting(left, right),
            };
        }).ToList();
        return new AdDnsZoneView { Zone = zone.Info, Settings = settings };
    }

    /// <summary>One page of a zone's names in the backup with their records; names without records in the backup are left out.</summary>
    public (List<AdDnsName> Names, byte[]? Cookie, int Scanned) Names(Guid zoneGuid, string? text, IReadOnlyCollection<string> states, int pageSize, byte[]? cookie)
    {
        var zone = FindZone(zoneGuid);
        var filter = string.IsNullOrWhiteSpace(text) ? "(objectClass=dnsNode)" : $"(&(objectClass=dnsNode)(name=*{AdText.Escape(text!.Trim())}*))";
        var page = _backup.Search(zone.Backup.Dn, filter, AdScope.OneLevel, NodeAttributes, Math.Max(1, Math.Min(pageSize, 1000)), cookie);
        var names = MatchNames(zone, page.Records.Where(r => Records(r).Count > 0).ToList()).Select(m => m.View).ToList();
        if (states.Count > 0)
        {
            names = names.Where(n => states.Contains(n.State, Ignore)).ToList();
        }

        return (names, page.Cookie is { Length: > 0 } ? page.Cookie : null, page.Records.Count);
    }

    /// <summary>A zone of the backup by objectGUID with its live counterpart; throws if the backup does not have it.</summary>
    internal ZoneMatch FindZone(Guid guid)
    {
        foreach (var (context, container, partition) in Containers(_backup))
        {
            var record = SearchAll(_backup, container, "(&(objectClass=dnsZone)" + AdText.GuidFilter(guid) + ")", AdScope.OneLevel, ZoneAttributes).FirstOrDefault();
            if (record is not null)
            {
                var zone = Classify(record, context, partition);
                if (NotLive(zone))
                {
                    zone.Info.LiveElsewhere = Elsewhere(zone, LiveZones());
                }

                return zone;
            }
        }

        throw new AdDirectoryException($"The backup's directory ({_backup.Endpoint}) has no DNS zone with objectGUID {guid}.", 32);
    }

    /// <summary>Every name of a zone in the backup that has records.</summary>
    internal List<AdRecord> AllNames(ZoneMatch zone) =>
        SearchAll(_backup, zone.Backup.Dn, "(objectClass=dnsNode)", AdScope.OneLevel, NodeAttributes).Where(r => Records(r).Count > 0).ToList();

    /// <summary>Names of the backup (by their name) with their live counterparts.</summary>
    internal List<NameMatch> FindNames(ZoneMatch zone, IReadOnlyCollection<string> names)
    {
        var found = new List<AdRecord>();
        foreach (var batch in names.Select((n, i) => (n, i)).GroupBy(x => x.i / LookupBatch, x => x.n))
        {
            var filter = "(&(objectClass=dnsNode)(|" + string.Concat(batch.Select(n => "(name=" + AdText.Escape(n) + ")")) + "))";
            found.AddRange(SearchAll(_backup, zone.Backup.Dn, filter, AdScope.OneLevel, NodeAttributes));
        }

        return MatchNames(zone, found);
    }

    /// <summary>The live counterparts of a zone's names: by name in the live zone, else by objectGUID among deleted objects.</summary>
    internal List<NameMatch> MatchNames(ZoneMatch zone, List<AdRecord> backupNodes)
    {
        var live = new Dictionary<Guid, AdRecord>();
        if (zone.Live is { } liveZone && !liveZone.Flag("isDeleted"))
        {
            var byName = new Dictionary<string, AdRecord>(Ignore);
            foreach (var batch in backupNodes.Select((r, i) => (r, i)).GroupBy(x => x.i / LookupBatch, x => x.r))
            {
                var filter = "(&(objectClass=dnsNode)(|" + string.Concat(batch.Select(r => "(name=" + AdText.Escape(AdText.RdnValue(r.Dn)) + ")")) + "))";
                foreach (var record in SearchAll(_live, liveZone.Dn, filter, AdScope.OneLevel, NodeAttributes))
                {
                    byName[AdText.RdnValue(record.Dn)] = record;
                }
            }

            foreach (var node in backupNodes)
            {
                if (node.Guid is { } guid && byName.TryGetValue(AdText.RdnValue(node.Dn), out var match))
                {
                    live[guid] = match;
                }
            }
        }

        var rest = backupNodes.Where(n => n.Guid is { } guid && !live.ContainsKey(guid)).ToList();
        if (zone.Info.Unavailable is null)
        {
            foreach (var batch in rest.Select((r, i) => (r, i)).GroupBy(x => x.i / LookupBatch, x => x.r))
            {
                var filter = "(|" + string.Concat(batch.Select(r => AdText.GuidFilter(r.Guid!.Value))) + ")";
                foreach (var record in SearchAll(_live, zone.Info.NamingContext, filter, AdScope.Subtree, NodeAttributes, showDeleted: true))
                {
                    if (record.Guid is { } guid)
                    {
                        live[guid] = record;
                    }
                }
            }
        }

        return backupNodes.Where(n => n.Guid is not null).Select(node =>
        {
            live.TryGetValue(node.Guid!.Value, out var current);
            return new NameMatch(node, current, View(node, current));
        }).ToList();
    }

    /// <summary>The records of a name, without the tombstone record; values that are not records are left out.</summary>
    internal static List<DnsRecordValue> Records(AdRecord node) =>
        node.Values("dnsRecord").Select(DnsRecordValue.TryParse).Where(r => r is not null && r.Type != DnsRecordValue.TombstoneType).Select(r => r!).ToList();

    internal static List<DnsPropertyValue> Settings(AdRecord zone) =>
        zone.Values("dnsProperty").Select(DnsPropertyValue.TryParse).Where(p => p is not null).Select(p => p!).ToList();

    /// <summary>The live directory holds this naming context (a DC of the domain holds the domain's DNS partitions if it is a DNS server).</summary>
    internal bool LiveHolds(string context)
    {
        _liveContexts ??= new HashSet<string>(_live.RootDse().Values("namingContexts").OfType<string>(), Ignore);
        return _liveContexts.Contains(context);
    }

    private ZoneMatch Classify(AdRecord backup, string context, string partition)
    {
        var info = new AdDnsZone
        {
            Guid = backup.Guid ?? Guid.Empty,
            Name = AdText.RdnValue(backup.Dn),
            Dn = backup.Dn,
            NamingContext = context,
            Partition = partition,
        };
        info.RootHints = Ignore.Equals(info.Name, RootHintsZone);
        if (!LiveHolds(context))
        {
            info.State = AdObjectStates.Gone;
            info.Unavailable = $"The DC {_live.Endpoint} does not hold the naming context {context}: open the backup on a DC that is a DNS server for this zone.";
            return new ZoneMatch(info, backup, null);
        }

        var live = Base(_live, backup.Dn, ZoneAttributes)
            ?? SearchAll(_live, context, "(&(objectClass=dnsZone)" + AdText.GuidFilter(info.Guid) + ")", AdScope.Subtree, ZoneAttributes, showDeleted: true).FirstOrDefault();
        info.LiveDn = live?.Dn;
        info.State = live is null ? AdObjectStates.Gone
            : live.Flag("isRecycled") && _recycleBin ? AdObjectStates.Recycled
            : live.Flag("isDeleted") || AdText.RdnValue(live.Dn).StartsWith(DeletedPrefix, StringComparison.OrdinalIgnoreCase) ? AdObjectStates.Deleted
            : !SameSettings(Settings(backup), Settings(live)) ? AdObjectStates.Changed
            : AdObjectStates.Unchanged;
        return new ZoneMatch(info, backup, live);
    }

    private AdDnsName View(AdRecord backup, AdRecord? live)
    {
        var name = new AdDnsName { Name = AdText.RdnValue(backup.Dn), Guid = backup.Guid ?? Guid.Empty, LiveDn = live?.Dn };
        var usable = live is not null && !live.Flag("isDeleted") && !live.Flag("dNSTombstoned");
        name.Tombstoned = live is not null && !live.Flag("isDeleted") && live.Flag("dNSTombstoned");
        name.Records = Compare(Records(backup), usable ? Records(live!) : new List<DnsRecordValue>());
        name.State = live is null ? AdObjectStates.Gone
            : live.Flag("isRecycled") && _recycleBin ? AdObjectStates.Recycled
            : live.Flag("isDeleted") || name.Tombstoned ? AdObjectStates.Deleted
            : name.Records.Any(r => r.Where != AdDnsRecordPlaces.Both || r.Changed) ? AdObjectStates.Changed
            : AdObjectStates.Unchanged;
        return name;
    }

    /// <summary>The records of both sides by key: the backup's in its order, then the live-only ones.</summary>
    internal static List<AdDnsRecord> Compare(List<DnsRecordValue> backup, List<DnsRecordValue> live)
    {
        var result = new List<AdDnsRecord>();
        foreach (var record in backup)
        {
            var match = live.FirstOrDefault(l => l.Key == record.Key);
            result.Add(new AdDnsRecord
            {
                Key = record.Key,
                Type = record.TypeName,
                Data = record.DataText,
                Where = match is null ? AdDnsRecordPlaces.Backup : AdDnsRecordPlaces.Both,
                BackupTtl = record.Ttl,
                BackupStatic = record.Static,
                BackupTimestamp = record.TimestampUtc,
                LiveTtl = match?.Ttl,
                LiveStatic = match?.Static,
                LiveTimestamp = match?.TimestampUtc,
                Changed = match is not null && !record.SameAs(match),
            });
        }

        foreach (var record in live.Where(l => backup.All(b => b.Key != l.Key)))
        {
            result.Add(new AdDnsRecord
            {
                Key = record.Key,
                Type = record.TypeName,
                Data = record.DataText,
                Where = AdDnsRecordPlaces.Live,
                LiveTtl = record.Ttl,
                LiveStatic = record.Static,
                LiveTimestamp = record.TimestampUtc,
            });
        }

        return result;
    }

    internal static bool SameSetting(List<DnsPropertyValue> left, List<DnsPropertyValue> right) =>
        left.Count == right.Count && left.All(l => right.Any(r => r.Data.SequenceEqual(l.Data)));

    private static bool SameSettings(List<DnsPropertyValue> left, List<DnsPropertyValue> right) =>
        left.Select(p => p.Id).Union(right.Select(p => p.Id)).All(id => SameSetting(left.Where(p => p.Id == id).ToList(), right.Where(p => p.Id == id).ToList()));

    private static bool NotLive(ZoneMatch zone) =>
        zone.Info.Unavailable is null && zone.Info.State is AdObjectStates.Deleted or AdObjectStates.Recycled or AdObjectStates.Gone;

    /// <summary>A live zone of the same name in another container (another partition), as DNS makes when a zone's partition is changed.</summary>
    private static string? Elsewhere(ZoneMatch zone, List<(string Name, string Dn)> liveZones) =>
        liveZones.FirstOrDefault(l => Ignore.Equals(l.Name, zone.Info.Name) && !Ignore.Equals(AdText.Parent(l.Dn), AdText.Parent(zone.Info.Dn))).Dn;

    /// <summary>The live zones of every naming context the live DC holds, to find a deleted zone's name in another partition.</summary>
    private List<(string Name, string Dn)> LiveZones() =>
        Containers(_live).SelectMany(c => SearchAll(_live, c.Container, "(objectClass=dnsZone)", AdScope.OneLevel, new[] { "objectGUID" }))
            .Select(z => (AdText.RdnValue(z.Dn), z.Dn)).ToList();

    /// <summary>
    /// The naming contexts that can hold zones, with their <c>CN=MicrosoftDNS</c> container: below <c>CN=System</c> in the
    /// domain's, directly below the root in an application partition's.
    /// </summary>
    private static List<(string Context, string Container, string Partition)> Containers(IAdDirectory directory)
    {
        var root = directory.RootDse();
        var domain = root.Text("defaultNamingContext") ?? string.Empty;
        var skip = new HashSet<string>(new[] { root.Text("configurationNamingContext"), root.Text("schemaNamingContext") }.Where(c => c is not null).Select(c => c!), Ignore);
        return root.Values("namingContexts").OfType<string>().Where(c => !skip.Contains(c)).Select(c =>
            Ignore.Equals(c, domain) ? (c, "CN=MicrosoftDNS,CN=System," + c, AdDnsPartitions.Legacy)
            : (c, "CN=MicrosoftDNS," + c,
                c.StartsWith("DC=DomainDnsZones,", StringComparison.OrdinalIgnoreCase) ? AdDnsPartitions.Domain
                : c.StartsWith("DC=ForestDnsZones,", StringComparison.OrdinalIgnoreCase) ? AdDnsPartitions.Forest
                : AdDnsPartitions.Custom)).ToList();
    }

    private static int Order(string partition) => partition switch
    {
        AdDnsPartitions.Domain => 0,
        AdDnsPartitions.Forest => 1,
        AdDnsPartitions.Legacy => 2,
        _ => 3,
    };

    private static AdRecord? Base(IAdDirectory directory, string dn, IReadOnlyList<string> attributes)
    {
        try
        {
            return directory.Search(dn, "(objectClass=*)", AdScope.Base, attributes, 1, null).Records.FirstOrDefault();
        }
        catch (AdDirectoryException ex) when (ex.ResultCode == 32)
        {
            return null;
        }
    }

    private static List<AdRecord> SearchAll(IAdDirectory directory, string baseDn, string filter, AdScope scope, IReadOnlyList<string> attributes, bool showDeleted = false)
    {
        var records = new List<AdRecord>();
        byte[]? cookie = null;
        try
        {
            do
            {
                var page = directory.Search(baseDn, filter, scope, attributes, 500, cookie, showDeleted);
                records.AddRange(page.Records);
                cookie = page.Cookie;
            }
            while (cookie is { Length: > 0 });
        }
        catch (AdDirectoryException ex) when (ex.ResultCode == 32)
        {
            // The container does not exist (no zones in this naming context).
        }

        return records;
    }
}

/// <summary>A zone of the backup and its live counterpart (null if gone).</summary>
internal sealed class ZoneMatch
{
    public ZoneMatch(AdDnsZone info, AdRecord backup, AdRecord? live)
    {
        Info = info;
        Backup = backup;
        Live = live;
    }

    public AdDnsZone Info { get; }

    public AdRecord Backup { get; }

    public AdRecord? Live { get; }
}

/// <summary>A name of the backup and its live counterpart (null if gone).</summary>
internal sealed class NameMatch
{
    public NameMatch(AdRecord backup, AdRecord? live, AdDnsName view)
    {
        Backup = backup;
        Live = live;
        View = view;
    }

    public AdRecord Backup { get; }

    public AdRecord? Live { get; }

    public AdDnsName View { get; }
}
