using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Backdafuckup.Agent.Protocol;

namespace Backdafuckup.Agent.Core;

/// <summary>
/// Restores group policies: the files (GPT) that the server copied from the restore point into a staging folder in
/// SYSVOL are swapped in (the current ones are set aside until the restore is done, and come back if it fails), the
/// container (GPC with its User and Machine containers) is restored like other objects, the version is raised in both
/// (each half to max(live, backup) + 1, so that clients apply the policy again and DFS-R replicates it), the DACL comes
/// from the backup, the policy's WMI filter is brought back, and the links the backup had (domain, OUs, sites) are
/// added back.
/// </summary>
public sealed class AdGpoRestorer
{
    private const string Staging = ".bdfu-new";
    private const string Replaced = ".bdfu-replaced";
    private static readonly Regex GpoName = new Regex(@"^\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}$");
    private static readonly Regex VersionLine = new Regex(@"(?im)^(\s*Version\s*=\s*)\d+");
    private static readonly Regex General = new Regex(@"(?im)^([ \t]*\[General\][ \t]*)(\r?)$");
    private static readonly Regex GuidInBraces = new Regex(@"\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}");
    private static readonly string[] All = { "*", "parentGUID" };

    private readonly IAdEnvironment _env;
    private readonly IAdDirectory _backup;
    private readonly IAdDirectory _live;
    private readonly string _domainDn;
    private readonly AdSchema _schema;
    private readonly bool _recycleBin;
    private readonly Action<string, bool> _track;
    private string? _configurationDn;
    private bool _configurationRead;

    /// <param name="track">Notes (true) or forgets (false) a staging or set-aside folder in the mount's journal.</param>
    public AdGpoRestorer(IAdEnvironment env, IAdDirectory backup, IAdDirectory live, string domainDn, AdSchema schema, bool recycleBin, Action<string, bool> track)
    {
        _env = env;
        _backup = backup;
        _live = live;
        _domainDn = domainDn;
        _schema = schema;
        _recycleBin = recycleBin;
        _track = track;
    }

    /// <summary>This DC's <c>SYSVOL\{domain}\Policies</c>.</summary>
    public string Policies => _env.Join(_env.Join(_env.SysvolRoot ?? throw new InvalidOperationException(
        $"The SYSVOL folder of {_env.HostName} is unknown (Netlogon\\Parameters\\SysVol): group policies cannot be restored there."), AdText.DnsName(_domainDn)), "Policies");

    /// <summary>Where the WMI filters are: <c>CN=SOM,CN=WMIPolicy,CN=System</c> of the domain.</summary>
    private string SomDn => "CN=SOM,CN=WMIPolicy,CN=System," + _domainDn;

    /// <summary>The configuration partition (where the sites are); null if the DC does not say.</summary>
    private string? ConfigurationDn
    {
        get
        {
            if (!_configurationRead)
            {
                _configurationRead = true;
                try
                {
                    _configurationDn = _live.RootDse().Text("configurationNamingContext") is { Length: > 0 } configuration ? configuration : null;
                }
                catch (AdDirectoryException)
                {
                    _configurationDn = null;
                }
            }

            return _configurationDn;
        }
    }

    private string? SitesDn => ConfigurationDn is { } configuration ? "CN=Sites," + configuration : null;

    /// <summary>The new version: user (high 16 bits) and computer (low 16 bits) each max(live, backup) + 1.</summary>
    public static int NextVersion(int backup, int live) =>
        ((Math.Max(backup >> 16, live >> 16) + 1) << 16) | (Math.Max(backup & 0xFFFF, live & 0xFFFF) + 1);

    /// <summary>GPT.INI with its Version line set (bytes kept as they are, ANSI or ASCII).</summary>
    public static byte[] WithVersion(byte[] content, int version)
    {
        var latin1 = Encoding.GetEncoding(28591);
        var text = latin1.GetString(content);
        var value = version.ToString(CultureInfo.InvariantCulture);
        text = VersionLine.IsMatch(text)
            ? VersionLine.Replace(text, m => m.Groups[1].Value + value, 1)
            : General.IsMatch(text)
                ? General.Replace(text, m => m.Groups[1].Value + "\r\nVersion=" + value + m.Groups[2].Value, 1)
                : "[General]\r\nVersion=" + value + "\r\n" + text;
        return latin1.GetBytes(text);
    }

    /// <summary>The group policies of the backup with their links (domain, OUs, sites) and WMI filters, and every WMI filter.</summary>
    public AdGpoList List()
    {
        var list = new AdGpoList();
        var queries = new AdQueries(_backup, _live, _domainDn, _recycleBin);
        var policies = new List<AdEntry>();
        string? cookie = null;
        do
        {
            var (entries, next, _) = queries.Search(new AdJobRequest { Classes = { "groupPolicyContainer" }, PageSize = 1000, Cookie = cookie });
            policies.AddRange(entries);
            cookie = next is null ? null : Convert.ToBase64String(next);
        }
        while (cookie is not null && policies.Count < 10000);

        var filterIds = _backup.SearchAll(_domainDn, "(objectClass=groupPolicyContainer)", AdScope.Subtree, new[] { "objectGUID", "gPCWQLFilter" })
            .Where(r => r.Guid is not null).ToDictionary(r => r.Guid!.Value, r => WmiFilterId(r.Text("gPCWQLFilter")));

        // The links: every gPLink segment of the backup's containers, by policy name.
        var links = new Dictionary<string, List<AdGpoLink>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (container, site) in LinkedContainers(_backup, "*"))
        {
            var live = container.Guid is { } guid ? Read(_live, guid, true, site ? ConfigurationDn! : _domainDn) : null;
            var liveLinks = live is null || live.Flag("isDeleted") ? string.Empty : live.Text("gPLink") ?? string.Empty;
            foreach (var (name, options) in Segments(container.Text("gPLink")))
            {
                if (!links.TryGetValue(name, out var forPolicy))
                {
                    links[name] = forPolicy = new List<AdGpoLink>();
                }

                forPolicy.Add(new AdGpoLink
                {
                    Dn = container.Dn,
                    LiveDn = live?.Dn,
                    Site = site,
                    Disabled = (options & 1) != 0,
                    Enforced = (options & 2) != 0,
                    Linked = liveLinks.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0,
                    ContainerState = AdCompare.State(container, live, _recycleBin),
                });
            }
        }

        // The WMI filters, each next to the live one (by objectGUID, deleted ones too).
        foreach (var filter in _backup.SearchAll(SomDn, "(objectClass=msWMI-Som)", AdScope.OneLevel, All, extendedDn: true).Where(f => f.Guid is not null))
        {
            var live = Read(_live, filter.Guid!.Value, true);
            var queriesInBackup = WmiQueries(filter.Text("msWMI-Parm2"));
            var liveQueries = live is null || live.Flag("isDeleted") ? null : WmiQueries(live.Text("msWMI-Parm2"));
            var id = filter.Text("msWMI-ID") ?? AdText.RdnValue(filter.Dn);
            list.WmiFilters.Add(new AdWmiFilter
            {
                Guid = filter.Guid!.Value,
                Dn = filter.Dn,
                LiveDn = live?.Dn,
                Id = id,
                Name = filter.Text("msWMI-Name") ?? id,
                Description = filter.Text("msWMI-Parm1"),
                Queries = queriesInBackup,
                State = AdCompare.State(filter, live, _recycleBin),
                LiveQueries = liveQueries is not null && !liveQueries.SequenceEqual(queriesInBackup) ? liveQueries : null,
            });
        }

        foreach (var policy in policies.OrderBy(p => p.DisplayName ?? p.Name, StringComparer.OrdinalIgnoreCase))
        {
            var view = new AdGpoView { Policy = policy, Links = links.TryGetValue(policy.Name, out var forPolicy) ? forPolicy : new List<AdGpoLink>() };
            if (filterIds.TryGetValue(policy.Guid, out var id) && id is not null)
            {
                var filter = list.WmiFilters.FirstOrDefault(f => string.Equals(f.Id, id, StringComparison.OrdinalIgnoreCase));
                view.WmiFilter = filter?.Guid;
                view.MissingWmiFilter = filter is null ? id : null;
                filter?.UsedBy.Add(policy.DisplayName ?? policy.Name);
            }

            list.Policies.Add(view);
        }

        return list;
    }

    /// <summary>The filter id in a gPCWQLFilter value (<c>[domain;{id};0]</c>); null: none.</summary>
    public static string? WmiFilterId(string? gpcWqlFilter) =>
        string.IsNullOrWhiteSpace(gpcWqlFilter) ? null : GuidInBraces.Match(gpcWqlFilter).Success ? GuidInBraces.Match(gpcWqlFilter).Value : null;

    /// <summary>
    /// The queries of a WMI filter's msWMI-Parm2 (<c>count;</c> then per query <c>3;10;length;WQL;namespace;query;</c>), each
    /// as <c>namespace: query</c>; a value that does not parse comes back whole.
    /// </summary>
    public static List<string> WmiQueries(string? parm2)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(parm2))
        {
            return result;
        }

        var text = parm2!;
        var position = 0;
        string? Next()
        {
            var end = text.IndexOf(';', position);
            if (end < 0)
            {
                return null;
            }

            var token = text.Substring(position, end - position);
            position = end + 1;
            return token;
        }

        if (!int.TryParse(Next(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) || count < 0)
        {
            return new List<string> { text };
        }

        for (var i = 0; i < count; i++)
        {
            if (Next() is null || Next() is null || !int.TryParse(Next(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var length) || Next() is null
                || Next() is not { } ns || length < 0 || position + length > text.Length)
            {
                return new List<string> { text };
            }

            result.Add(ns + ": " + text.Substring(position, length));
            position += length + 1;
        }

        return result;
    }

    /// <summary>Creates an empty staging folder in SYSVOL for each policy (a leftover one is deleted first).</summary>
    public List<AdGpoStaging> Prepare(IEnumerable<AdGpoChoice> gpos, Action<string> log)
    {
        var result = new List<AdGpoStaging>();
        foreach (var choice in gpos)
        {
            var gpc = Read(_backup, choice.Guid, false) ?? throw new InvalidOperationException($"The backup's directory ({_backup.Endpoint}) has no group policy with objectGUID {choice.Guid}.");
            var name = Name(gpc);
            var staging = _env.Join(Policies, name + Staging);
            if (_env.FolderExists(staging))
            {
                _env.DeletePolicyFolder(staging);
            }

            _env.CreatePolicyFolder(staging);
            _track(staging, true);
            log($"Staging folder {staging} created for the files of {gpc.Text("displayName") ?? name}.");
            result.Add(new AdGpoStaging { Guid = choice.Guid, Name = name, DisplayName = gpc.Text("displayName"), Folder = staging });
        }

        return result;
    }

    public List<AdRestoreItem> Run(AdJobRequest request, bool write, Action<string> log)
    {
        var items = new List<AdRestoreItem>();
        foreach (var choice in request.Gpos.GroupBy(g => g.Guid).Select(g => g.First()))
        {
            var item = new AdRestoreItem { Guid = choice.Guid, Action = AdRestoreActions.Gpo, ObjectClass = "groupPolicyContainer" };
            items.Add(item);
            try
            {
                RestoreOne(choice, item, request, write, log);
                item.Outcome = write ? AdRestoreOutcomes.Done : AdRestoreOutcomes.Planned;
            }
            catch (Exception ex) when (ex is AdDirectoryException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                item.Outcome = AdRestoreOutcomes.Failed;
                item.Reason = ex.Message;
                log($"{item.Dn}: {ex.Message}");
            }
        }

        return items;
    }

    private void RestoreOne(AdGpoChoice choice, AdRestoreItem item, AdJobRequest request, bool write, Action<string> log)
    {
        var gpc = Read(_backup, choice.Guid, false) ?? throw new InvalidOperationException($"The backup's directory ({_backup.Endpoint}) has no group policy with objectGUID {choice.Guid}.");
        var name = Name(gpc);
        item.Dn = gpc.Dn;
        var liveGpc = Read(_live, choice.Guid, true);
        item.State = AdCompare.State(gpc, liveGpc, _recycleBin);
        if (liveGpc is null && FindByName(name) is { } other)
        {
            throw new InvalidOperationException(
                $"A group policy named {name} exists at {other.Dn} with another objectGUID (re-created after the backup); restore its settings with the policy management tools.");
        }

        var backupVersion = Int(gpc.Text("versionNumber"));
        var liveVersion = liveGpc is not null && !liveGpc.Flag("isDeleted") ? Int(liveGpc.Text("versionNumber")) : 0;
        var version = NextVersion(backupVersion, liveVersion);
        var display = gpc.Text("displayName") ?? name;
        var folder = _env.Join(Policies, name);
        var staging = folder + Staging;
        var replaced = folder + Replaced;

        // 1. The files: swapped in from the staging folder; the current ones are set aside until the end.
        if (write)
        {
            if (!_env.FileExists(_env.Join(staging, "GPT.INI")))
            {
                throw new InvalidOperationException($"{staging} on {_env.HostName} has no GPT.INI: the files of {display} were not copied from the restore point.");
            }

            if (_env.FolderExists(replaced))
            {
                throw new InvalidOperationException($"{replaced} on {_env.HostName} is left from an earlier restore of {display}: check it, delete it, and restore again.");
            }
        }

        var swapped = false;
        var existed = _env.FolderExists(folder);
        try
        {
            Step(item, "files", folder, $"the files of \"{display}\" from the restore point (the current ones kept as {name}{Replaced} until the restore is done)", write, log, () =>
            {
                if (existed)
                {
                    _track(replaced, true);
                    _env.MovePolicyFolder(folder, replaced);
                }

                _env.MovePolicyFolder(staging, folder);
                _track(staging, false);
                swapped = true;
            });
            var gptIni = _env.Join(folder, "GPT.INI");
            Step(item, "version", gptIni, $"Version {liveVersion} → {version} (user {version >> 16}, computer {version & 0xFFFF})", write, log,
                () => _env.WriteFile(gptIni, WithVersion(_env.ReadFile(gptIni), version)));

            // 2. The container and its User and Machine containers, like other objects (a gone policy keeps its name).
            var children = _backup.Search(gpc.Dn, "(objectClass=*)", AdScope.OneLevel, All, 100, null).Records.Where(r => r.Guid is not null).ToList();
            var objects = new[] { gpc }.Concat(children).Select(r => new AdRestoreObject { Guid = r.Guid!.Value, Memberships = false }).ToList();
            var restored = new AdRestorer(_backup, _live, _domainDn, _schema, _recycleBin).Run(new AdJobRequest { Objects = objects, Recreate = true }, write, log);
            foreach (var sub in restored)
            {
                item.Steps.AddRange(sub.Steps);
                item.Warnings.AddRange(sub.Warnings.Where(w => !w.StartsWith("Re-created with a new objectGUID", StringComparison.Ordinal)));
                if (sub.Outcome == AdRestoreOutcomes.Failed)
                {
                    throw new InvalidOperationException($"{sub.Dn}: {sub.Reason}");
                }
            }

            var container = restored.First(r => r.Guid == choice.Guid);
            var gpcDn = container.LiveDn ?? liveGpc?.Dn ?? gpc.Dn;
            item.LiveDn = gpcDn;
            if (container.Action == AdRestoreActions.Recreate)
            {
                item.Warnings.Add("The policy container was re-created: it has a new objectGUID, its name and links are the same.");
            }

            Step(item, "modify", gpcDn, $"versionNumber: {liveVersion} → {version}", write, log,
                () => _live.Modify(gpcDn, new[] { new AdModification(AdModificationKind.Replace, "versionNumber", version.ToString(CultureInfo.InvariantCulture)) }));

            // 3. Who may read and apply it: the DACL of the backup.
            var descriptor = _backup.ReadSecurityDescriptor(gpc.Dn);
            // A deleted container keeps its DACL, so the preview compares with the one it will have once reanimated.
            var current = write ? _live.ReadSecurityDescriptor(gpcDn) : liveGpc is not null ? _live.ReadSecurityDescriptor(liveGpc.Dn) : null;
            if (descriptor is not null && (current is null || !descriptor.SequenceEqual(current)))
            {
                Step(item, "acl", gpcDn, "permissions (DACL) from the backup", write, log, () => _live.WriteSecurityDescriptor(gpcDn, descriptor));
            }

            // 4. Its WMI filter, if it is not as in the backup.
            if (choice.WmiFilter)
            {
                RestoreWmiFilter(item, gpc, request, write, log);
            }

            // 5. The links of the backup that are missing live.
            if (choice.Links)
            {
                AddLinks(item, name, write, log);
            }
        }
        catch when (write && swapped)
        {
            // Back as it was: the restored files go to the staging folder (deleted at unmount), the previous ones back.
            _env.MovePolicyFolder(folder, staging);
            _track(staging, true);
            if (_env.FolderExists(replaced))
            {
                _env.MovePolicyFolder(replaced, folder);
                _track(replaced, false);
            }

            log($"{folder}: the previous files are back in place, as the restore of {display} failed.");
            throw;
        }

        // 6. Done: the previous files go.
        if (existed)
        {
            Step(item, "files", replaced, "deleted (the previous files)", write, log, () =>
            {
                _env.DeletePolicyFolder(replaced);
                _track(replaced, false);
            });
        }
    }

    private void RestoreWmiFilter(AdRestoreItem item, AdRecord gpc, AdJobRequest request, bool write, Action<string> log)
    {
        if (WmiFilterId(gpc.Text("gPCWQLFilter")) is not { } id)
        {
            return;
        }

        var filter = _backup.SearchAll(SomDn, "(&(objectClass=msWMI-Som)(msWMI-ID=" + AdText.Escape(id) + "))", AdScope.OneLevel, All, extendedDn: true).FirstOrDefault();
        if (filter?.Guid is not { } guid)
        {
            item.Warnings.Add($"The WMI filter {id} that the policy uses is not in the backup's directory below {SomDn}: the policy is restored without it.");
            return;
        }

        var name = filter.Text("msWMI-Name") ?? id;
        if (request.Objects.Any(o => o.Guid == guid) || AdCompare.State(filter, Read(_live, guid, true), _recycleBin) == AdObjectStates.Unchanged)
        {
            return;
        }

        // An ordinary object: reanimated, re-created with its name and msWMI-ID (so the policy finds it again), or written back.
        var restored = new AdRestorer(_backup, _live, _domainDn, _schema, _recycleBin)
            .Run(new AdJobRequest { Objects = { new AdRestoreObject { Guid = guid, Memberships = false } }, Recreate = true }, write, log);
        foreach (var sub in restored)
        {
            item.Steps.AddRange(sub.Steps);
            item.Warnings.AddRange(sub.Warnings.Where(w => !w.StartsWith("Re-created with a new objectGUID", StringComparison.Ordinal)));
            if (sub.Outcome == AdRestoreOutcomes.Failed)
            {
                item.Warnings.Add($"The WMI filter {name} was not restored: {sub.Reason}");
            }
        }
    }

    private void AddLinks(AdRestoreItem item, string name, bool write, Action<string> log)
    {
        foreach (var (container, site) in LinkedContainers(_backup, "*" + AdText.Escape(name) + "*"))
        {
            var segment = Segment(container.Text("gPLink") ?? string.Empty, name);
            if (segment is null || container.Guid is not { } guid)
            {
                continue;
            }

            var live = Read(_live, guid, false, site ? ConfigurationDn! : _domainDn);
            if (live is null || live.Flag("isDeleted"))
            {
                item.Warnings.Add($"Not linked to {container.Dn} again: it is not in the live directory.");
                continue;
            }

            // GPMC leaves a single space when it removes the last link.
            var links = (live.Text("gPLink") ?? string.Empty).Trim();
            if (links.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                continue;
            }

            void Link() => Step(item, "link", live.Dn, $"gPLink: add {segment}", write, log,
                () => _live.Modify(live.Dn, new[] { new AdModification(AdModificationKind.Replace, "gPLink", links + segment) }));

            if (!site)
            {
                Link();
                continue;
            }

            // A site is in the configuration partition: a refusal there does not undo the policy.
            try
            {
                Link();
            }
            catch (AdDirectoryException ex)
            {
                item.Warnings.Add($"Not linked to the site {AdText.RdnValue(container.Dn)} again: {ex.Message}. Linking a policy to a site needs rights on the site " +
                    "in the configuration partition (Enterprise Admins, or delegated).");
            }
        }
    }

    /// <summary>The backup's containers whose gPLink matches: the domain and its OUs, and the sites of the configuration partition.</summary>
    private IEnumerable<(AdRecord Container, bool Site)> LinkedContainers(IAdDirectory directory, string pattern)
    {
        foreach (var record in directory.SearchAll(_domainDn, "(gPLink=" + pattern + ")", AdScope.Subtree, All))
        {
            yield return (record, false);
        }

        if (SitesDn is { } sites)
        {
            foreach (var record in directory.SearchAll(sites, "(&(objectClass=site)(gPLink=" + pattern + "))", AdScope.OneLevel, All))
            {
                yield return (record, true);
            }
        }
    }

    /// <summary>The policies a gPLink value names (<c>{GUID}</c>) with their options (1: disabled, 2: enforced).</summary>
    private static IEnumerable<(string Name, int Options)> Segments(string? gpLink)
    {
        foreach (Match part in Regex.Matches(gpLink ?? string.Empty, @"\[([^\]]*)\]"))
        {
            var value = part.Groups[1].Value;
            var name = GuidInBraces.Match(value);
            if (!name.Success)
            {
                continue;
            }

            var separator = value.LastIndexOf(';');
            var options = separator >= 0 && int.TryParse(value.Substring(separator + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
            yield return (name.Value, options);
        }
    }

    /// <summary>The <c>[LDAP://cn={GUID},cn=policies,…;options]</c> part of a gPLink value that names the policy.</summary>
    private static string? Segment(string gpLink, string name)
    {
        var start = 0;
        while ((start = gpLink.IndexOf('[', start)) >= 0)
        {
            var end = gpLink.IndexOf(']', start);
            if (end < 0)
            {
                return null;
            }

            var part = gpLink.Substring(start, end - start + 1);
            if (part.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return part;
            }

            start = end + 1;
        }

        return null;
    }

    private static string Name(AdRecord gpc)
    {
        var name = gpc.Text("cn") ?? AdText.RdnValue(gpc.Dn);
        return GpoName.IsMatch(name) ? name : throw new InvalidOperationException($"{gpc.Dn} is not a group policy container (its name {name} is not a GUID).");
    }

    private AdRecord? FindByName(string name) =>
        _live.Search(_domainDn, "(&(objectClass=groupPolicyContainer)(cn=" + AdText.Escape(name) + "))", AdScope.Subtree, All, 1, null).Records.FirstOrDefault();

    private AdRecord? Read(IAdDirectory directory, Guid guid, bool showDeleted, string? root = null) =>
        directory.Search(root ?? _domainDn, AdText.GuidFilter(guid), AdScope.Subtree, All, 1, null, showDeleted, extendedDn: true).Records.FirstOrDefault();

    private static int Int(string? text) => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;

    private static void Step(AdRestoreItem item, string operation, string target, string text, bool write, Action<string> log, Action action)
    {
        var step = new AdRestoreStep { Operation = operation, Target = target, Text = text };
        item.Steps.Add(step);
        if (!write)
        {
            return;
        }

        action();
        step.Done = true;
        log($"{operation} {target}: {text}");
    }
}
