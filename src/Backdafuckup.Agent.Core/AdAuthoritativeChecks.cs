using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Backdafuckup.Agent.Protocol;

namespace Backdafuckup.Agent.Core;

/// <summary>
/// Whether objects can be restored authoritatively on this DC, and what that means for the user. Reads only. Every
/// condition becomes an <see cref="AdAuthoritativeCheck"/>; one refused check stops the restore, without an override.
/// </summary>
internal sealed class AdAuthoritativeChecks
{
    private const int Samples = 10;
    private const long SpareBytes = 1L << 30;

    // userAccountControl: a trust account, a domain controller, a read-only domain controller.
    private const int DomainMachine = 0x800 | 0x2000 | 0x4000000;

    private static readonly string[] Attributes =
        { "objectClass", "objectGUID", "sAMAccountName", "pwdLastSet", "userAccountControl", "isCriticalSystemObject", "memberOf", "member", "parentGUID", "isDeleted" };

    private readonly IAdEnvironment _env;
    private readonly IAdDirectory _backup;
    private readonly IAdDirectory _live;
    private readonly AdMountInfo _info;
    private readonly AdJobRequest _request;
    private readonly DateTime _now;
    private readonly string _domain;
    private readonly AdRecord _root;
    private readonly string _settingsDn;
    private readonly string _configuration;

    public AdAuthoritativeChecks(IAdEnvironment env, IAdDirectory backup, IAdDirectory live, AdMountInfo info, AdJobRequest request, DateTime now)
    {
        _env = env;
        _backup = backup;
        _live = live;
        _info = info;
        _request = request;
        _now = now;
        _domain = info.LiveDomainDn ?? info.BackupDomainDn ?? string.Empty;
        _root = live.RootDse();
        _settingsDn = _root.Text("dsServiceName") ?? throw new InvalidOperationException($"{live.Endpoint} does not name its NTDS Settings (dsServiceName).");
        _configuration = _root.Text("configurationNamingContext") ?? string.Empty;
    }

    public AdAuthoritativeReport Report { get; } = new AdAuthoritativeReport();

    /// <summary>This DC's NTDS Settings: their objectGUID and the invocation ID of its database.</summary>
    public Guid SettingsId { get; private set; }

    public Guid InvocationId { get; private set; }

    /// <summary>The backup's objects that become authoritative, by objectGUID.</summary>
    public Dictionary<Guid, AdRecord> Selected { get; } = new Dictionary<Guid, AdRecord>();

    /// <summary>How much ntdsutil has to raise the version numbers so that they win against every live value.</summary>
    public long VersionIncrease { get; private set; } = 100000;

    public bool Refused => Report.Checks.Any(c => c.State == AdCheckStates.Refused);

    public string Refusals => string.Join(" ", Report.Checks.Where(c => c.State == AdCheckStates.Refused).Select(c => c.Text));

    /// <summary>All checks. <paramref name="final"/>: right before the restore; changes not replicated yet refuse it then.</summary>
    public void Run(bool final)
    {
        Report.Host = _env.HostName;
        var partners = new List<IAdDirectory>();
        try
        {
            Selection();
            Partners(partners);
            SameDc();
            Age();
            if (partners.Count > 0)
            {
                Replication(partners);
                Unreplicated(partners, final);
            }

            Space();
            Roles();
        }
        finally
        {
            foreach (var partner in partners)
            {
                partner.Dispose();
            }
        }
    }

    /// <summary>The other writable DCs of the domain (their DNS names) and this DC's own NTDS Settings.</summary>
    public static (List<string> Others, AdRecord? Own) DomainControllers(IAdDirectory live, string configuration, string domain, string settingsDn)
    {
        var others = new List<string>();
        AdRecord? own = null;
        foreach (var settings in live.SearchAll("CN=Sites," + configuration, "(objectClass=nTDSDSA)", AdScope.Subtree,
            new[] { "objectClass", "objectGUID", "invocationId", "msDS-hasMasterNCs", "hasMasterNCs" }))
        {
            if (string.Equals(settings.Dn, settingsDn, StringComparison.OrdinalIgnoreCase))
            {
                own = settings;
                continue;
            }

            // nTDSDSARO (a read-only DC) derives from nTDSDSA; it brings nothing back.
            var writable = settings.Values("msDS-hasMasterNCs").Concat(settings.Values("hasMasterNCs")).OfType<string>()
                .Any(nc => string.Equals(nc, domain, StringComparison.OrdinalIgnoreCase));
            if (!writable || string.Equals(settings.ObjectClass, "nTDSDSARO", StringComparison.OrdinalIgnoreCase) || AdText.Parent(settings.Dn) is not { } server)
            {
                continue;
            }

            var name = live.Search(server, "(objectClass=*)", AdScope.Base, new[] { "dNSHostName" }, 1, null).Records.FirstOrDefault()?.Text("dNSHostName");
            others.Add(string.IsNullOrEmpty(name) ? AdText.RdnValue(server) : name!);
        }

        return (others, own);
    }

    /// <summary>The links of the backup that are missing in <paramref name="directory"/>: (group, member) as objects there.</summary>
    public static List<(AdRecord Group, AdRecord Member)> MissingMemberships(IAdDirectory directory, string domain, IReadOnlyDictionary<Guid, AdRecord> selected, bool assumeThere)
    {
        var pairs = new HashSet<(Guid Group, Guid Member)>();
        foreach (var pair in selected)
        {
            foreach (var group in pair.Value.Values("memberOf").OfType<string>().Select(v => AdText.ParseExtendedDn(v).Guid).OfType<Guid>())
            {
                pairs.Add((group, pair.Key));
            }

            foreach (var member in pair.Value.Values("member").OfType<string>().Select(v => AdText.ParseExtendedDn(v).Guid).OfType<Guid>())
            {
                pairs.Add((pair.Key, member));
            }
        }

        var found = new Dictionary<Guid, AdRecord?>();
        AdRecord? Find(Guid guid, params string[] attributes)
        {
            if (!found.TryGetValue(guid, out var record))
            {
                record = directory.Search(domain, AdText.GuidFilter(guid), AdScope.Subtree, new[] { "objectGUID", "objectClass" }.Concat(attributes).ToArray(), 1, null,
                    extendedDn: true, fullValues: true).Records.FirstOrDefault();
                if (record is null && assumeThere && selected.TryGetValue(guid, out var backup))
                {
                    // Not there yet: the restore brings it back (a preview).
                    record = new AdRecord(backup.Dn);
                }

                found[guid] = record;
            }

            return record;
        }

        var missing = new List<(AdRecord, AdRecord)>();
        foreach (var byGroup in pairs.GroupBy(p => p.Group))
        {
            if (Find(byGroup.Key, "member") is not { } group)
            {
                continue;
            }

            var now = new HashSet<Guid>(group.Values("member").OfType<string>().Select(v => AdText.ParseExtendedDn(v).Guid).OfType<Guid>());
            foreach (var pair in byGroup.Where(p => !now.Contains(p.Member)))
            {
                if (Find(pair.Member, "member") is { } member)
                {
                    missing.Add((group, member));
                }
            }
        }

        return missing;
    }

    private void Add(string id, string title, string state, string text, string? hint = null) =>
        Report.Checks.Add(new AdAuthoritativeCheck { Id = id, Title = title, State = state, Text = text, Hint = hint });

    private static bool Is(AdRecord record, string objectClass) => record.Values("objectClass").OfType<string>().Contains(objectClass, StringComparer.OrdinalIgnoreCase);

    private static string Names(IReadOnlyCollection<string> names) =>
        string.Join(", ", names.Take(Samples)) + (names.Count > Samples ? $" and {names.Count - Samples} more" : string.Empty);

    private static long Time(AdRecord? record) => long.TryParse(record?.Text("pwdLastSet"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) ? t : 0;

    private void Selection()
    {
        const string Title = "Chosen objects";
        var problems = new List<string>();
        var chosen = new List<AdRecord>();
        foreach (var guid in _request.Objects.Select(o => o.Guid).Distinct())
        {
            if (_backup.Search(_domain, AdText.GuidFilter(guid), AdScope.Subtree, Attributes, 1, null, extendedDn: true, fullValues: true).Records.FirstOrDefault() is { } record)
            {
                chosen.Add(record);
            }
            else
            {
                problems.Add($"The backup's domain has no object with objectGUID {guid}.");
            }
        }

        // A container brings everything below it: what is chosen below it as well is in already.
        var containers = chosen.Where(IsContainer).ToList();
        chosen = chosen.Where(o => !containers.Any(c => c != o && o.Dn.EndsWith("," + c.Dn, StringComparison.OrdinalIgnoreCase))).ToList();
        var account = _request.Account?.UserName ?? string.Empty;
        var user = account.Contains("\\") ? account.Substring(account.IndexOf('\\') + 1) : account.Split('@')[0];
        foreach (var top in chosen)
        {
            var tree = IsContainer(top);
            var item = new AdAuthoritativeObject { Guid = top.Guid ?? Guid.Empty, Dn = top.Dn, ObjectClass = top.ObjectClass, Tree = tree };
            Report.Objects.Add(item);
            if (string.Equals(top.Dn, _domain, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add("The whole domain cannot be chosen.");
                continue;
            }

            if (top.Dn.EndsWith(",CN=System," + _domain, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"{top.Dn} is below CN=System, which belongs to the domain itself.");
                continue;
            }

            var records = tree ? _backup.SearchAll(top.Dn, "(objectClass=*)", AdScope.Subtree, Attributes, extendedDn: true) : new List<AdRecord> { top };
            item.Count = records.Count;
            foreach (var listed in records)
            {
                // Beyond 1,500 values a search returns only the first part of a group's members.
                var record = listed.Guid is { } large && listed.Attributes.Keys.Any(k => k.IndexOf(";range=", StringComparison.OrdinalIgnoreCase) > 0)
                    ? _backup.Search(_domain, AdText.GuidFilter(large), AdScope.Subtree, Attributes, 1, null, extendedDn: true, fullValues: true).Records.FirstOrDefault() ?? listed
                    : listed;
                if (record.Flag("isCriticalSystemObject"))
                {
                    problems.Add($"{record.Dn} belongs to Windows itself (isCriticalSystemObject).");
                }
                else if (int.TryParse(record.Text("userAccountControl"), out var uac) && (uac & DomainMachine) != 0)
                {
                    problems.Add($"{record.Dn} is the account of a domain controller or a trust.");
                }
                else if (user.Length > 0 && string.Equals(record.Text("sAMAccountName"), user, StringComparison.OrdinalIgnoreCase))
                {
                    problems.Add($"{record.Dn} is the account this restore runs as; its password could change in the middle. Open the explorer with another administrator.");
                }

                if (record.Guid is { } id)
                {
                    Selected[id] = record;
                }
            }

            if (top.Bytes("parentGUID") is { Length: 16 } parent
                && _live.Search(_domain, AdText.GuidFilter(new Guid(parent)), AdScope.Subtree, new[] { "objectGUID" }, 1, null).Records.Count == 0)
            {
                problems.Add($"The container of {top.Dn} does not exist any more. Choose that container instead; it brings the object with it.");
            }
        }

        if (_request.Objects.Count == 0)
        {
            problems.Add("No object is chosen.");
        }

        Compare(chosen, problems);
        var counted = $"{Selected.Count:N0} object(s) of the backup.";
        if (problems.Count > 0)
        {
            Add("selection", Title, AdCheckStates.Refused, string.Join(" ", problems.Take(5)) + (problems.Count > 5 ? $" And {problems.Count - 5} more." : string.Empty),
                "Choose users, groups, computers and organizational units of your own.");
        }
        else
        {
            Add("selection", Title, AdCheckStates.Ok, counted);
        }
    }

    private static bool IsContainer(AdRecord record) => Is(record, "organizationalUnit") || Is(record, "container") || Is(record, "domainDNS") || Is(record, "builtinDomain");

    /// <summary>The backup's objects against the live ones: what comes back, what stays, what collides, and the version numbers to beat.</summary>
    private void Compare(List<AdRecord> chosen, List<string> problems)
    {
        var attributes = Attributes.Concat(new[] { AdReplication.AttributeMetaData }).ToArray();
        var live = new Dictionary<Guid, AdRecord>();
        foreach (var top in chosen.Where(t => !string.Equals(t.Dn, _domain, StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var record in _live.SearchAll(top.Dn, "(objectClass=*)", IsContainer(top) ? AdScope.Subtree : AdScope.Base, attributes))
            {
                if (record.Guid is { } id)
                {
                    live[id] = record;
                }
            }
        }

        var byDn = live.Values.GroupBy(r => r.Dn, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var newer = live.Values.Where(r => !Selected.ContainsKey(r.Guid!.Value)).ToList();
        long highest = 0;
        var broken = new List<string>();
        foreach (var pair in Selected)
        {
            var backup = pair.Value;
            if (!live.TryGetValue(pair.Key, out var now))
            {
                // Moved elsewhere, or deleted.
                now = _live.Search(_domain, AdText.GuidFilter(pair.Key), AdScope.Subtree, attributes, 1, null, showDeleted: true).Records.FirstOrDefault();
                if (byDn.TryGetValue(backup.Dn, out var other))
                {
                    problems.Add($"Another object has the name {other.Dn} now (created after the backup). Rename it first.");
                }

                if ((now is null || now.Flag("isDeleted")) && backup.Text("sAMAccountName") is { Length: > 0 } sam
                    && _live.Search(_domain, $"(sAMAccountName={AdText.Escape(sam)})", AdScope.Subtree, new[] { "objectGUID" }, 1, null).Records.FirstOrDefault() is { } same)
                {
                    problems.Add($"The logon name {sam} belongs to {same.Dn} now (created after the backup). Rename it first.");
                }
            }

            if (now is not null)
            {
                highest = Math.Max(highest, AdReplication.Changes(now).Select(c => c.Version).DefaultIfEmpty().Max());
            }

            var there = now is not null && !now.Flag("isDeleted");
            if (Is(backup, "computer"))
            {
                Report.Computers++;
                if (there && Time(now) > Time(backup))
                {
                    broken.Add(AdText.RdnValue(backup.Dn));
                }
            }
            else if (Is(backup, "user"))
            {
                Report.Users++;
                if (!there || Time(now) != Time(backup))
                {
                    Report.PasswordsBack++;
                }
            }
            else if (Is(backup, "group"))
            {
                Report.Groups++;
            }
            else
            {
                Report.Others++;
            }
        }

        // ntdsutil adds the increase to the backup's version numbers; the highest live one has to lose in any case.
        VersionIncrease = ((highest / 100000) + 1) * 100000;
        Report.ComputersBroken = broken.Count;
        Report.ComputersBrokenNames = broken.Take(Samples).ToList();
        Report.Newer = newer.Count;
        Report.NewerNames = newer.Take(Samples).Select(r => r.Dn).ToList();
        var memberships = MissingMemberships(_live, _domain, Selected, assumeThere: true);
        Report.Memberships = memberships.Count;
        Report.MembershipNames = memberships.Take(Samples).Select(m => $"{AdText.RdnValue(m.Member.Dn)} → {AdText.RdnValue(m.Group.Dn)}").ToList();
    }

    private void Partners(List<IAdDirectory> partners)
    {
        const string Title = "Other domain controllers";
        var (others, own) = DomainControllers(_live, _configuration, _domain, _settingsDn);
        SettingsId = own?.Guid ?? Guid.Empty;
        InvocationId = own?.Bytes("invocationId") is { Length: 16 } bytes ? new Guid(bytes) : Guid.Empty;
        var domain = AdText.DnsName(_domain);
        if (others.Count == 0)
        {
            Report.OnlyDc = true;
            Add("partners", Title, AdCheckStates.Refused,
                $"{_env.HostName} is the only writable domain controller of {domain}. The backup's database would reset the whole directory to {Backup()}, not only the chosen objects: " +
                "every user, password, group and computer created or changed since would be lost, because no other domain controller could bring it back.",
                "Use the ordinary restore for these objects (deleted accounts then need a new password), or restore the whole domain controller VM if everything is to go back.");
            return;
        }

        var problems = new List<string>();
        foreach (var other in others)
        {
            IAdDirectory? partner = null;
            try
            {
                partner = _env.ConnectTo(other, _request.Account);
                if (!partner.RootDse().Flag("isSynchronized"))
                {
                    throw new AdDirectoryException($"{other} has not finished its first synchronization");
                }

                partners.Add(partner);
                Report.Partners.Add(other);
            }
            catch (AdDirectoryException ex)
            {
                partner?.Dispose();
                problems.Add($"{other}: {ex.Message.TrimEnd('.')}.");
            }
        }

        if (partners.Count == 0)
        {
            Add("partners", Title, AdCheckStates.Refused, $"No other domain controller of {domain} answers, so nothing could bring back what changed since the backup. {string.Join(" ", problems)}",
                "Bring another domain controller online first.");
        }
        else if (problems.Count > 0)
        {
            Add("partners", Title, AdCheckStates.Note, $"{Names(Report.Partners)} answer(s) and bring(s) back what changed since the backup. Not reached: {string.Join(" ", problems)}",
                "A domain controller that is offline gets the restored objects when it replicates again.");
        }
        else
        {
            Add("partners", Title, AdCheckStates.Ok, $"{Names(Report.Partners)} answer(s) and bring(s) back everything else that changed since the backup.");
        }
    }

    private string Backup() => _request.BackupUtc is { } at ? $"the state of {at.ToLocalTime():g}" : "the state of the backup";

    private void SameDc()
    {
        const string Title = "The backup is of this domain controller";
        var backup = _backup.RootDse().Text("dsServiceName");
        AdRecord? settings = null;
        try
        {
            settings = backup is null ? null : _backup.Search(backup, "(objectClass=*)", AdScope.Base, new[] { "objectGUID" }, 1, null).Records.FirstOrDefault();
        }
        catch (AdDirectoryException ex) when (ex.ResultCode == 32)
        {
        }

        if (settings?.Guid is { } id && id == SettingsId && id != Guid.Empty)
        {
            Add("same-dc", Title, AdCheckStates.Ok, $"The restore point is of {_env.HostName}.");
            return;
        }

        var name = backup is null ? "an unknown domain controller" : AdText.RdnValue(AdText.Parent(backup) ?? backup);
        Add("same-dc", Title, AdCheckStates.Refused,
            $"The database in the restore point is of {name}, not of {_env.HostName} as it is now (read-only domain controllers, and ones promoted again since the backup, do not match either).",
            "Open a restore point of this domain controller, or this restore point on the domain controller it is of.");
    }

    private void Age()
    {
        const string Title = "Age of the backup";
        var limit = Math.Min(_info.TombstoneLifetimeDays ?? 60, _info.DeletedObjectLifetimeDays ?? _info.TombstoneLifetimeDays ?? 60);
        if (_request.BackupUtc is not { } at)
        {
            Add("age", Title, AdCheckStates.Refused, "The server did not say when the restore point was made.");
            return;
        }

        var age = (_now - at).TotalDays;
        if (age >= limit)
        {
            Add("age", Title, AdCheckStates.Refused,
                $"The restore point is {age:0} days old; deleted objects are kept for {limit} days in this forest. Older databases bring back objects that every other domain controller has forgotten.",
                "Choose a newer restore point.");
        }
        else
        {
            Add("age", Title, AdCheckStates.Ok, $"{(age < 1 ? "Less than a day" : $"{age:0} day(s)")} old; up to {limit} days are possible in this forest.");
        }
    }

    private IEnumerable<string> Partitions() => _root.Values("namingContexts").OfType<string>();

    private void Replication(List<IAdDirectory> partners)
    {
        const string Title = "Replication";
        var problems = new List<string>();
        foreach (var partition in Partitions())
        {
            var inbound = AdReplication.Inbound(_live, partition) ?? new List<AdReplication.Neighbor>();
            problems.AddRange(inbound.Where(n => n.LastResult != 0)
                .Select(n => $"{_env.HostName} could not get {partition} from {n.Source} (error {n.LastResult}, last success {Local(n.LastSuccessUtc)})."));
            if (inbound.Count == 0 && partners.Any(p => AdReplication.Inbound(p, partition) is not null))
            {
                problems.Add($"{_env.HostName} has no replication partner for {partition}.");
            }

            foreach (var partner in partners)
            {
                problems.AddRange((AdReplication.Inbound(partner, partition) ?? new List<AdReplication.Neighbor>()).Where(n => n.SourceId == SettingsId && n.LastResult != 0)
                    .Select(n => $"{partner.Endpoint} could not get {partition} from {_env.HostName} (error {n.LastResult}, last success {Local(n.LastSuccessUtc)})."));
            }
        }

        if (problems.Count > 0)
        {
            Add("replication", Title, AdCheckStates.Refused, string.Join(" ", problems.Take(4)) + (problems.Count > 4 ? $" And {problems.Count - 4} more." : string.Empty),
                "Repair the replication first (repadmin /showrepl on both domain controllers): the restore depends on it in both directions.");
        }
        else
        {
            Add("replication", Title, AdCheckStates.Ok, "The last replication of every partition worked in both directions.");
        }
    }

    private static string Local(DateTime? utc) => utc is { } at ? at.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) : "never";

    /// <summary>
    /// What was changed on this DC and is on no other one yet would be lost with its database. A partner's cursor says up
    /// to which USN it has this DC's changes; newer local changes count only if this DC is their origin.
    /// </summary>
    private void Unreplicated(List<IAdDirectory> partners, bool final)
    {
        const string Title = "Changes made on this domain controller";
        var waiting = new List<string>();
        foreach (var partition in Partitions())
        {
            var holders = partners.Where(p => AdReplication.Inbound(p, partition) is not null).ToList();
            if (holders.Count == 0)
            {
                Add("unreplicated", Title, AdCheckStates.Refused, $"No other domain controller of the domain holds the partition {partition}: everything changed in it since the backup would be lost.",
                    "Add a replica of this partition on another domain controller first.");
                return;
            }

            var known = holders.Select(p => AdReplication.KnownUsn(p, partition, InvocationId)).Max() ?? 0;
            waiting.AddRange(_live.SearchAll(partition, $"(uSNChanged>={known + 1})", AdScope.Subtree, new[] { AdReplication.AttributeMetaData, AdReplication.ValueMetaData }, showDeleted: true)
                .Where(r => AdReplication.Changes(r).Any(c => c.Origin == InvocationId && c.OriginUsn > known && !OwnInvocation(r, c))).Select(r => r.Dn));
        }

        if (waiting.Count == 0)
        {
            Add("unreplicated", Title, AdCheckStates.Ok, "All of them are on another domain controller too.");
        }
        else if (final)
        {
            Add("unreplicated", Title, AdCheckStates.Refused, $"{waiting.Count} changed object(s) are not on another domain controller yet and would be lost: {Names(waiting)}.",
                "Wait for the replication, or start it with repadmin /syncall /AdeP, and try again.");
        }
        else
        {
            Add("unreplicated", Title, AdCheckStates.Note, $"{waiting.Count} changed object(s) are not on another domain controller yet: {Names(waiting)}.",
                "The restore waits up to two minutes for them and does nothing if they are still missing then.");
        }
    }

    /// <summary>
    /// This DC's own invocation ID: partners fetch it up to an hour after a restore that was taken back, and the next
    /// one replaces it anyway.
    /// </summary>
    private bool OwnInvocation(AdRecord record, AdReplication.Change change) =>
        string.Equals(record.Dn, _settingsDn, StringComparison.OrdinalIgnoreCase)
        && (string.Equals(change.Attribute, "invocationId", StringComparison.OrdinalIgnoreCase) || string.Equals(change.Attribute, "retiredReplDSASignatures", StringComparison.OrdinalIgnoreCase));

    private void Space()
    {
        const string Title = "Free disk space";
        if (_env.Database is not { } database)
        {
            Add("space", Title, AdCheckStates.Refused, $"The agent does not know the directory database of {_env.HostName}.");
            return;
        }

        var folder = database.Folders[0];
        var free = _env.FreeBytes(folder);
        var needed = _request.RequiredBytes + SpareBytes;
        var text = $"{free / (1 << 20):N0} MiB free on the volume of {folder}, {needed / (1 << 20):N0} MiB needed for the backup's database beside the present one.";
        Add("space", Title, free < needed ? AdCheckStates.Refused : AdCheckStates.Ok, text, free < needed ? "Free some space on this volume." : null);
    }

    private void Roles()
    {
        var schema = _root.Text("schemaNamingContext") ?? string.Empty;
        foreach (var (role, dn) in new[]
        {
            ("PDC emulator", _domain),
            ("RID master", "CN=RID Manager$,CN=System," + _domain),
            ("infrastructure master", "CN=Infrastructure," + _domain),
            ("domain naming master", "CN=Partitions," + _configuration),
            ("schema master", schema),
        })
        {
            try
            {
                var owner = _live.Search(dn, "(objectClass=*)", AdScope.Base, new[] { "fSMORoleOwner" }, 1, null).Records.FirstOrDefault()?.Text("fSMORoleOwner");
                if (string.Equals(owner, _settingsDn, StringComparison.OrdinalIgnoreCase))
                {
                    Report.Roles.Add(role);
                }
            }
            catch (AdDirectoryException ex) when (ex.ResultCode is 32 or 10)
            {
                // Not readable here: only missing in the notes.
            }
        }

        if (Report.Roles.Count > 0)
        {
            Add("roles", "Roles of this domain controller", AdCheckStates.Note, $"{_env.HostName} is {string.Join(", ", Report.Roles)}. These roles pause until AD DS runs again and has synchronized.",
                "Move the roles to another domain controller before, if they must not pause.");
        }
    }
}
