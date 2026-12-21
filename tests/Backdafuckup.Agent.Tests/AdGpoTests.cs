using System.Text;
using Backdafuckup.Agent.Core;
using Backdafuckup.Agent.Protocol;

namespace Backdafuckup.Agent.Tests;

public sealed class AdGpoTests : IDisposable
{
    private const string Domain = "DC=bdfu-lab,DC=local";
    private const string Policies = "CN=Policies,CN=System," + Domain;
    private const string A = "{6AC1786C-016F-11D2-945F-00C04FB984F9}";
    private const string B = "{2E7B0A4C-5D3F-4B71-9A11-0F4C2B1A9E01}";
    private const string C = "{9D3C1E55-7A2B-4C11-8E0F-3B6A5D4C2E10}";
    private const string Filter = "{42AA770B-453E-49ED-A98C-6AD647C40F6A}";
    private const string Som = "CN=SOM,CN=WMIPolicy,CN=System," + Domain;
    private const string Sites = "CN=Sites,CN=Configuration," + Domain;
    private const string Query = "SELECT * FROM Win32_OperatingSystem WHERE ProductType = 3";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "bdfu-agent-tests", Guid.NewGuid().ToString("N"));
    private readonly InMemoryDirectory _backup = new("dc1.bdfu-lab.local:50000", Domain);
    private readonly InMemoryDirectory _live = new("dc1.bdfu-lab.local:389", Domain);
    private readonly Dictionary<string, Guid> _ids = [];
    private readonly List<string> _log = [];
    private readonly List<string> _tracked = [];
    private readonly FakeAdEnvironment _env;
    private readonly AdSchema _schema = new(
    [
        new AdAttributeInfo { Name = "displayName", Syntax = "2.5.5.12" },
        new AdAttributeInfo { Name = "versionNumber", Syntax = "2.5.5.9" },
        new AdAttributeInfo { Name = "flags", Syntax = "2.5.5.9" },
        new AdAttributeInfo { Name = "gPCFileSysPath", Syntax = "2.5.5.12" },
        new AdAttributeInfo { Name = "gPLink", Syntax = "2.5.5.12" },
        new AdAttributeInfo { Name = "description", Syntax = "2.5.5.12" },
        new AdAttributeInfo { Name = "gPCWQLFilter", Syntax = "2.5.5.12" },
        new AdAttributeInfo { Name = "msWMI-Name", Syntax = "2.5.5.12" },
        new AdAttributeInfo { Name = "msWMI-ID", Syntax = "2.5.5.12" },
        new AdAttributeInfo { Name = "msWMI-Parm1", Syntax = "2.5.5.12" },
        new AdAttributeInfo { Name = "msWMI-Parm2", Syntax = "2.5.5.12" },
    ]);

    public AdGpoTests()
    {
        Directory.CreateDirectory(_root);
        _env = new FakeAdEnvironment(_root, _backup, _live);
        Seed();
    }

    private string PoliciesFolder => Path.Combine(_root, "sysvol", "bdfu-lab.local", "Policies");

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void A_changed_policy_gets_its_files_container_permissions_link_and_a_higher_version()
    {
        var restorer = Restorer();
        var staging = Assert.Single(restorer.Prepare([new AdGpoChoice { Guid = _ids[A] }], _log.Add));
        Assert.Equal(Path.Combine(PoliciesFolder, A + ".bdfu-new"), staging.Folder);
        Assert.Equal("Lab Policy A", staging.DisplayName);
        Assert.Contains(staging.Folder, _tracked);
        Copy(staging.Folder, "registry.pol from the backup", "[General]\r\nVersion=131075\r\ndisplayName=Lab Policy A\r\n");

        var item = Assert.Single(restorer.Run(new AdJobRequest { Gpos = [new AdGpoChoice { Guid = _ids[A] }] }, write: true, _log.Add));

        Assert.Equal(AdRestoreOutcomes.Done, item.Outcome);
        Assert.Equal(AdRestoreActions.Gpo, item.Action);
        var folder = Path.Combine(PoliciesFolder, A);
        Assert.Equal("registry.pol from the backup", File.ReadAllText(Path.Combine(folder, "Machine", "registry.pol")));
        var version = AdGpoRestorer.NextVersion(0x20003, 0x50001);
        Assert.Equal((6 << 16) | 4, version);
        Assert.Contains($"Version={version}", File.ReadAllText(Path.Combine(folder, "GPT.INI")), StringComparison.Ordinal);
        Assert.Equal([A, C], Directory.GetDirectories(PoliciesFolder).Select(Path.GetFileName).Order());
        Assert.Empty(_tracked);

        var gpc = _live.Find(_ids[A])!;
        Assert.Equal("Lab Policy A", gpc.Text("displayName"));
        Assert.Equal(version.ToString(System.Globalization.CultureInfo.InvariantCulture), gpc.Text("versionNumber"));
        Assert.Equal([1, 2, 3], gpc.Bytes("nTSecurityDescriptor"));
        Assert.Equal($"[LDAP://cn={A},cn=policies,cn=system,{Domain};0]", _live.Find(_ids["Lab"])!.Text("gPLink"));
        Assert.Equal(["files", "version", "modify", "modify", "acl", "link", "files"], item.Steps.Select(s => s.Operation));

        // versionNumber only once, raised: never back to the backup's (lower) version first.
        Assert.Single(item.Steps, s => s.Text.Contains("versionNumber", StringComparison.Ordinal));
        Assert.Contains(_log, l => l.StartsWith($"version {Path.Combine(folder, "GPT.INI")}: Version 327681 → {version} (user 6, computer 4)", StringComparison.Ordinal));
    }

    [Fact]
    public void A_gone_policy_is_re_created_with_its_name_and_its_files_and_linked_again()
    {
        var restorer = Restorer();
        var staging = Assert.Single(restorer.Prepare([new AdGpoChoice { Guid = _ids[B] }], _log.Add));
        Copy(staging.Folder, "B settings", "[General]\r\nVersion=65537\r\n");

        // The preview writes nothing and names every step.
        var plan = Assert.Single(restorer.Run(new AdJobRequest { Gpos = [new AdGpoChoice { Guid = _ids[B] }] }, write: false, _log.Add));
        Assert.Equal(AdRestoreOutcomes.Planned, plan.Outcome);
        Assert.Equal(AdObjectStates.Gone, plan.State);
        Assert.Empty(_live.Writes);
        Assert.False(Directory.Exists(Path.Combine(PoliciesFolder, B)));

        var item = Assert.Single(restorer.Run(new AdJobRequest { Gpos = [new AdGpoChoice { Guid = _ids[B] }] }, write: true, _log.Add));
        Assert.Equal(AdRestoreOutcomes.Done, item.Outcome);
        var gpc = _live.Find($"CN={B},{Policies}", false)!;
        Assert.NotEqual(_ids[B], gpc.Guid);
        Assert.NotNull(_live.Find($"CN=Machine,CN={B},{Policies}", false));
        Assert.NotNull(_live.Find($"CN=User,CN={B},{Policies}", false));
        Assert.Equal(((1 + 1) << 16 | (1 + 1)).ToString(System.Globalization.CultureInfo.InvariantCulture), gpc.Text("versionNumber"));
        Assert.Equal("B settings", File.ReadAllText(Path.Combine(PoliciesFolder, B, "Machine", "registry.pol")));
        Assert.Contains(item.Warnings, w => w.StartsWith("The policy container was re-created", StringComparison.Ordinal));
        Assert.DoesNotContain(item.Warnings, w => w.Contains("SID", StringComparison.Ordinal));
        Assert.Contains($"cn={B}", _live.Find(Domain, false)!.Text("gPLink"), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("files", item.Steps.Where(s => s.Text.StartsWith("deleted", StringComparison.Ordinal)).Select(s => s.Operation));
    }

    [Fact]
    public void A_deleted_policy_is_reanimated_with_the_dacl_its_tombstone_kept()
    {
        // Without the Recycle Bin the tombstone keeps nTSecurityDescriptor: neither the preview nor the restore rewrites it.
        _live.Add($"CN={B}\\0ADEL:{_ids[B]:D},CN=Deleted Objects,{Domain}", _ids[B], ("objectClass", ["top", "container", "groupPolicyContainer"]), ("isDeleted", ["TRUE"]),
            ("nTSecurityDescriptor", [new byte[] { 1, 2, 3 }]));
        var restorer = Restorer();
        var staging = Assert.Single(restorer.Prepare([new AdGpoChoice { Guid = _ids[B] }], _log.Add));
        Copy(staging.Folder, "B settings", "[General]\r\nVersion=65537\r\n");

        var plan = Assert.Single(restorer.Run(new AdJobRequest { Gpos = [new AdGpoChoice { Guid = _ids[B] }] }, write: false, _log.Add));
        Assert.Equal(AdObjectStates.Deleted, plan.State);
        Assert.Contains(plan.Steps, s => s.Operation == "reanimate");
        Assert.DoesNotContain(plan.Steps, s => s.Operation == "acl");

        var item = Assert.Single(restorer.Run(new AdJobRequest { Gpos = [new AdGpoChoice { Guid = _ids[B] }] }, write: true, _log.Add));
        Assert.Equal(AdRestoreOutcomes.Done, item.Outcome);
        Assert.Equal(_ids[B], _live.Find($"CN={B},{Policies}", false)!.Guid);
        Assert.DoesNotContain(_live.Writes, w => w.StartsWith("acl", StringComparison.Ordinal));
        Assert.DoesNotContain(item.Warnings, w => w.StartsWith("The policy container was re-created", StringComparison.Ordinal));
    }

    [Fact]
    public void A_failed_restore_puts_the_previous_files_back()
    {
        var restorer = Restorer();
        var staging = Assert.Single(restorer.Prepare([new AdGpoChoice { Guid = _ids[A] }], _log.Add));
        Copy(staging.Folder, "registry.pol from the backup", "[General]\r\nVersion=131075\r\n");
        _live.FailWrite = dn => dn.StartsWith($"CN={A}", StringComparison.OrdinalIgnoreCase);

        var item = Assert.Single(restorer.Run(new AdJobRequest { Gpos = [new AdGpoChoice { Guid = _ids[A] }] }, write: true, _log.Add));

        Assert.Equal(AdRestoreOutcomes.Failed, item.Outcome);
        Assert.Contains("InsufficientAccessRights (50)", item.Reason, StringComparison.Ordinal);
        Assert.Equal("live settings", File.ReadAllText(Path.Combine(PoliciesFolder, A, "Machine", "registry.pol")));
        Assert.Equal("registry.pol from the backup", File.ReadAllText(Path.Combine(staging.Folder, "Machine", "registry.pol")));
        Assert.False(Directory.Exists(Path.Combine(PoliciesFolder, A + ".bdfu-replaced")));
        Assert.Equal([staging.Folder], _tracked);
        Assert.Contains(_log, l => l.Contains("the previous files are back in place", StringComparison.Ordinal));
    }

    [Fact]
    public void Without_the_copied_files_nothing_is_changed()
    {
        var restorer = Restorer();
        restorer.Prepare([new AdGpoChoice { Guid = _ids[A] }], _log.Add);

        var item = Assert.Single(restorer.Run(new AdJobRequest { Gpos = [new AdGpoChoice { Guid = _ids[A] }] }, write: true, _log.Add));

        Assert.Equal(AdRestoreOutcomes.Failed, item.Outcome);
        Assert.Contains("has no GPT.INI: the files of Lab Policy A were not copied", item.Reason, StringComparison.Ordinal);
        Assert.Empty(_live.Writes);
        Assert.Equal("live settings", File.ReadAllText(Path.Combine(PoliciesFolder, A, "Machine", "registry.pol")));
    }

    [Fact]
    public void An_interrupted_restore_is_cleaned_up_at_unmount()
    {
        var mounts = new AdMounts(_env, new AgentLog(Path.Combine(_root, "agent.log")), _root);
        var id = Guid.NewGuid();
        File.WriteAllText(Path.Combine(mounts.Prepare(id, 1, _ => { }).Folder, "ntds.dit"), "database");
        mounts.Mount(id, new AdAccount { UserName = "BDFU-LAB\\Administrator", Password = "secret" }, TimeSpan.FromMinutes(60), TimeSpan.FromSeconds(5), _ => { }, TestContext.Current.CancellationToken);
        var staging = Path.Combine(PoliciesFolder, B + ".bdfu-new");
        var replaced = Path.Combine(PoliciesFolder, A + ".bdfu-replaced");
        Directory.CreateDirectory(staging);
        Directory.Move(Path.Combine(PoliciesFolder, A), replaced);
        mounts.TrackPolicyFolder(id, staging, true);
        mounts.TrackPolicyFolder(id, replaced, true);
        Assert.Contains("bdfu-replaced", File.ReadAllText(Path.Combine(_root, "ad-mounts.json")), StringComparison.Ordinal);

        mounts.Unmount(id, "test");

        Assert.False(Directory.Exists(staging));
        Assert.False(Directory.Exists(replaced));
        Assert.Equal("live settings", File.ReadAllText(Path.Combine(PoliciesFolder, A, "Machine", "registry.pol")));
    }

    [Fact]
    public void The_list_shows_each_policy_with_its_links_in_the_domain_and_on_sites_and_its_wmi_filter()
    {
        var list = Restorer().List();

        Assert.Equal(["Lab Policy A", "Lab Policy B", "Lab Policy C"], list.Policies.Select(p => p.Policy.DisplayName));
        var a = list.Policies[0];
        var lab = Assert.Single(a.Links);
        Assert.Equal(($"OU=Lab,{Domain}", false, false, false), (lab.Dn, lab.Site, lab.Linked, lab.Enforced));
        Assert.Null(a.WmiFilter);

        var c = list.Policies[2];
        Assert.Equal([($"CN=Branch,{Sites}", true, false, true), ($"CN=Main,{Sites}", true, true, false)],
            c.Links.Select(l => (l.Dn, l.Site, l.Linked, l.Enforced)).OrderBy(l => l.Dn));
        var filter = list.WmiFilters.Single(f => f.Guid == c.WmiFilter);
        Assert.Equal(("Servers only", Filter, AdObjectStates.Deleted), (filter.Name, filter.Id, filter.State));
        Assert.Equal([$@"root\CIMv2: {Query}"], filter.Queries);
        Assert.Equal(["Lab Policy C"], filter.UsedBy);

        var unused = list.WmiFilters.Single(f => f.Name == "Laptops");
        Assert.Equal((AdObjectStates.Changed, 0), (unused.State, unused.UsedBy.Count));
        Assert.Equal([@"root\CIMv2: SELECT * FROM Win32_Battery"], unused.LiveQueries);
        Assert.Equal(AdObjectStates.Unchanged, list.WmiFilters.Single(f => f.Name == "Desktops").State);
    }

    [Fact]
    public void A_policy_restore_brings_back_its_wmi_filter_and_its_link_on_a_site()
    {
        var restorer = Restorer();
        var staging = Assert.Single(restorer.Prepare([new AdGpoChoice { Guid = _ids[C] }], _log.Add));
        Copy(staging.Folder, "C settings", "[General]\r\nVersion=65537\r\n");

        var plan = Assert.Single(restorer.Run(new AdJobRequest { Gpos = [new AdGpoChoice { Guid = _ids[C] }] }, write: false, _log.Add));
        Assert.Contains(plan.Steps, s => s.Operation == "reanimate" && s.Target.StartsWith($"CN={Filter}", StringComparison.Ordinal));
        Assert.Contains(plan.Steps, s => s.Operation == "link" && s.Target == $"CN=Branch,{Sites}");
        Assert.DoesNotContain(plan.Steps, s => s.Target == $"CN=Main,{Sites}");
        Assert.Empty(_live.Writes);

        var item = Assert.Single(restorer.Run(new AdJobRequest { Gpos = [new AdGpoChoice { Guid = _ids[C] }] }, write: true, _log.Add));

        Assert.Equal(AdRestoreOutcomes.Done, item.Outcome);
        var filter = _live.Find(_ids[Filter])!;
        Assert.False(filter.Flag("isDeleted"));
        Assert.Equal(($"CN={Filter},{Som}", Filter), (filter.Dn, filter.Text("msWMI-ID")));
        Assert.Equal($"[LDAP://cn={C},cn=policies,cn=system,{Domain};2]", _live.Find(_ids["Branch"])!.Text("gPLink"));
    }

    [Fact]
    public void Without_the_wmi_filter_choice_the_filter_stays_deleted()
    {
        var restorer = Restorer();
        Copy(Assert.Single(restorer.Prepare([new AdGpoChoice { Guid = _ids[C] }], _log.Add)).Folder, "C settings", "[General]\r\nVersion=65537\r\n");

        var item = Assert.Single(restorer.Run(new AdJobRequest { Gpos = [new AdGpoChoice { Guid = _ids[C], WmiFilter = false }] }, write: true, _log.Add));

        Assert.Equal(AdRestoreOutcomes.Done, item.Outcome);
        Assert.True(_live.Find(_ids[Filter])!.Flag("isDeleted"));
    }

    [Fact]
    public void A_refused_link_on_a_site_is_a_warning_and_the_policy_is_still_restored()
    {
        _live.FailWrite = dn => dn.StartsWith("CN=Branch,", StringComparison.Ordinal);
        var restorer = Restorer();
        Copy(Assert.Single(restorer.Prepare([new AdGpoChoice { Guid = _ids[C] }], _log.Add)).Folder, "C settings", "[General]\r\nVersion=65537\r\n");

        var item = Assert.Single(restorer.Run(new AdJobRequest { Gpos = [new AdGpoChoice { Guid = _ids[C] }] }, write: true, _log.Add));

        Assert.Equal(AdRestoreOutcomes.Done, item.Outcome);
        Assert.Contains(item.Warnings, w => w.StartsWith("Not linked to the site Branch again: LDAP modify", StringComparison.Ordinal) && w.Contains("Enterprise Admins", StringComparison.Ordinal));
        Assert.Equal("C settings", File.ReadAllText(Path.Combine(PoliciesFolder, C, "Machine", "registry.pol")));
    }

    [Theory]
    [InlineData("1;3;10;5;WQL;root\\CIMv2;SEL;X;", new[] { "root\\CIMv2: SEL;X" })]
    [InlineData("2;3;10;3;WQL;root\\CIMv2;abc;3;10;2;WQL;root\\WMI;de;", new[] { "root\\CIMv2: abc", "root\\WMI: de" })]
    [InlineData("not a filter", new[] { "not a filter" })]
    [InlineData("1;3;10;99;WQL;root;short;", new[] { "1;3;10;99;WQL;root;short;" })]
    public void The_queries_of_a_wmi_filter_are_read_from_its_parameter(string parm2, string[] queries) =>
        Assert.Equal(queries, AdGpoRestorer.WmiQueries(parm2));

    [Theory]
    [InlineData("[DC=bdfu-lab,DC=local;{42AA770B-453E-49ED-A98C-6AD647C40F6A};0]", "{42AA770B-453E-49ED-A98C-6AD647C40F6A}")]
    [InlineData(" ", null)]
    [InlineData(null, null)]
    public void The_filter_id_comes_from_gpcwqlfilter(string? value, string? id) => Assert.Equal(id, AdGpoRestorer.WmiFilterId(value));

    [Theory]
    [InlineData("[General]\r\nVersion=7\r\ndisplayName=Ünïcode\r\n", "[General]\r\nVersion=65538\r\ndisplayName=Ünïcode\r\n")]
    [InlineData("[General]\r\ndisplayName=x\r\n", "[General]\r\nVersion=65538\r\ndisplayName=x\r\n")]
    [InlineData("", "[General]\r\nVersion=65538\r\n")]
    public void The_version_is_written_into_gpt_ini_keeping_the_rest(string before, string after)
    {
        var latin1 = Encoding.GetEncoding(28591);
        Assert.Equal(latin1.GetBytes(after), AdGpoRestorer.WithVersion(latin1.GetBytes(before), 65538));
    }

    private AdGpoRestorer Restorer() => new(_env, _backup, _live, Domain, _schema, recycleBin: false, (folder, add) =>
    {
        _tracked.Remove(folder);
        if (add)
        {
            _tracked.Add(folder);
        }
    });

    private static void Copy(string folder, string registry, string gptIni)
    {
        Directory.CreateDirectory(Path.Combine(folder, "Machine"));
        File.WriteAllText(Path.Combine(folder, "Machine", "registry.pol"), registry);
        File.WriteAllText(Path.Combine(folder, "GPT.INI"), gptIni);
    }

    private void Seed()
    {
        Guid Id(string name) => _ids.TryGetValue(name, out var id) ? id : _ids[name] = Guid.NewGuid();
        object[] Classes(params string[] classes) => ["top", .. classes];
        var linkA = $"[LDAP://cn={A},cn=policies,cn=system,{Domain};0]";
        var linkB = $"[LDAP://cn={B},cn=policies,cn=system,{Domain};0]";
        var linkC = $"[LDAP://cn={C},cn=policies,cn=system,{Domain};2]";
        var parm2 = $@"1;3;10;{Query.Length};WQL;root\CIMv2;{Query};";
        foreach (var directory in new[] { _backup, _live })
        {
            var live = directory == _live;
            directory.Add(Domain, Id("domain"), ("objectClass", Classes("domain", "domainDNS")), ("gPLink", [live ? string.Empty : linkB]));
            directory.Add("CN=System," + Domain, Id("System"), ("objectClass", Classes("container")));
            directory.Add(Policies, Id("Policies"), ("objectClass", Classes("container")));
            // GPMC leaves a single space when it removes the last link.
            directory.Add("OU=Lab," + Domain, Id("Lab"), ("objectClass", Classes("organizationalUnit")), ("gPLink", [live ? " " : linkA]));
            directory.Add("CN=Deleted Objects," + Domain, Id("Deleted Objects"), ("objectClass", Classes("container")));
            directory.Add("CN=WMIPolicy,CN=System," + Domain, Id("WMIPolicy"), ("objectClass", Classes("container")));
            directory.Add(Som, Id("SOM"), ("objectClass", Classes("container")));
            directory.Add("CN=Configuration," + Domain, Id("Configuration"), ("objectClass", Classes("configuration")));
            directory.Add(Sites, Id("Sites"), ("objectClass", Classes("sitesContainer")));
            // C is linked (enforced) to two sites; the link on Branch was removed after the backup.
            directory.Add("CN=Branch," + Sites, Id("Branch"), ("objectClass", Classes("site")), ("gPLink", [live ? " " : linkC]));
            directory.Add("CN=Main," + Sites, Id("Main"), ("objectClass", Classes("site")), ("gPLink", [$"[LDAP://cn={C},cn=policies,cn=system,DC=bdfu-lab,DC=local;0]"]));
            directory.Add($"CN={{0B7F3C1D-2E4A-4B5C-9D6E-7F8091A2B3C4}},{Som}", Id("Laptops"), ("objectClass", Classes("msWMI-Som")), ("msWMI-Name", ["Laptops"]),
                ("msWMI-ID", ["{0B7F3C1D-2E4A-4B5C-9D6E-7F8091A2B3C4}"]),
                ("msWMI-Parm2", [live ? @"1;3;10;27;WQL;root\CIMv2;SELECT * FROM Win32_Battery;" : @"1;3;10;35;WQL;root\CIMv2;SELECT * FROM Win32_PortableBattery;"]));

            // The same on both sides; its objectCategory is a DN value, which a DC returns as <GUID=…>;DN only when asked to.
            directory.Add($"CN={{6A1F0B2C-3D4E-4F50-8A6B-7C8D9E0F1A2B}},{Som}", Id("Desktops"), ("objectClass", Classes("msWMI-Som")), ("msWMI-Name", ["Desktops"]),
                ("msWMI-ID", ["{6A1F0B2C-3D4E-4F50-8A6B-7C8D9E0F1A2B}"]), ("msWMI-Parm2", [@"1;3;10;35;WQL;root\CIMv2;SELECT * FROM Win32_SystemEnclosure;"]),
                ("objectCategory", [$"<GUID={Id("ms-WMI-Som"):D}>;CN=ms-WMI-Som,CN=Schema,CN=Configuration,{Domain}"]));
        }

        // The WMI filter of C, deleted after the backup.
        object[] filterClass = Classes("msWMI-Som");
        _backup.Add($"CN={Filter},{Som}", Id(Filter), ("objectClass", filterClass), ("cn", [Filter]), ("msWMI-Name", ["Servers only"]), ("msWMI-ID", [Filter]),
            ("msWMI-Parm1", ["Member servers"]), ("msWMI-Parm2", [parm2]));
        _live.Add($"CN={Filter}\\0ADEL:{Id(Filter):D},CN=Deleted Objects,{Domain}", Id(Filter), ("objectClass", filterClass), ("isDeleted", ["TRUE"]),
            ("lastKnownParent", [Som]), ("msWMI-ID", [Filter]));

        foreach (var (name, display, directory, version) in new[]
        {
            (A, "Lab Policy A", _backup, 0x20003), (A, "Lab Policy A (changed)", _live, 0x50001), (B, "Lab Policy B", _backup, 0x10001),
            (C, "Lab Policy C", _backup, 0x10001), (C, "Lab Policy C", _live, 0x10001),
        })
        {
            var gpc = directory.Add($"CN={name},{Policies}", Id(name), ("objectClass", Classes("container", "groupPolicyContainer")), ("cn", [name]), ("displayName", [display]),
                ("versionNumber", [version.ToString(System.Globalization.CultureInfo.InvariantCulture)]), ("flags", ["0"]),
                ("gPCFileSysPath", [$@"\\bdfu-lab.local\SysVol\bdfu-lab.local\Policies\{name}"]), ("nTSecurityDescriptor", [directory == _backup ? new byte[] { 1, 2, 3 } : [9, 9]]));
            if (name == C)
            {
                gpc.Attributes["gPCWQLFilter"] = [$"[bdfu-lab.local;{Filter};0]"];
            }

            directory.Add($"CN=User,{gpc.Dn}", Id(name + "/User"), ("objectClass", Classes("container")));
            directory.Add($"CN=Machine,{gpc.Dn}", Id(name + "/Machine"), ("objectClass", Classes("container")));
        }

        // The live files of policy A.
        Copy(Path.Combine(PoliciesFolder, A), "live settings", "[General]\r\nVersion=327681\r\ndisplayName=Lab Policy A (changed)\r\n");
        Copy(Path.Combine(PoliciesFolder, C), "C live", "[General]\r\nVersion=65537\r\n");
    }
}
