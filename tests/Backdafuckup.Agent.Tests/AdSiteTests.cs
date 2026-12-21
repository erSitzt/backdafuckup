using Backdafuckup.Agent.Core;
using Backdafuckup.Agent.Protocol;

namespace Backdafuckup.Agent.Tests;

/// <summary>Sites, subnets, site links and bridges of the configuration partition: states and restore (spec 2026-12-21-1500).</summary>
public sealed class AdSiteTests
{
    private const string Domain = "DC=corp,DC=example";
    private const string Config = "CN=Configuration," + Domain;
    private const string Sites = "CN=Sites," + Config;
    private const string Subnets = "CN=Subnets," + Sites;
    private const string Transports = "CN=Inter-Site Transports," + Sites;
    private const string Ip = "CN=IP," + Transports;
    private const string Deleted = "CN=Deleted Objects," + Config;

    private readonly InMemoryDirectory _backup = new("dc1.corp.example:50000", Domain);
    private readonly InMemoryDirectory _live = new("dc1.corp.example:389", Domain);
    private readonly List<string> _log = [];
    private readonly Dictionary<string, Guid> _ids = [];
    private readonly AdSchema _schema = new(
    [
        new AdAttributeInfo { Name = "description", Syntax = "2.5.5.12" },
        new AdAttributeInfo { Name = "location", Syntax = "2.5.5.12" },
        new AdAttributeInfo { Name = "cost", Syntax = "2.5.5.9", SingleValued = true },
        new AdAttributeInfo { Name = "replInterval", Syntax = "2.5.5.9", SingleValued = true },
        new AdAttributeInfo { Name = "options", Syntax = "2.5.5.9", SingleValued = true },
        new AdAttributeInfo { Name = "siteObject", Syntax = "2.5.5.1", LinkId = 46, SingleValued = true },
        new AdAttributeInfo { Name = "siteObjectBL", Syntax = "2.5.5.1", LinkId = 47, SystemOnly = true },
        new AdAttributeInfo { Name = "siteList", Syntax = "2.5.5.1" },
        new AdAttributeInfo { Name = "siteLinkList", Syntax = "2.5.5.1" },
    ]);

    public AdSiteTests()
    {
        foreach (var name in new[] { "config", "sites", "subnets", "transports", "ip", "deleted", "Main", "Branch", "Old", "Branch settings", "Branch servers", "Old settings",
                     "Old servers", "DC9", "net-a", "net-b", "Main-Branch", "bridge" })
        {
            _ids[name] = Guid.NewGuid();
        }

        foreach (var directory in new[] { _backup, _live })
        {
            directory.Add(Config, _ids["config"], ("objectClass", ["top", "configuration"]));
            directory.Add(Sites, _ids["sites"], ("objectClass", ["top", "sitesContainer"]));
            directory.Add(Subnets, _ids["subnets"], ("objectClass", ["top", "subnetContainer"]));
            directory.Add(Transports, _ids["transports"], ("objectClass", ["top", "interSiteTransportContainer"]));
            directory.Add($"CN=Main,{Sites}", _ids["Main"], ("objectClass", ["top", "site"]), ("description", ["Head office"]));
            directory.Add($"CN=198.51.100.0/24,{Subnets}", _ids["net-b"], ("objectClass", ["top", "subnet"]), ("siteObject", [Link("Main", $"CN=Main,{Sites}")]));
            directory.Add($"CN=Main-Branch Bridge,{Ip}", _ids["bridge"], ("objectClass", ["top", "siteLinkBridge"]),
                ("siteLinkList", [Link("Main-Branch", $"CN=Main-Branch,{Ip}")]));
        }

        _live.Add(Deleted, _ids["deleted"], ("objectClass", ["top", "container"]));

        // The transport: live, "Bridge all site links" was turned off.
        _backup.Add(Ip, _ids["ip"], ("objectClass", ["top", "interSiteTransport"]), ("options", ["0"]));
        _live.Add(Ip, _ids["ip"], ("objectClass", ["top", "interSiteTransport"]), ("options", ["2"]));

        // Branch: deleted live. A site is deleted in place, so are its Servers container below it; its settings went to
        // Deleted Objects. The subnet and the site link lost it.
        _backup.Add($"CN=Branch,{Sites}", _ids["Branch"], ("objectClass", ["top", "site"]), ("location", ["Hamburg"]));
        _backup.Add($"CN=NTDS Site Settings,CN=Branch,{Sites}", _ids["Branch settings"], ("objectClass", ["top", "applicationSiteSettings", "nTDSSiteSettings"]),
            ("options", ["16"]));
        _backup.Add($"CN=Servers,CN=Branch,{Sites}", _ids["Branch servers"], ("objectClass", ["top", "serversContainer"]));
        var branch = $"CN=Branch\\0ADEL:{_ids["Branch"]:D},{Sites}";
        _live.Add(branch, _ids["Branch"], ("objectClass", ["top", "site"]), ("isDeleted", ["TRUE"]), ("location", ["Hamburg"]));
        _live.Add($"CN=Servers\\0ADEL:{_ids["Branch servers"]:D},{branch}", _ids["Branch servers"], ("objectClass", ["top", "serversContainer"]), ("isDeleted", ["TRUE"]));
        _live.Add($"CN=NTDS Site Settings\\0ADEL:{_ids["Branch settings"]:D},{Deleted}", _ids["Branch settings"],
            ("objectClass", ["top", "applicationSiteSettings", "nTDSSiteSettings"]), ("isDeleted", ["TRUE"]), ("options", ["16"]));
        _backup.Add($"CN=192.0.2.0/24,{Subnets}", _ids["net-a"], ("objectClass", ["top", "subnet"]), ("siteObject", [Link("Branch", $"CN=Branch,{Sites}")]),
            ("location", ["Hamburg/2nd floor"]));
        _live.Add($"CN=192.0.2.0/24,{Subnets}", _ids["net-a"], ("objectClass", ["top", "subnet"]), ("location", ["Hamburg/2nd floor"]));
        _backup.Add($"CN=Main-Branch,{Ip}", _ids["Main-Branch"], ("objectClass", ["top", "siteLink"]), ("cost", ["100"]), ("replInterval", ["60"]),
            ("siteList", [Link("Main", $"CN=Main,{Sites}"), Link("Branch", $"CN=Branch,{Sites}")]));
        _live.Add($"CN=Main-Branch,{Ip}", _ids["Main-Branch"], ("objectClass", ["top", "siteLink"]), ("cost", ["150"]), ("replInterval", ["60"]),
            ("siteList", [Link("Main", $"CN=Main,{Sites}")]));

        // Old: gone live, with a domain controller that is gone too.
        _backup.Add($"CN=Old,{Sites}", _ids["Old"], ("objectClass", ["top", "site"]), ("description", ["Closed"]));
        _backup.Add($"CN=NTDS Site Settings,CN=Old,{Sites}", _ids["Old settings"], ("objectClass", ["top", "applicationSiteSettings", "nTDSSiteSettings"]));
        _backup.Add($"CN=Servers,CN=Old,{Sites}", _ids["Old servers"], ("objectClass", ["top", "serversContainer"]));
        _backup.Add($"CN=DC9,CN=Servers,CN=Old,{Sites}", _ids["DC9"], ("objectClass", ["top", "server"]));
    }

    [Fact]
    public void The_list_shows_sites_subnets_links_bridges_and_transports_with_their_states_but_no_servers()
    {
        var list = Sites_().List();

        Assert.Equal(
            [
                ("site", "Main", "unchanged"), ("site", "Branch", "deleted"), ("site", "Old", "gone"),
                ("subnet", "198.51.100.0/24", "unchanged"), ("subnet", "192.0.2.0/24", "changed"),
                ("transport", "IP", "changed"),
                ("siteLink", "Main-Branch", "changed"),
                ("siteLinkBridge", "Main-Branch Bridge", "unchanged"),
            ],
            list.Select(o => (o.Kind, o.Entry.Name, o.Entry.State)));

        var subnet = list.Single(o => o.Entry.Name == "192.0.2.0/24");
        Assert.Equal(["Branch"], subnet.Refs);
        Assert.Empty(subnet.RefsLive);
        Assert.Equal("Hamburg/2nd floor", subnet.Location);
        Assert.Equal(["siteObject"], subnet.Differs);
        var link = list.Single(o => o.Kind == AdSiteKinds.SiteLink);
        Assert.Equal(("IP", 100, 60), (link.Transport, link.Cost, link.Interval));
        Assert.Equal(["Branch", "Main"], link.Refs);
        Assert.Equal(["Main"], link.RefsLive);
        Assert.Equal(["cost", "siteList"], link.Differs);
        Assert.Equal(true, list.Single(o => o.Kind == AdSiteKinds.Transport).BridgeAll);
        Assert.Equal(["Main-Branch"], list.Single(o => o.Kind == AdSiteKinds.Bridge).Refs);
        Assert.Equal(["DC9"], list.Single(o => o.Entry.Name == "Old").ServersMissing);
        Assert.Empty(list.Single(o => o.Entry.Name == "Branch").ServersMissing);
    }

    [Fact]
    public void A_deleted_site_comes_back_in_place_with_its_settings_and_servers_container_and_the_subnet_and_link_point_to_it_again()
    {
        var request = new AdJobRequest { Sites = [Choice("Branch"), Choice("net-a"), Choice("Main-Branch")] };

        var plan = Sites_().Run(request, _schema, write: false, _log.Add);
        Assert.Equal(
            [$"CN=Branch,{Sites}", $"CN=NTDS Site Settings,CN=Branch,{Sites}", $"CN=Servers,CN=Branch,{Sites}", $"CN=192.0.2.0/24,{Subnets}", $"CN=Main-Branch,{Ip}"],
            plan.Select(i => i.Dn));
        Assert.All(plan.Take(3), i => Assert.Equal(AdRestoreActions.Reanimate, i.Action));
        // The site and its Servers container were deleted where they are, the settings went to Deleted Objects.
        Assert.Equal(
            [$"undeleted where it is, as CN=Branch,{Sites}", $"back from Deleted Objects to CN=NTDS Site Settings,CN=Branch,{Sites}", $"undeleted where it is, as CN=Servers,CN=Branch,{Sites}"],
            plan.Take(3).Select(i => i.Steps.Single(s => s.Operation == "reanimate").Text.Replace(" with all its attributes and links (Recycle Bin)", string.Empty, StringComparison.Ordinal)));
        Assert.Empty(_live.Writes);

        var items = Sites_().Run(request, _schema, write: true, _log.Add);

        Assert.All(items, i => Assert.Equal(AdRestoreOutcomes.Done, i.Outcome));
        Assert.False(_live.Find($"CN=Branch,{Sites}", false) is null);
        Assert.Equal("16", _live.Find($"CN=NTDS Site Settings,CN=Branch,{Sites}", false)!.Text("options"));
        Assert.NotNull(_live.Find($"CN=Servers,CN=Branch,{Sites}", false));
        Assert.Equal(_ids["Branch"], Target(_live.Find($"CN=192.0.2.0/24,{Subnets}", false)!.Values("siteObject").Single()));
        var link = _live.Find($"CN=Main-Branch,{Ip}", false)!;
        Assert.Equal("100", link.Text("cost"));
        Assert.Equal(new[] { _ids["Branch"], _ids["Main"] }.Order(), link.Values("siteList").Select(Target).Order());
    }

    [Fact]
    public void A_gone_site_is_created_anew_with_its_settings_and_servers_container_but_no_servers()
    {
        var items = Sites_().Run(new AdJobRequest { Recreate = true, Sites = [Choice("Old")] }, _schema, write: true, _log.Add);

        Assert.Equal(
            [($"CN=Old,{Sites}", "recreate"), ($"CN=NTDS Site Settings,CN=Old,{Sites}", "recreate"), ($"CN=Servers,CN=Old,{Sites}", "recreate")],
            items.Select(i => (i.Dn, i.Action)));
        Assert.Equal("Closed", _live.Find($"CN=Old,{Sites}", false)!.Text("description"));
        Assert.Contains("nTDSSiteSettings", _live.Find($"CN=NTDS Site Settings,CN=Old,{Sites}", false)!.Values("objectClass").OfType<string>());
        Assert.Null(_live.Find($"CN=DC9,CN=Servers,CN=Old,{Sites}", false));
    }

    [Fact]
    public void A_changed_transport_gets_its_options_back()
    {
        var items = Sites_().Run(new AdJobRequest { Sites = [Choice("ip")] }, _schema, write: true, _log.Add);

        Assert.Equal("options: \"2\" → \"0\"", Assert.Single(Assert.Single(items).Steps).Text);
        Assert.Equal("0", _live.Find(Ip, false)!.Text("options"));
    }

    [Fact]
    public void An_object_of_the_sites_is_shown_from_the_configuration_partition()
    {
        var view = new AdQueries(_backup, _live, Domain, true, Config).Object(_ids["Main-Branch"], _schema);

        Assert.Equal(AdObjectStates.Changed, view.State);
        Assert.Equal(Ip, view.LiveParentDn);
        Assert.Contains(view.Attributes, a => a.Name == "cost" && a.Changed && a.Restorable);
    }

    /// <summary>A DN value as the directory returns it with the extended-DN control.</summary>
    private string Link(string name, string dn) => $"<GUID={_ids[name]:D}>;{dn}";

    private Guid Target(object value) => AdText.ParseExtendedDn((string)value).Guid ?? _live.Records.Single(r => string.Equals(r.Dn, (string)value, StringComparison.OrdinalIgnoreCase)).Guid!.Value;

    private AdRestoreObject Choice(string name) => new() { Guid = _ids[name] };

    private AdSites Sites_() => new(_backup, _live, Domain, recycleBin: true);
}
