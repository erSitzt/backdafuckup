using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Backdafuckup.Agent.Protocol;

namespace Backdafuckup.Agent.Core;

/// <summary>
/// The sites of the configuration partition: sites, subnets, site links, site link bridges and transports of the backup
/// compared with the live ones, and their restore. Domain controllers' server objects, their NTDS Settings and connections
/// are left out: a domain controller registers itself in its site.
/// </summary>
public sealed class AdSites
{
    private static readonly string[] All = { "*", "parentGUID" };

    private readonly IAdDirectory _backup;
    private readonly IAdDirectory _live;
    private readonly string _domainDn;
    private readonly bool _recycleBin;
    private string? _configuration;

    public AdSites(IAdDirectory backup, IAdDirectory live, string domainDn, bool recycleBin)
    {
        _backup = backup;
        _live = live;
        _domainDn = domainDn;
        _recycleBin = recycleBin;
    }

    /// <summary>The live configuration partition (the same DN as in the backup: one forest).</summary>
    public string ConfigurationDn => _configuration ??= _live.RootDse().Text("configurationNamingContext")
        ?? throw new AdDirectoryException($"The rootDSE of {_live.Endpoint} names no configuration naming context.");

    public string SitesDn => "CN=Sites," + ConfigurationDn;

    public string TransportsDn => "CN=Inter-Site Transports," + SitesDn;

    /// <summary>Every site, subnet, site link, bridge and transport of the backup, with its state live; sites first.</summary>
    public List<AdSiteObject> List()
    {
        var records = new List<(AdRecord Record, string Kind)>();
        records.AddRange(_backup.SearchAll(SitesDn, "(objectClass=site)", AdScope.OneLevel, All, extendedDn: true).Select(r => (r, AdSiteKinds.Site)));
        records.AddRange(_backup.SearchAll("CN=Subnets," + SitesDn, "(objectClass=subnet)", AdScope.OneLevel, All, extendedDn: true).Select(r => (r, AdSiteKinds.Subnet)));
        records.AddRange(_backup.SearchAll(TransportsDn, "(objectClass=interSiteTransport)", AdScope.OneLevel, All, extendedDn: true).Select(r => (r, AdSiteKinds.Transport)));
        records.AddRange(_backup.SearchAll(TransportsDn, "(objectClass=siteLink)", AdScope.Subtree, All, extendedDn: true).Select(r => (r, AdSiteKinds.SiteLink)));
        records.AddRange(_backup.SearchAll(TransportsDn, "(objectClass=siteLinkBridge)", AdScope.Subtree, All, extendedDn: true).Select(r => (r, AdSiteKinds.Bridge)));

        var queries = new AdQueries(_backup, _live, _domainDn, _recycleBin, ConfigurationDn);
        var entries = queries.Classify(records.Select(r => r.Record).ToList(), false, out var live).ToDictionary(e => e.Guid);
        var result = new List<AdSiteObject>();
        foreach (var (record, kind) in records)
        {
            if (record.Guid is not { } guid || !entries.TryGetValue(guid, out var entry))
            {
                continue;
            }

            live.TryGetValue(guid, out var current);
            var usable = current is not null && !current.Flag("isDeleted") ? current : null;
            var item = new AdSiteObject
            {
                Entry = entry,
                Kind = kind,
                Location = record.Text("location"),
                Differs = usable is null ? new List<string>() : AdCompare.ChangedAttributes(record, usable).ToList(),
            };

            switch (kind)
            {
                case AdSiteKinds.Subnet:
                    item.Refs = Names(record.Values("siteObject"));
                    item.RefsLive = usable is null ? new List<string>() : Names(usable.Values("siteObject"));
                    break;
                case AdSiteKinds.SiteLink:
                    item.Transport = AdText.RdnValue(AdText.Parent(record.Dn) ?? string.Empty);
                    item.Refs = Names(record.Values("siteList"));
                    item.RefsLive = usable is null ? new List<string>() : Names(usable.Values("siteList"));
                    item.Cost = Int(record.Text("cost"));
                    item.Interval = Int(record.Text("replInterval"));
                    break;
                case AdSiteKinds.Bridge:
                    item.Transport = AdText.RdnValue(AdText.Parent(record.Dn) ?? string.Empty);
                    item.Refs = Names(record.Values("siteLinkList"));
                    item.RefsLive = usable is null ? new List<string>() : Names(usable.Values("siteLinkList"));
                    break;
                case AdSiteKinds.Transport:
                    item.Transport = AdText.RdnValue(record.Dn);
                    item.BridgeAll = (Int(record.Text("options")) & 2) == 0;
                    break;
                case AdSiteKinds.Site:
                    item.ServersMissing = MissingServers(record);
                    break;
            }

            result.Add(item);
        }

        return result;
    }

    /// <summary>
    /// Restores the chosen objects below CN=Sites; a site that comes back brings its NTDS Site Settings and its Servers
    /// container (not the servers) with it.
    /// </summary>
    public List<AdRestoreItem> Run(AdJobRequest request, AdSchema schema, bool write, Action<string> log)
    {
        var chosen = request.Sites.GroupBy(o => o.Guid).Select(g => g.First()).ToList();
        foreach (var site in chosen.ToList())
        {
            var at = chosen.IndexOf(site) + 1;
            var record = Find(_backup, site.Guid, false);
            if (record is null || !record.Values("objectClass").OfType<string>().Contains("site", StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            var live = Find(_live, site.Guid, true);
            if (live is not null && !live.Flag("isDeleted"))
            {
                continue;
            }

            foreach (var child in _backup.SearchAll(record.Dn, "(|(objectClass=nTDSSiteSettings)(objectClass=serversContainer))", AdScope.OneLevel, new[] { "objectGUID" }))
            {
                if (child.Guid is not { } guid || chosen.Any(c => c.Guid == guid))
                {
                    continue;
                }

                var current = Find(_live, guid, true);
                if (current is null || current.Flag("isDeleted"))
                {
                    // Right after its site, so the preview lists them together.
                    chosen.Insert(at++, new AdRestoreObject { Guid = guid, Memberships = false });
                }
            }
        }

        // Their containers (CN=Sites, CN=Subnets, the transports) always exist: no other container is offered.
        var objects = new AdJobRequest { Objects = chosen, Recreate = request.Recreate };
        return new AdRestorer(_backup, _live, _domainDn, schema, _recycleBin, ConfigurationDn).Run(objects, write, log);
    }

    private static List<string> Names(IReadOnlyList<object> values) =>
        values.OfType<string>().Select(v => AdText.RdnValue(AdText.ParseExtendedDn(v).Dn)).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();

    private static int? Int(string? text) => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    /// <summary>Servers the backup had in the site that are not there live (by objectGUID, anywhere in the sites).</summary>
    private List<string> MissingServers(AdRecord site)
    {
        var servers = _backup.SearchAll("CN=Servers," + site.Dn, "(objectClass=server)", AdScope.OneLevel, new[] { "objectGUID" });
        return servers.Where(s => s.Guid is { } guid && Find(_live, guid, false) is null).Select(s => AdText.RdnValue(s.Dn)).ToList();
    }

    private AdRecord? Find(IAdDirectory directory, Guid guid, bool showDeleted) =>
        directory.Search(ConfigurationDn, AdText.GuidFilter(guid), AdScope.Subtree, All, 1, null, showDeleted, extendedDn: true).Records.FirstOrDefault();
}
