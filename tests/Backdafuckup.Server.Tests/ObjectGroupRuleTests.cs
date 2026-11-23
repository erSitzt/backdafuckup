using Backdafuckup.Contracts;
using Backdafuckup.Server.Security;

namespace Backdafuckup.Server.Tests;

/// <summary>The rules of object groups against VMs and computers (spec 2026-11-23-1344, F1).</summary>
public sealed class ObjectGroupRuleTests
{
    private static readonly Guid Pool = Guid.NewGuid();
    private static readonly Guid VCenter = Guid.NewGuid();

    private static readonly GroupObject XenVm = new("vm", "0b1c", "dev-sql01", Pool, "Lab pool", null, ["dev", "sql"]);
    private static readonly GroupObject VSphereVm = new("vm", "4211", "app-test", VCenter, "vCenter", "Datacenter/vm/dev/sql", []);
    private static readonly GroupObject Computer = new("computer", "computer-1", "PC-07", Guid.NewGuid(), "Computers", null, []);

    private static string? Why(string kind, string value, GroupObject obj) => ObjectGroupResolver.Why(new ObjectGroupRuleDto(kind, value), obj);

    [Fact]
    public void A_name_pattern_matches_whole_names_with_star_and_question_mark_ignoring_case()
    {
        Assert.Equal("name matches DEV-sql*", Why(ObjectGroupRuleKinds.Name, "DEV-sql*", XenVm));
        Assert.NotNull(Why(ObjectGroupRuleKinds.Name, "dev-sql0?", XenVm));
        Assert.Null(Why(ObjectGroupRuleKinds.Name, "sql*", XenVm));
        Assert.Null(Why(ObjectGroupRuleKinds.Name, "dev-sql0", XenVm));
        Assert.Null(Why(ObjectGroupRuleKinds.Name, "dev.sql01", new GroupObject("vm", "x", "dev-sql01", Pool, null, null, [])));
    }

    [Fact]
    public void An_xcpng_tag_and_a_vsphere_folder_with_its_subfolders_match_only_their_platform()
    {
        Assert.Equal("XCP-ng tag SQL", Why(ObjectGroupRuleKinds.XenTag, "SQL", XenVm));
        Assert.Null(Why(ObjectGroupRuleKinds.XenTag, "prod", XenVm));
        Assert.Null(Why(ObjectGroupRuleKinds.XenTag, "dev", VSphereVm));

        Assert.Equal("vSphere folder Datacenter/vm/dev", Why(ObjectGroupRuleKinds.VSphereFolder, "/Datacenter/vm/dev/", VSphereVm));
        Assert.NotNull(Why(ObjectGroupRuleKinds.VSphereFolder, "Datacenter/vm/dev/sql", VSphereVm));
        Assert.Null(Why(ObjectGroupRuleKinds.VSphereFolder, "Datacenter/vm/de", VSphereVm));
        Assert.Null(Why(ObjectGroupRuleKinds.VSphereFolder, "Datacenter/vm/dev", XenVm));
    }

    [Fact]
    public void A_connection_rule_takes_its_vms_and_the_computers_rule_every_computer()
    {
        Assert.Equal("a VM of Lab pool", Why(ObjectGroupRuleKinds.Connection, Pool.ToString(), XenVm));
        Assert.Null(Why(ObjectGroupRuleKinds.Connection, Pool.ToString(), VSphereVm));
        Assert.Equal("a computer", Why(ObjectGroupRuleKinds.Computers, string.Empty, Computer));
        Assert.Null(Why(ObjectGroupRuleKinds.Computers, string.Empty, XenVm));
    }

    [Fact]
    public void Bad_rules_are_named()
    {
        Assert.Null(ObjectGroupResolver.Problem(new ObjectGroupRuleDto(ObjectGroupRuleKinds.Computers, string.Empty)));
        Assert.Contains("needs a value", ObjectGroupResolver.Problem(new ObjectGroupRuleDto(ObjectGroupRuleKinds.Name, " ")), StringComparison.Ordinal);
        Assert.Contains("by its id", ObjectGroupResolver.Problem(new ObjectGroupRuleDto(ObjectGroupRuleKinds.Connection, "Lab pool")), StringComparison.Ordinal);
        Assert.Contains("no rule kind 'colour'", ObjectGroupResolver.Problem(new ObjectGroupRuleDto("colour", "blue")), StringComparison.Ordinal);
    }
}
