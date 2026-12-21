using Backdafuckup.Agent.Core;
using Backdafuckup.Agent.Protocol;

namespace Backdafuckup.Agent.Tests;

/// <summary>Permissions of AD objects: security descriptors read entry by entry, compared with the backup, and restored.</summary>
public sealed class AdPermissionTests
{
    private const string Domain = "DC=corp,DC=example";
    private const string Lab = "OU=Lab," + Domain;
    private const string Delegated = "OU=Delegated," + Lab;
    private const string Plain = "OU=Plain," + Lab;
    private const string DomainSid = "S-1-5-21-1111111111-2222222222-3333333333";
    private const string Admins = DomainSid + "-512";
    private const string GroupA = DomainSid + "-1101";
    private const string GroupB = DomainSid + "-1102";
    private const string Everyone = "S-1-1-0";
    private const string AuthenticatedUsers = "S-1-5-11";
    private const int ReadMask = 0x20094;
    private const int FullControl = 0xF01FF;

    private static readonly Guid ResetPassword = Guid.Parse("00299570-246d-11d0-a768-00aa006e0529");
    private static readonly Guid UserClass = Guid.Parse("bf967aba-0de6-11d0-a285-00aa003049e2");

    /// <summary>
    /// An OU of the lab read with owner, group, DACL and SACL (the lab's domain SID replaced by <see cref="DomainSid"/>):
    /// the default entries of an OU, one audit entry for descendant users, and what it inherits.
    /// </summary>
    private const string SpikeOu =
        "AQAUjDgHAABUBwAAFAAAALQAAAAEAKAAAwAAAAdKKAAgAAAAAgAAALp6lr/mDdARooUAqgAwSeIBAQAAAAAAAQAAAAAHUjgAIAAAAAMAAAC+" +
        "Ow7z8J/REbYDAAD4A2fBpXqWv+YN0BGihQCqADBJ4gEBAAAAAAABAAAAAAdSOAAgAAAAAwAAAL87DvPwn9ERtgMAAPgDZ8Glepa/5g3QEaKF" +
        "AKoAMEniAQEAAAAAAAEAAAAABACEBiMAAAAFACwAAwAAAAEAAAAUzChINxS8RZsHrW8BXl8oAQIAAAAAAAUgAAAAJAIAAAUALAADAAAAAQAA" +
        "AIZ6lr/mDdARooUAqgAwSeIBAgAAAAAABSAAAAAkAgAABQAsAAMAAAABAAAAnHqWv+YN0BGihQCqADBJ4gECAAAAAAAFIAAAACQCAAAFACwA" +
        "AwAAAAEAAACoepa/5g3QEaKFAKoAMEniAQIAAAAAAAUgAAAAJgIAAAUALAADAAAAAQAAALp6lr/mDdARooUAqgAwSeIBAgAAAAAABSAAAAAk" +
        "AgAAAAAkAP8BDwABBQAAAAAABRUAAADHNTpCjmt0hFWhrsYAAgAAAAAUAJQAAgABAQAAAAAABQkAAAAAABQAlAACAAEBAAAAAAAFCwAAAAAA" +
        "FAD/AQ8AAQEAAAAAAAUSAAAABRo8ABAAAAADAAAAAEIWTMAg0BGnaACqAG4FKRTMKEg3FLxFmwetbwFeXygBAgAAAAAABSAAAAAqAgAABRo8" +
        "ABAAAAADAAAAAEIWTMAg0BGnaACqAG4FKbp6lr/mDdARooUAqgAwSeIBAgAAAAAABSAAAAAqAgAABRo8ABAAAAADAAAAECAgX6V50BGQIADA" +
        "T8LUzxTMKEg3FLxFmwetbwFeXygBAgAAAAAABSAAAAAqAgAABRo8ABAAAAADAAAAECAgX6V50BGQIADAT8LUz7p6lr/mDdARooUAqgAwSeIB" +
        "AgAAAAAABSAAAAAqAgAABRo8ABAAAAADAAAAQMIKvKl50BGQIADAT8LUzxTMKEg3FLxFmwetbwFeXygBAgAAAAAABSAAAAAqAgAABRo8ABAA" +
        "AAADAAAAQMIKvKl50BGQIADAT8LUz7p6lr/mDdARooUAqgAwSeIBAgAAAAAABSAAAAAqAgAABRo8ABAAAAADAAAAQi+6WaJ50BGQIADAT8LT" +
        "zxTMKEg3FLxFmwetbwFeXygBAgAAAAAABSAAAAAqAgAABRo8ABAAAAADAAAAQi+6WaJ50BGQIADAT8LTz7p6lr/mDdARooUAqgAwSeIBAgAA" +
        "AAAABSAAAAAqAgAABRo8ABAAAAADAAAA+IhwA+EK0hG0IgCgyWj5ORTMKEg3FLxFmwetbwFeXygBAgAAAAAABSAAAAAqAgAABRo8ABAAAAAD" +
        "AAAA+IhwA+EK0hG0IgCgyWj5Obp6lr/mDdARooUAqgAwSeIBAgAAAAAABSAAAAAqAgAABRI4ADAAAAABAAAAD9ZHW5BgskCfNypN6I8wYwEF" +
        "AAAAAAAFFQAAAMc1OkKOa3SEVaGuxg4CAAAFEjgAMAAAAAEAAAAP1kdbkGCyQJ83Kk3ojzBjAQUAAAAAAAUVAAAAxzU6Qo5rdIRVoa7GDwIA" +
        "AAUaOAAIAAAAAwAAAKZtAps8DVxGi+5RmdcWXLqGepa/5g3QEaKFAKoAMEniAQEAAAAAAAMAAAAABRo4AAgAAAADAAAApm0CmzwNXEaL7lGZ" +
        "1xZcuoZ6lr/mDdARooUAqgAwSeIBAQAAAAAABQoAAAAFGjgAEAAAAAMAAABtnsa3xyzSEYVOAKDJg/YIhnqWv+YN0BGihQCqADBJ4gEBAAAA" +
        "AAAFCQAAAAUaOAAQAAAAAwAAAG2exrfHLNIRhU4AoMmD9gicepa/5g3QEaKFAKoAMEniAQEAAAAAAAUJAAAABRo4ABAAAAADAAAAbZ7Gt8cs" +
        "0hGFTgCgyYP2CLp6lr/mDdARooUAqgAwSeIBAQAAAAAABQkAAAAFGjgAIAAAAAMAAACTexvqSF7VRrxsTfT9p4o1hnqWv+YN0BGihQCqADBJ" +
        "4gEBAAAAAAAFCgAAAAUaLACUAAIAAgAAABTMKEg3FLxFmwetbwFeXygBAgAAAAAABSAAAAAqAgAABRosAJQAAgACAAAAnHqWv+YN0BGihQCq" +
        "ADBJ4gECAAAAAAAFIAAAACoCAAAFGiwAlAACAAIAAAC6epa/5g3QEaKFAKoAMEniAQIAAAAAAAUgAAAAKgIAAAUTKAAwAAAAAQAAAOXDeD+a" +
        "971GoLidGBFt3HkBAQAAAAAABQoAAAAFEigAMAEAAAEAAADeR+aRb9lwS5VX1j/088zYAQEAAAAAAAUKAAAAABIkAP8BDwABBQAAAAAABRUA" +
        "AADHNTpCjmt0hFWhrsYHAgAAABIYAAQAAAABAgAAAAAABSAAAAAqAgAAABIYAL0BDwABAgAAAAAABSAAAAAgAgAAAQUAAAAAAAUVAAAAxzU6" +
        "Qo5rdIRVoa7GAAIAAAEFAAAAAAAFFQAAAMc1OkKOa3SEVaGuxgACAAA=";

    private readonly InMemoryDirectory _backup = new("dc1.corp.example:50000", Domain);
    private readonly InMemoryDirectory _live = new("dc1.corp.example:389", Domain);
    private readonly List<string> _log = [];
    private readonly AdSchema _schema = new(
        [
            new AdAttributeInfo { Name = "description", Syntax = "2.5.5.12" },
            new AdAttributeInfo { Name = "adminCount", Syntax = "2.5.5.9" },
            new AdAttributeInfo { Name = "sAMAccountName", Syntax = "2.5.5.12" },
        ],
        new Dictionary<Guid, string> { [UserClass] = "user", [ResetPassword] = "Reset Password" });

    private readonly Guid _delegated = Guid.NewGuid();
    private readonly Guid _plain = Guid.NewGuid();
    private readonly Guid _user = Guid.NewGuid();

    // The backup: Domain Admins own the OU; group A may reset the passwords of users below it; denied for group B: delete
    // tree; changes to users are audited.
    private readonly byte[] _resetA = Ace(5, 0x0A, 0x100, GroupA, ResetPassword, UserClass);
    private readonly byte[] _denyB = Ace(1, 0x00, 0x40, GroupB);
    private readonly byte[] _adminsFull = Ace(0, 0x00, FullControl, Admins);
    private readonly byte[] _inheritedRead = Ace(0, 0x10, ReadMask, AuthenticatedUsers);
    private readonly byte[] _auditUsers = Ace(7, 0x4A, 0x20, Everyone, null, UserClass);

    // Live since then: group B owns it, group B may read, and the delegation, the deny and the audit entry are gone.
    private readonly byte[] _readB = Ace(0, 0x00, ReadMask, GroupB);

    public AdPermissionTests()
    {
        foreach (var directory in new[] { _backup, _live })
        {
            directory.Add(Domain, Guid.Parse("00000000-0000-0000-0000-000000000001"), ("objectClass", ["top", "domainDNS"]));
            directory.Add(Lab, Guid.Parse("00000000-0000-0000-0000-000000000002"), ("objectClass", ["top", "organizationalUnit"]));
            Group(directory, "Domain Admins", Admins, "00000000-0000-0000-0000-000000000003");
            Group(directory, "LabGroupA", GroupA, "00000000-0000-0000-0000-000000000004");
            Group(directory, "LabGroupB", GroupB, "00000000-0000-0000-0000-000000000005");

            // Every domain has foreign security principals named by their SID, among them Authenticated Users.
            directory.Add("CN=ForeignSecurityPrincipals," + Domain, Guid.Parse("00000000-0000-0000-0000-000000000006"), ("objectClass", ["top", "container"]));
            directory.Add($"CN={AuthenticatedUsers},CN=ForeignSecurityPrincipals,{Domain}", Guid.Parse("00000000-0000-0000-0000-000000000007"),
                ("objectClass", ["top", "foreignSecurityPrincipal"]), ("objectSid", [AdPermissionReader.Binary(AuthenticatedUsers)!]));
        }

        _backup.Add(Delegated, _delegated, ("objectClass", ["top", "organizationalUnit"]), ("description", ["Help desk"]),
            ("nTSecurityDescriptor", [Descriptor(Admins, [_resetA, _adminsFull, _denyB, _inheritedRead], [_auditUsers])]));
        _live.Add(Delegated, _delegated, ("objectClass", ["top", "organizationalUnit"]), ("description", ["Help desk"]),
            ("nTSecurityDescriptor", [Descriptor(GroupB, [_adminsFull, _readB, _inheritedRead], [])]));

        // The same on both sides.
        foreach (var directory in new[] { _backup, _live })
        {
            directory.Add(Plain, _plain, ("objectClass", ["top", "organizationalUnit"]),
                ("nTSecurityDescriptor", [Descriptor(Admins, [_adminsFull, _inheritedRead], [])]));
        }

        // A user only in the backup, with its own permissions; AD gives a new one the class's defaults.
        _backup.Add("CN=lab-user09," + Plain, _user, ("objectClass", ["top", "person", "organizationalPerson", "user"]), ("sAMAccountName", ["lab-user09"]),
            ("nTSecurityDescriptor", [Descriptor(Admins, [_adminsFull, Ace(0, 0x00, ReadMask, GroupA), _inheritedRead], [])]));
        _live.NewObjectDescriptor = Descriptor(Admins, [Ace(0, 0x00, FullControl, "S-1-5-32-548"), _inheritedRead], []);
    }

    [Fact]
    public void The_spike_descriptor_is_read_entry_by_entry()
    {
        var descriptor = AdSecurityDescriptor.Parse(Convert.FromBase64String(SpikeOu))!;

        Assert.False(descriptor.Protected);
        Assert.Equal(Admins, AdText.Sid(descriptor.Owner!));
        Assert.Equal(35, descriptor.Dacl!.Count);
        Assert.Equal(9, descriptor.Dacl.Count(a => !AdSecurity.IsInherited(a)));
        Assert.Equal(3, descriptor.Sacl!.Count);

        var names = new Dictionary<string, string> { [Admins] = "Domain Admins", ["S-1-5-32-548"] = "Account Operators" };
        var entries = descriptor.Dacl.Select(a => AdSecurity.Describe(a, s => names.GetValueOrDefault(s), _schema.GuidName)).ToList();
        var admins = Assert.Single(entries, e => e.Trustee == "Domain Admins" && !e.Inherited);
        Assert.Equal(("allow", "Full control", "This object only"), (admins.Type, admins.Rights, admins.AppliesTo));
        Assert.Contains(entries, e => e is { Trustee: "Authenticated Users", Rights: "Read", Inherited: false });
        Assert.Contains(entries, e => e is { Trustee: "SYSTEM", Rights: "Full control" });
        Assert.Contains(entries, e => e is { Trustee: "Account Operators", Rights: "Create child, Delete child: user", AppliesTo: "This object only" });

        var audit = AdSecurity.Describe(descriptor.Sacl.First(a => !AdSecurity.IsInherited(a)), _ => null, _schema.GuidName);
        Assert.Equal(("Everyone", "audit success", "Write property", "Descendant user objects"), (audit.Trustee, audit.Type, audit.Rights, audit.AppliesTo));
    }

    [Fact]
    public void A_descriptor_written_and_read_again_is_the_same()
    {
        var descriptor = AdSecurityDescriptor.Parse(Convert.FromBase64String(SpikeOu))!;
        var again = AdSecurityDescriptor.Parse(descriptor.ToBytes())!;

        Assert.Equal(descriptor.Control, again.Control);
        Assert.Equal(descriptor.Owner, again.Owner);
        Assert.Equal(descriptor.Group, again.Group);
        Assert.Equal(descriptor.Dacl!.Select(AdSecurity.Key), again.Dacl!.Select(AdSecurity.Key));
        Assert.Equal(descriptor.Sacl!.Select(AdSecurity.Key), again.Sacl!.Select(AdSecurity.Key));
        Assert.Null(AdSecurityDescriptor.Parse([1, 0, 4]));
        Assert.Equal(Convert.FromHexString("010500000000000515000000C7F33A4252A6758415B6AAC64C040000"), AdPermissionReader.Binary("S-1-5-21-1111159751-2222302802-3333076501-1100"));
    }

    [Fact]
    public void The_object_view_compares_owner_entries_and_audit_entries()
    {
        var permissions = new AdQueries(_backup, _live, Domain).Object(_delegated, _schema).Permissions!;

        Assert.True(permissions.Changed);
        Assert.True(permissions.OwnerChanged);
        Assert.Equal(("Domain Admins", "LabGroupB"), (permissions.OwnerBackup, permissions.OwnerLive));
        Assert.Equal(
            [
                ("LabGroupA", "allow", "Reset Password", "Descendant user objects", "backup", false),
                ("Domain Admins", "allow", "Full control", "This object only", "both", false),
                ("LabGroupB", "deny", "Delete tree", "This object only", "backup", false),
                ("LabGroupB", "allow", "Read", "This object only", "live", false),
                ("Authenticated Users", "allow", "Read", "This object only", "both", true),
            ],
            permissions.Entries.Select(e => (e.Trustee, e.Type, e.Rights, e.AppliesTo, e.Where, e.Inherited)));
        var audit = Assert.Single(permissions.Audit);
        Assert.Equal(("Everyone", "audit success", "backup"), (audit.Trustee, audit.Type, audit.Where));
        Assert.False(permissions.AuditUnreadable);

        var same = new AdQueries(_backup, _live, Domain).Object(_plain, _schema).Permissions!;
        Assert.False(same.Changed);
        Assert.All(same.Entries, e => Assert.Equal("both", e.Where));
    }

    [Fact]
    public void Without_the_right_to_read_audit_entries_only_the_permissions_are_compared()
    {
        _live.SaclUnreadable = true;

        var permissions = new AdQueries(_backup, _live, Domain).Object(_delegated, _schema).Permissions!;

        Assert.True(permissions.AuditUnreadable);
        Assert.Empty(permissions.Audit);
        Assert.Equal(5, permissions.Entries.Count);
    }

    [Fact]
    public void The_search_state_permissions_finds_the_objects_whose_permissions_differ()
    {
        var request = new AdJobRequest { BaseDn = Lab, Subtree = true, PageSize = 100, States = [AdSearchFilters.Permissions] };

        var (entries, _, scanned) = new AdQueries(_backup, _live, Domain).Search(request);

        var entry = Assert.Single(entries);
        Assert.Equal((_delegated, true, AdObjectStates.Unchanged), (entry.Guid, entry.PermissionsChanged, entry.State));
        Assert.True(scanned >= 3);

        // Without the state the permissions are not compared.
        var (all, _, _) = new AdQueries(_backup, _live, Domain).Search(new AdJobRequest { BaseDn = Lab, Subtree = true, PageSize = 100 });
        Assert.All(all, e => Assert.Null(e.PermissionsChanged));
    }

    [Fact]
    public void A_restore_adds_the_chosen_entries_and_removes_only_the_ticked_ones()
    {
        var choice = new AdPermissionChoice { Add = [AdSecurity.Key(_resetA), AdSecurity.Key(_denyB)] };

        var plan = Run(_delegated, choice, write: false);
        var step = Assert.Single(plan.Steps);
        Assert.Equal(("permissions", Delegated), (step.Operation, step.Target));
        Assert.Equal("add allow LabGroupA: Reset Password (descendant user objects); add deny LabGroupB: Delete tree (this object only)", step.Text);
        Assert.Empty(_live.Writes);

        var item = Run(_delegated, choice, write: true);

        Assert.Equal(AdRestoreOutcomes.Done, item.Outcome);
        Assert.Equal([$"acl {Delegated}"], _live.Writes);
        var live = Live(Delegated);
        // The deny first, then the allows as they were; group B's read stays (not ticked); the inherited entry stays the DC's.
        Assert.Equal(Hex([_denyB, _adminsFull, _readB, _resetA, _inheritedRead]), Hex(live.Dacl!));
        Assert.Equal(GroupB, AdText.Sid(live.Owner!));
        Assert.Empty(live.Sacl!);
    }

    [Fact]
    public void Owner_protection_removals_and_audit_entries_are_restored_when_ticked()
    {
        var choice = new AdPermissionChoice
        {
            Remove = [AdSecurity.Key(_readB)],
            Owner = true,
            AuditAdd = [AdSecurity.Key(_auditUsers)],
        };

        var item = Run(_delegated, choice, write: true);

        // The owner on its own, so that a refused owner leaves the entries written.
        Assert.Equal([$"acl {Delegated}: Dacl, Sacl", $"acl {Delegated}: Owner"], _live.Writes);
        Assert.Equal(
            [
                ("permissions", "remove allow LabGroupB: Read (this object only); add audit success Everyone: Write property (descendant user objects)"),
                ("owner", "LabGroupB → Domain Admins"),
            ],
            item.Steps.Select(s => (s.Operation, s.Text)));
        var live = Live(Delegated);
        Assert.Equal(Admins, AdText.Sid(live.Owner!));
        Assert.Equal(Hex([_adminsFull, _inheritedRead]), Hex(live.Dacl!));
        Assert.Equal(Hex([_auditUsers]), Hex(live.Sacl!));
    }

    [Fact]
    public void Audit_entries_are_not_written_without_the_right_to_read_them()
    {
        _live.SaclUnreadable = true;

        var item = Run(_delegated, new AdPermissionChoice { AuditAdd = [AdSecurity.Key(_auditUsers)], Owner = true }, write: true);

        Assert.Contains(item.Warnings, w => w.Contains("Audit entries not restored", StringComparison.Ordinal) && w.Contains("dc1.corp.example:389", StringComparison.Ordinal));
        Assert.Equal([$"acl {Delegated}: Owner"], _live.Writes);
    }

    [Fact]
    public void Inheritance_turned_off_in_the_backup_is_turned_off_again()
    {
        var protectedBackup = AdSecurityDescriptor.Parse(_backup.Find(Plain, false)!.Bytes("nTSecurityDescriptor"))!;
        protectedBackup.Control |= AdSecurityDescriptor.DaclProtected;
        protectedBackup.Dacl = [_adminsFull];
        _backup.Find(Plain, false)!.Attributes["nTSecurityDescriptor"] = [protectedBackup.ToBytes()];

        var item = Run(_plain, new AdPermissionChoice { Protection = true }, write: true);

        Assert.Equal("inherits from the parent: yes → no", Assert.Single(item.Steps).Text);
        var live = Live(Plain);
        Assert.True(live.Protected);
        Assert.Equal(Hex([_adminsFull]), Hex(live.Dacl!));
    }

    [Fact]
    public void An_object_that_comes_back_takes_its_permissions_from_the_backup()
    {
        var request = new AdJobRequest { Recreate = true, Objects = [new AdRestoreObject { Guid = _user }] };

        var plan = Restorer().Run(request, write: false, _log.Add).Single();
        Assert.Equal("as in the backup: owner Domain Admins, 2 explicit permission entries, inherits from the parent: yes", plan.Steps.Single(s => s.Operation == "permissions").Text);

        var item = Restorer().Run(request, write: true, _log.Add).Single();

        Assert.Equal(AdRestoreOutcomes.Done, item.Outcome);
        // The SID of a builtin group that is not in the directory shows as it is.
        Assert.Equal("add allow Domain Admins: Full control (this object only); add allow LabGroupA: Read (this object only); remove allow S-1-5-32-548: Full control (this object only)",
            item.Steps.Single(s => s.Operation == "permissions").Text);
        var live = Live("CN=lab-user09," + Plain);
        Assert.Equal(Hex([_adminsFull, Ace(0, 0x00, ReadMask, GroupA), _inheritedRead]), Hex(live.Dacl!));
    }

    [Fact]
    public void A_refused_owner_is_a_warning_and_the_entries_are_written()
    {
        _live.RefuseOwner = true;

        var item = Run(_delegated, new AdPermissionChoice { Remove = [AdSecurity.Key(_readB)], Owner = true }, write: true);

        Assert.Equal(AdRestoreOutcomes.Done, item.Outcome);
        Assert.Contains(item.Warnings, w => w.Contains("ConstraintViolation", StringComparison.Ordinal));
        Assert.Equal([true, false], item.Steps.Select(s => s.Done));
        Assert.Equal(Hex([_adminsFull, _inheritedRead]), Hex(Live(Delegated).Dacl!));
        Assert.Equal(GroupB, AdText.Sid(Live(Delegated).Owner!));
    }

    [Fact]
    public void A_deleted_object_is_compared_with_the_permissions_it_keeps_in_deleted_objects()
    {
        // Live, the user was deleted with group A's read entry removed before; it keeps that descriptor in Deleted Objects.
        var deleted = $"CN=lab-user09\\0ADEL:{_user:D},CN=Deleted Objects,{Domain}";
        _live.Add("CN=Deleted Objects," + Domain, Guid.NewGuid(), ("objectClass", ["top", "container"]));
        _live.Add(deleted, _user, ("objectClass", ["top", "person", "organizationalPerson", "user"]), ("isDeleted", ["TRUE"]), ("sAMAccountName", ["lab-user09"]),
            ("nTSecurityDescriptor", [Descriptor(Admins, [_adminsFull, _inheritedRead], [])]));

        var item = Restorer().Run(new AdJobRequest { Objects = [new AdRestoreObject { Guid = _user }] }, write: false, _log.Add).Single();

        Assert.Equal(AdRestoreActions.Reanimate, item.Action);
        var step = item.Steps.Single(s => s.Operation == "permissions");
        Assert.Equal(("CN=lab-user09," + Plain, "add allow LabGroupA: Read (this object only)"), (step.Target, step.Text));
    }

    [Fact]
    public void Objects_that_AdminSDHolder_protects_get_a_warning()
    {
        _live.Find(Delegated, false)!.Attributes["adminCount"] = ["1"];

        var item = Run(_delegated, new AdPermissionChoice { Owner = true }, write: false);

        Assert.Contains(item.Warnings, w => w.Contains("CN=AdminSDHolder,CN=System," + Domain, StringComparison.Ordinal));
    }

    [Fact]
    public void Without_a_permission_choice_an_object_with_the_same_attributes_is_left_alone()
    {
        var item = Restorer().Run(new AdJobRequest { Objects = [new AdRestoreObject { Guid = _delegated }] }, write: true, _log.Add).Single();

        Assert.Equal(AdRestoreOutcomes.Skipped, item.Outcome);
        Assert.Empty(_live.Writes);
    }

    private static void Group(InMemoryDirectory directory, string name, string sid, string guid) =>
        directory.Add($"CN={name},{Lab}", Guid.Parse(guid), ("objectClass", ["top", "group"]), ("sAMAccountName", [name]),
            ("objectSid", [AdPermissionReader.Binary(sid)!]));

    private static byte[] Ace(byte type, byte flags, int mask, string sid, Guid? objectType = null, Guid? inheritedType = null)
    {
        var body = new List<byte>();
        body.AddRange(BitConverter.GetBytes(mask));
        if (type is >= 5 and <= 8)
        {
            body.AddRange(BitConverter.GetBytes((objectType is null ? 0 : 1) | (inheritedType is null ? 0 : 2)));
            body.AddRange(objectType?.ToByteArray() ?? []);
            body.AddRange(inheritedType?.ToByteArray() ?? []);
        }

        body.AddRange(AdPermissionReader.Binary(sid)!);
        var size = 4 + body.Count;
        return [type, flags, (byte)size, (byte)(size >> 8), .. body];
    }

    private static byte[] Descriptor(string owner, byte[][] dacl, byte[][] sacl) => new AdSecurityDescriptor
    {
        Control = 0x0400 | 0x0800,
        Owner = AdPermissionReader.Binary(owner),
        Group = AdPermissionReader.Binary(owner),
        Dacl = [.. dacl],
        Sacl = [.. sacl],
    }.ToBytes();

    private static string[] Hex(IEnumerable<byte[]> aces) => [.. aces.Select(Convert.ToHexString)];

    private AdSecurityDescriptor Live(string dn) => AdSecurityDescriptor.Parse(_live.Find(dn, false)!.Bytes("nTSecurityDescriptor"))!;

    private AdRestorer Restorer() => new(_backup, _live, Domain, _schema, recycleBin: true);

    private AdRestoreItem Run(Guid guid, AdPermissionChoice choice, bool write) =>
        Restorer().Run(new AdJobRequest { Objects = [new AdRestoreObject { Guid = guid, Permissions = choice }] }, write, _log.Add).Single();
}
