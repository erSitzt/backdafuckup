using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Backdafuckup.Agent.Protocol;

namespace Backdafuckup.Agent.Core;

/// <summary>
/// Writes DNS zones, their settings and names back from a backup's directory, as chosen per record
/// (<see cref="AdJobRequest.Dns"/>). Written records get the zone's next serial; dynamic ones the current time, so they
/// live a whole aging interval, while static ones stay static. After the names the SOA in the directory gets the DNS
/// server's serial + 1 and the DNS server is asked to read the zone from the directory: it keeps its serial in memory,
/// so without that, servers that transfer the zone would not see the restore.
/// </summary>
public sealed class AdDnsRestorer
{
    private readonly AdDns _dns;
    private readonly IAdDirectory _live;
    private readonly IAdEnvironment _environment;
    private readonly Func<DateTime> _now;

    public AdDnsRestorer(AdDns dns, IAdEnvironment environment, Func<DateTime>? now = null)
    {
        _dns = dns;
        _live = dns.Live;
        _environment = environment;
        _now = now ?? (() => DateTime.UtcNow);
    }

    public List<AdRestoreItem> Run(AdJobRequest request, bool write, Action<string> log)
    {
        var items = new List<AdRestoreItem>();
        foreach (var choice in request.Dns.GroupBy(c => c.Zone).Select(g => g.First()))
        {
            items.AddRange(Zone(choice, write, log));
        }

        foreach (var item in items.Where(i => i.Outcome == AdRestoreOutcomes.Planned))
        {
            if (item.Steps.Count == 0)
            {
                item.Action = AdRestoreActions.None;
                continue;
            }

            item.Outcome = write ? AdRestoreOutcomes.Done : AdRestoreOutcomes.Planned;
        }

        foreach (var item in items.Where(i => i.Action == AdRestoreActions.None && i.Outcome != AdRestoreOutcomes.Failed && i.Outcome != AdRestoreOutcomes.Skipped))
        {
            item.Outcome = AdRestoreOutcomes.Skipped;
            item.Reason ??= "Nothing to restore: it is as in the backup, or nothing was chosen.";
        }

        return items;
    }

    private List<AdRestoreItem> Zone(AdDnsChoice choice, bool write, Action<string> log)
    {
        var item = new AdRestoreItem { Guid = choice.Zone, ObjectClass = "dnsZone" };
        var items = new List<AdRestoreItem> { item };
        ZoneMatch zone;
        try
        {
            zone = _dns.FindZone(choice.Zone);
        }
        catch (AdDirectoryException ex)
        {
            item.Outcome = AdRestoreOutcomes.Failed;
            item.Reason = ex.Message;
            return items;
        }

        item.Dn = zone.Backup.Dn;
        item.State = zone.Info.State;
        item.LiveDn = zone.Info.LiveDn;
        if (zone.Info.Unavailable is { } unavailable)
        {
            item.Outcome = AdRestoreOutcomes.Skipped;
            item.Reason = unavailable;
            return items;
        }

        var whole = zone.Info.State is AdObjectStates.Deleted or AdObjectStates.Recycled or AdObjectStates.Gone;
        if (whole && !choice.Restore)
        {
            item.Outcome = AdRestoreOutcomes.Skipped;
            item.Reason = $"The zone is {zone.Info.State} in {_live.Endpoint}: choose to restore the whole zone.";
            return items;
        }

        if (whole && zone.Info.LiveElsewhere is { } elsewhere)
        {
            item.Outcome = AdRestoreOutcomes.Skipped;
            item.Reason = $"A zone of this name is live in another partition ({elsewhere}); restoring it here would make two zones of that name.";
            return items;
        }

        // Names are matched before anything is written: a zone renamed back keeps its names below it.
        var names = whole ? _dns.MatchNames(zone, _dns.AllNames(zone)) : _dns.FindNames(zone, choice.Names.Select(n => n.Name).ToList());
        var serverSerial = whole ? null : _environment.DnsSerial(zone.Info.Name);
        var serial = unchecked(new[] { serverSerial ?? 0, SoaSerial(names) ?? 0, LiveSoaSerial(zone) ?? 0 }.Max() + 1);
        var liveZoneDn = zone.Backup.Dn;
        var wrote = false;
        Guard(item, () =>
        {
            if (whole)
            {
                RestoreZone(zone, item, write, log);
                wrote = true;
            }
            else
            {
                liveZoneDn = zone.Live!.Dn;
                item.Action = AdRestoreActions.None;
                if (choice.Settings.Count > 0)
                {
                    wrote |= WriteSettings(zone, choice.Settings, item, write, log);
                }
            }
        });
        if (item.Outcome == AdRestoreOutcomes.Failed || item.Outcome == AdRestoreOutcomes.Skipped)
        {
            return items;
        }

        var recordsWritten = false;
        var soaWritten = false;
        foreach (var name in names)
        {
            var nameItem = new AdRestoreItem
            {
                Guid = name.View.Guid,
                Dn = name.Backup.Dn,
                ObjectClass = "dnsNode",
                State = name.View.State,
                LiveDn = name.View.LiveDn,
            };
            items.Add(nameItem);
            var nameChoice = whole ? null : choice.Names.FirstOrDefault(n => string.Equals(n.Name, name.View.Name, StringComparison.OrdinalIgnoreCase));
            var add = whole ? AdDns.Records(name.Backup).Select(r => r.Key).ToList() : nameChoice?.Add ?? new List<string>();
            var remove = whole ? new List<string>() : nameChoice?.Remove ?? new List<string>();
            Guard(nameItem, () => recordsWritten |= WriteName(name, liveZoneDn, add, remove, serial, nameItem, write, log));
            soaWritten |= name.View.Name == "@" && nameItem.Outcome != AdRestoreOutcomes.Failed && nameItem.Steps.Count > 0
                && AdDns.Records(name.Backup).Any(r => r.Type == DnsRecordValue.SoaType && add.Contains(r.Key));
        }

        foreach (var missing in whole ? Enumerable.Empty<AdDnsNameChoice>() : choice.Names.Where(c => names.All(n => !string.Equals(n.View.Name, c.Name, StringComparison.OrdinalIgnoreCase))))
        {
            items.Add(new AdRestoreItem
            {
                Dn = missing.Name,
                ObjectClass = "dnsNode",
                Outcome = AdRestoreOutcomes.Skipped,
                Reason = $"The backup has no name '{missing.Name}' with records in zone {zone.Info.Name}.",
            });
        }

        if (whole)
        {
            item.Warnings.Add($"The DNS server on {_environment.HostName} loads the restored zone {zone.Info.Name} at its next poll of the directory (every 3 minutes by default).");
        }
        else if (recordsWritten || wrote)
        {
            Guard(item, () => Finish(zone, liveZoneDn, serial, serverSerial, recordsWritten && !soaWritten, item, write, log));
            if (recordsWritten && serverSerial is null)
            {
                item.Warnings.Add($"The DNS server on {_environment.HostName} did not answer a query for the serial of zone {zone.Info.Name}, so the new serial "
                    + "follows the one in the directory, which can be lower than the server's. Servers that copy the zone by zone transfer may then get the "
                    + "change only when the serial passes theirs.");
            }
        }

        return items;
    }

    /// <summary>Brings a deleted or gone zone back with the backup's settings: renamed back, reanimated or added anew.</summary>
    private void RestoreZone(ZoneMatch zone, AdRestoreItem item, bool write, Action<string> log)
    {
        var target = zone.Backup.Dn;
        var settings = zone.Backup.Values("dnsProperty").ToList();
        var live = zone.Live;
        if (live is not null && !live.Flag("isDeleted"))
        {
            // Renamed ..Deleted-<zone> by the DNS server, not yet deleted.
            item.Action = AdRestoreActions.Modify;
            Step(item, "move", live.Dn, $"renamed back to {zone.Info.Name}", write, log,
                () => _live.Move(live.Dn, Rdn(target), AdText.Parent(target)!));
        }
        else if (live is not null && zone.Info.State != AdObjectStates.Recycled)
        {
            item.Action = AdRestoreActions.Reanimate;
            Step(item, "reanimate", live.Dn, $"back from Deleted Objects to {target}", write, log,
                () => _live.Modify(live.Dn, new[]
                {
                    new AdModification(AdModificationKind.Delete, "isDeleted"),
                    new AdModification(AdModificationKind.Replace, "distinguishedName", target),
                }, showDeleted: true));
        }
        else
        {
            item.Action = AdRestoreActions.Recreate;
            item.Warnings.Add("Re-created with a new objectGUID: permissions on the zone are the container's defaults, not the backup's.");
            var attributes = new Dictionary<string, List<object>>(StringComparer.OrdinalIgnoreCase) { ["objectClass"] = new List<object> { "top", "dnsZone" } };
            if (settings.Count > 0)
            {
                attributes["dnsProperty"] = settings;
            }

            Step(item, "add", target, $"new zone {zone.Info.Name} with {settings.Count} setting(s)", write, log, () => _live.Add(target, attributes));
            item.LiveDn = target;
            return;
        }

        if (settings.Count > 0)
        {
            Step(item, "modify", target, $"settings as in the backup: {Describe(AdDns.Settings(zone.Backup))}", write, log,
                () => _live.Modify(target, new[] { new AdModification(AdModificationKind.Replace, "dnsProperty", settings.ToArray()) }));
        }

        item.LiveDn = target;
    }

    /// <summary>Writes the chosen settings of a live zone as in the backup (a setting the backup lacks is removed).</summary>
    private bool WriteSettings(ZoneMatch zone, List<uint> ids, AdRestoreItem item, bool write, Action<string> log)
    {
        var backup = AdDns.Settings(zone.Backup);
        var live = AdDns.Settings(zone.Live!);
        var changed = ids.Distinct().Where(id => !AdDns.SameSetting(backup.Where(p => p.Id == id).ToList(), live.Where(p => p.Id == id).ToList())).ToList();
        if (changed.Count == 0)
        {
            return false;
        }

        // Live values this agent cannot read are kept as they are.
        var values = zone.Live!.Values("dnsProperty").Where(v => DnsPropertyValue.TryParse(v) is not { } p || !changed.Contains(p.Id))
            .Concat(backup.Where(p => changed.Contains(p.Id)).Select(p => (object)p.Raw)).ToArray();
        var text = string.Join("; ", changed.Select(id =>
            $"{DnsText.PropertyName(id)}: {Text(live, id)} → {Text(backup, id)}"));
        item.Action = AdRestoreActions.Modify;
        Step(item, "modify", zone.Live!.Dn, text, write, log,
            () => _live.Modify(zone.Live!.Dn, new[] { new AdModification(AdModificationKind.Replace, "dnsProperty", values) }));
        return true;
    }

    /// <summary>
    /// Writes a name's records: the chosen ones of the backup (replacing a live record with the same key), the live ones
    /// not chosen for removal. A deleted name is reanimated or added anew, a tombstoned one made live again.
    /// </summary>
    private bool WriteName(NameMatch name, string liveZoneDn, List<string> add, List<string> remove, uint serial, AdRestoreItem item, bool write, Action<string> log)
    {
        var backup = AdDns.Records(name.Backup);
        var live = name.Live;
        var usable = live is not null && !live.Flag("isDeleted") && !live.Flag("dNSTombstoned");
        var current = usable ? AdDns.Records(live!) : new List<DnsRecordValue>();
        var chosen = backup.Where(r => add.Contains(r.Key) && !current.Any(c => c.SameAs(r))).ToList();
        var removed = current.Where(c => remove.Contains(c.Key) && backup.All(b => b.Key != c.Key)).ToList();
        var replaced = current.Where(c => chosen.Any(r => r.Key == c.Key)).ToList();
        foreach (var key in add.Where(k => backup.All(b => b.Key != k)))
        {
            item.Warnings.Add($"The backup has no record {key} for {name.View.Name}.");
        }

        if (usable && chosen.Count == 0 && removed.Count == 0)
        {
            item.Action = AdRestoreActions.None;
            return false;
        }

        if (!usable && chosen.Count == 0)
        {
            item.Action = AdRestoreActions.None;
            item.Reason = "No records of the backup chosen.";
            return false;
        }

        var now = _now();
        var hours = DnsRecordValue.Hours(now);
        var written = chosen.Select(r => r.With(serial, r.Static ? 0 : hours)).ToList();
        var kept = live is null || !usable ? new List<object>()
            : live.Values("dnsRecord").Where(v => DnsRecordValue.TryParse(v) is not { } r
                || (r.Type != DnsRecordValue.TombstoneType && !removed.Any(x => x.Key == r.Key) && !replaced.Any(x => x.Key == r.Key))).ToList();
        var values = kept.Concat(written.Select(r => (object)r.ToBytes())).ToList();
        var empty = values.Count == 0;
        if (empty)
        {
            // Every record removed: tombstoned as the DNS server does when it deletes a name's last record.
            values.Add(DnsRecordValue.Tombstone(serial, now).ToBytes());
        }

        var text = string.Join("; ", written.Select(r => (replaced.Any(x => x.Key == r.Key) ? "replace " : "add ") + r.Describe())
            .Concat(removed.Select(r => "remove " + r.Describe())));
        var target = Rdn(name.Backup.Dn) + "," + liveZoneDn;
        if (live is null || name.View.State == AdObjectStates.Recycled)
        {
            item.Action = AdRestoreActions.Recreate;
            Step(item, "add", target, $"new name {name.View.Name}: {text}", write, log,
                () => _live.Add(target, new Dictionary<string, List<object>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["objectClass"] = new List<object> { "top", "dnsNode" },
                    ["dnsRecord"] = values,
                }));
            item.LiveDn = target;
            return true;
        }

        var dn = live.Dn;
        if (live.Flag("isDeleted"))
        {
            item.Action = AdRestoreActions.Reanimate;
            Step(item, "reanimate", live.Dn, $"back from Deleted Objects to {target}", write, log,
                () => _live.Modify(live.Dn, new[]
                {
                    new AdModification(AdModificationKind.Delete, "isDeleted"),
                    new AdModification(AdModificationKind.Replace, "distinguishedName", target),
                }, showDeleted: true));
            dn = target;
        }
        else
        {
            item.Action = AdRestoreActions.Modify;
            dn = Rdn(live.Dn) + "," + liveZoneDn;
        }

        var changes = new List<AdModification> { new AdModification(AdModificationKind.Replace, "dnsRecord", values.ToArray()) };
        if (empty)
        {
            changes.Add(new AdModification(AdModificationKind.Replace, "dNSTombstoned", "TRUE"));
            text += "; no records left: tombstoned";
        }
        else if (live.Flag("dNSTombstoned") || live.Flag("isDeleted"))
        {
            changes.Add(new AdModification(AdModificationKind.Replace, "dNSTombstoned", "FALSE"));
            text += live.Flag("dNSTombstoned") ? "; no longer tombstoned" : string.Empty;
        }

        Step(item, "modify", dn, text, write, log, () => _live.Modify(dn, changes));
        item.LiveDn = dn;
        return true;
    }

    /// <summary>
    /// The SOA in the directory gets the new serial, and the DNS server reads the zone from the directory. A failed reload
    /// is a warning: the DNS server reads the change at its next poll.
    /// </summary>
    private void Finish(ZoneMatch zone, string liveZoneDn, uint serial, uint? serverSerial, bool records, AdRestoreItem item, bool write, Action<string> log)
    {
        if (item.Action == AdRestoreActions.None)
        {
            item.Action = AdRestoreActions.Modify;
        }

        if (records)
        {
            var apexDn = "DC=@," + liveZoneDn;
            var values = Read(apexDn)?.Values("dnsRecord").ToArray() ?? new object[0];
            var index = Array.FindIndex(values, v => DnsRecordValue.TryParse(v)?.Type == DnsRecordValue.SoaType);
            if (index < 0)
            {
                item.Warnings.Add($"Zone {zone.Info.Name} has no SOA record in {_live.Endpoint} ({apexDn}): its serial was not raised.");
            }
            else
            {
                var record = DnsRecordValue.Parse((byte[])values[index]);
                var before = serverSerial is { } s ? s.ToString(CultureInfo.InvariantCulture) + " (DNS server)" : record.SoaSerial?.ToString(CultureInfo.InvariantCulture) ?? "?";
                values[index] = record.With(serial, record.Timestamp).ToBytes();
                Step(item, "modify", apexDn, $"SOA serial {before} → {serial.ToString(CultureInfo.InvariantCulture)}", write, log,
                    () => _live.Modify(apexDn, new[] { new AdModification(AdModificationKind.Replace, "dnsRecord", values) }));
            }
        }

        var step = new AdRestoreStep { Operation = "reload", Target = zone.Info.Name, Text = $"the DNS server on {_environment.HostName} reads the zone from the directory" };
        item.Steps.Add(step);
        if (!write)
        {
            return;
        }

        if (_environment.ReloadDnsZone(zone.Info.Name) is { } failed)
        {
            item.Warnings.Add($"The DNS server on {_environment.HostName} did not read zone {zone.Info.Name} from the directory now ({failed}); it reads the change at its next poll (every 3 minutes by default).");
            log($"reload {zone.Info.Name}: failed, {failed}");
            return;
        }

        step.Done = true;
        log($"reload {zone.Info.Name}: {step.Text}");
    }

    private AdRecord? Read(string dn)
    {
        try
        {
            return _live.Search(dn, "(objectClass=*)", AdScope.Base, new[] { "dnsRecord" }, 1, null).Records.FirstOrDefault();
        }
        catch (AdDirectoryException ex) when (ex.ResultCode == 32)
        {
            return null;
        }
    }

    /// <summary>The SOA serial of the apex (@) among the matched names, backup and live, if it is one of them.</summary>
    private static uint? SoaSerial(List<NameMatch> names) =>
        names.Where(n => n.View.Name == "@").SelectMany(n => AdDns.Records(n.Backup).Concat(n.Live is null ? Enumerable.Empty<DnsRecordValue>() : AdDns.Records(n.Live)))
            .Select(r => r.SoaSerial).Where(s => s is not null).Max();

    /// <summary>The SOA serial in the live directory (the DNS server's may be higher: it keeps its own in memory).</summary>
    private uint? LiveSoaSerial(ZoneMatch zone)
    {
        if (zone.Live is null || zone.Live.Flag("isDeleted"))
        {
            return null;
        }

        return Read("DC=@," + zone.Live.Dn) is { } apex ? AdDns.Records(apex).Select(r => r.SoaSerial).Where(s => s is not null).Max() : null;
    }

    private static string Text(List<DnsPropertyValue> settings, uint id)
    {
        var values = settings.Where(p => p.Id == id).ToList();
        return values.Count == 0 ? "(not set)" : string.Join("; ", values.Select(p => p.Text));
    }

    private static string Describe(List<DnsPropertyValue> settings) =>
        settings.Count == 0 ? "(none)" : string.Join("; ", settings.Select(p => $"{p.Name} {p.Text}"));

    private static string Rdn(string dn) => AdText.Parent(dn) is { } parent ? dn.Substring(0, dn.Length - parent.Length - 1) : dn;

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

    private static void Guard(AdRestoreItem item, Action action)
    {
        try
        {
            action();
        }
        catch (AdDirectoryException ex)
        {
            item.Outcome = AdRestoreOutcomes.Failed;
            item.Reason = ex.Message;
        }
    }
}
