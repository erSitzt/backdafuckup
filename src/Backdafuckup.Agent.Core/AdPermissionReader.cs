using System;
using System.Collections.Generic;
using System.Linq;
using Backdafuckup.Agent.Protocol;

namespace Backdafuckup.Agent.Core;

/// <summary>Reads the security descriptors of an object in the backup and live, names their SIDs and GUIDs, and compares them.</summary>
public sealed class AdPermissionReader
{
    private const int LookupBatch = 50;
    private const AdSecurityParts WithoutAudit = AdSecurityParts.Owner | AdSecurityParts.Group | AdSecurityParts.Dacl;
    private const AdSecurityParts WithAudit = WithoutAudit | AdSecurityParts.Sacl;

    private readonly IAdDirectory _backup;
    private readonly IAdDirectory _live;
    private readonly string _domainDn;
    private readonly AdSchema _schema;
    private readonly Dictionary<string, string?> _names = new Dictionary<string, string?>(StringComparer.Ordinal);

    public AdPermissionReader(IAdDirectory backup, IAdDirectory live, string domainDn, AdSchema schema)
    {
        _backup = backup;
        _live = live;
        _domainDn = domainDn;
        _schema = schema;
    }

    public Func<Guid, string?> GuidName => _schema.GuidName;

    /// <summary>The note for an object that AdminSDHolder protects (adminCount 1), or null.</summary>
    public static string? ProtectedNote(AdRecord backup, AdRecord? live, string domainDn) =>
        backup.Text("adminCount") == "1" || live?.Text("adminCount") == "1"
            ? $"AdminSDHolder protects this object (adminCount 1): the domain controller holding the PDC role replaces its permissions with those of CN=AdminSDHolder,CN=System,{domainDn} within an hour. Restore the permissions of AdminSDHolder instead, or take the object out of the protected groups first."
            : null;

    /// <summary>
    /// The descriptor with owner, group, permissions and audit entries; if the account may not read the audit entries
    /// ("Manage auditing and security log"), without them and <c>AuditRead</c> false. Null if there is none.
    /// </summary>
    public static (AdSecurityDescriptor? Descriptor, bool AuditRead) ReadDescriptor(IAdDirectory directory, string dn)
    {
        try
        {
            if (AdSecurityDescriptor.Parse(directory.ReadSecurityDescriptor(dn, WithAudit)) is { } full)
            {
                // Read, but none: no audit entries (null stays for "not read").
                full.Sacl ??= new List<byte[]>();
                return (full, true);
            }
        }
        catch (AdDirectoryException ex) when (ex.ResultCode is 50 or 53 or 1)
        {
            // insufficientAccessRights, unwillingToPerform or operationsError: the SACL is not readable for this account.
        }

        var descriptor = AdSecurityDescriptor.Parse(directory.ReadSecurityDescriptor(dn, WithoutAudit));
        if (descriptor is not null)
        {
            descriptor.Sacl = null;
        }

        return (descriptor, false);
    }

    /// <summary>The permissions of an object of the backup next to the live ones; null if the backup's cannot be read.</summary>
    public AdPermissions? Read(AdRecord backup, AdRecord? live)
    {
        var (backupDescriptor, backupAudit) = ReadDescriptor(_backup, backup.Dn);
        if (backupDescriptor is null)
        {
            return null;
        }

        // A deleted or recycled object has no permissions that apply: compared as if gone.
        var current = live is not null && !live.Flag("isDeleted") ? live : null;
        AdSecurityDescriptor? liveDescriptor = null;
        var liveAudit = true;
        if (current is not null)
        {
            (liveDescriptor, liveAudit) = ReadDescriptor(_live, current.Dn);
        }

        Resolve(AdSecurity.Sids(backupDescriptor).Concat(AdSecurity.Sids(liveDescriptor)));
        var permissions = AdSecurity.Compare(backupDescriptor, liveDescriptor, !(backupAudit && liveAudit), Trustee, GuidName);
        permissions.Note = ProtectedNote(backup, live, _domainDn);
        return permissions;
    }

    /// <summary>The account or group name of a SID (sAMAccountName, live first, then the backup), or null.</summary>
    public string? Trustee(string sid)
    {
        if (!_names.ContainsKey(sid))
        {
            Resolve(new[] { Binary(sid) }.Where(b => b is not null).Select(b => b!));
        }

        return _names.TryGetValue(sid, out var name) ? name : null;
    }

    /// <summary>Looks up the names of SIDs not seen yet, a batch at a time.</summary>
    public void Resolve(IEnumerable<byte[]> sids)
    {
        var wanted = sids.Select(s => (Sid: AdText.Sid(s), Bytes: s)).Where(s => s.Sid is not null && !_names.ContainsKey(s.Sid!))
            .GroupBy(s => s.Sid!).Select(g => g.First()).ToList();
        foreach (var directory in new[] { _live, _backup })
        {
            var missing = wanted.Where(w => !_names.TryGetValue(w.Sid!, out var known) || known is null).ToList();
            foreach (var batch in missing.Select((s, i) => (s, i)).GroupBy(x => x.i / LookupBatch, x => x.s))
            {
                var filter = "(|" + string.Concat(batch.Select(s => "(objectSid=" + AdText.EscapeBytes(s.Bytes) + ")")) + ")";
                foreach (var record in directory.SearchAll(_domainDn, filter, AdScope.Subtree, new[] { "objectSid", "sAMAccountName", "name" }))
                {
                    // A foreign security principal (CN=S-1-5-11,CN=ForeignSecurityPrincipals) is named by its SID: the well-known names say more.
                    if (record.Bytes("objectSid") is { } bytes && AdText.Sid(bytes) is { } sid
                        && (record.Text("sAMAccountName") ?? record.Text("name") ?? AdText.RdnValue(record.Dn)) is { } name && name != sid)
                    {
                        _names[sid] = name;
                    }
                }
            }
        }

        foreach (var (sid, _) in wanted.Where(w => !_names.ContainsKey(w.Sid!)))
        {
            _names[sid!] = null;
        }
    }

    /// <summary>The binary form of a SID string (<c>S-1-5-21-…</c>); null if malformed.</summary>
    public static byte[]? Binary(string sid)
    {
        var parts = sid.Split('-');
        if (parts.Length < 3 || parts[0] != "S" || !byte.TryParse(parts[1], out var revision) || !long.TryParse(parts[2], out var authority) || parts.Length - 3 > 15)
        {
            return null;
        }

        var bytes = new byte[8 + ((parts.Length - 3) * 4)];
        bytes[0] = revision;
        bytes[1] = (byte)(parts.Length - 3);
        for (var i = 0; i < 6; i++)
        {
            bytes[7 - i] = (byte)(authority >> (8 * i));
        }

        for (var i = 3; i < parts.Length; i++)
        {
            if (!uint.TryParse(parts[i], out var value))
            {
                return null;
            }

            BitConverter.GetBytes(value).CopyTo(bytes, 8 + ((i - 3) * 4));
        }

        return bytes;
    }
}
