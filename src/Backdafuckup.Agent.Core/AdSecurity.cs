using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Backdafuckup.Agent.Protocol;

namespace Backdafuckup.Agent.Core;

/// <summary>Which parts of a security descriptor a read or write covers (the LDAP_SERVER_SD_FLAGS control, [MS-ADTS] 3.1.1.3.4.1.11).</summary>
[Flags]
public enum AdSecurityParts
{
    None = 0,
    Owner = 1,
    Group = 2,
    Dacl = 4,
    Sacl = 8,
}

/// <summary>
/// A security descriptor in self-relative form ([MS-DTYP] 2.4.6) with its access control entries kept as they are
/// (bytes), so that entries can be compared, added and removed without changing them.
/// </summary>
public sealed class AdSecurityDescriptor
{
    public const ushort DaclPresent = 0x0004;
    public const ushort SaclPresent = 0x0010;
    public const ushort DaclProtected = 0x1000;
    public const ushort SelfRelative = 0x8000;

    public ushort Control { get; set; }

    public byte[]? Owner { get; set; }

    public byte[]? Group { get; set; }

    /// <summary>The audit entries; null: no SACL (or not read).</summary>
    public List<byte[]>? Sacl { get; set; }

    /// <summary>The permission entries; null: no DACL (everyone has full access).</summary>
    public List<byte[]>? Dacl { get; set; }

    public bool Protected => (Control & DaclProtected) != 0;

    /// <summary>Parses a self-relative security descriptor; null if it is not one.</summary>
    public static AdSecurityDescriptor? Parse(byte[]? bytes)
    {
        if (bytes is null || bytes.Length < 20 || bytes[0] != 1)
        {
            return null;
        }

        try
        {
            var control = BitConverter.ToUInt16(bytes, 2);
            var descriptor = new AdSecurityDescriptor
            {
                Control = control,
                Owner = Sid(bytes, BitConverter.ToInt32(bytes, 4)),
                Group = Sid(bytes, BitConverter.ToInt32(bytes, 8)),
                Sacl = (control & SaclPresent) != 0 ? Acl(bytes, BitConverter.ToInt32(bytes, 12)) : null,
                Dacl = (control & DaclPresent) != 0 ? Acl(bytes, BitConverter.ToInt32(bytes, 16)) : null,
            };
            return descriptor;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The self-relative form: header, owner, group, SACL, DACL.</summary>
    public byte[] ToBytes()
    {
        var buffer = new List<byte>(new byte[20]);
        int Put(byte[]? part)
        {
            if (part is null)
            {
                return 0;
            }

            var offset = buffer.Count;
            buffer.AddRange(part);
            return offset;
        }

        var control = (ushort)(Control | SelfRelative);
        control = (ushort)(Sacl is null ? control & ~SaclPresent : control | SaclPresent);
        control = (ushort)(Dacl is null ? control & ~DaclPresent : control | DaclPresent);
        var owner = Put(Owner);
        var group = Put(Group);
        var sacl = Put(Sacl is null ? null : AclBytes(Sacl));
        var dacl = Put(Dacl is null ? null : AclBytes(Dacl));
        var bytes = buffer.ToArray();
        bytes[0] = 1;
        BitConverter.GetBytes(control).CopyTo(bytes, 2);
        BitConverter.GetBytes(owner).CopyTo(bytes, 4);
        BitConverter.GetBytes(group).CopyTo(bytes, 8);
        BitConverter.GetBytes(sacl).CopyTo(bytes, 12);
        BitConverter.GetBytes(dacl).CopyTo(bytes, 16);
        return bytes;
    }

    /// <summary>An ACL ([MS-DTYP] 2.4.5): revision 4 (DS) when it holds object entries, else 2.</summary>
    private static byte[] AclBytes(List<byte[]> aces)
    {
        var size = 8 + aces.Sum(a => a.Length);
        var bytes = new byte[size];
        bytes[0] = (byte)(aces.Any(a => a[0] is >= 5 and <= 8) ? 4 : 2);
        BitConverter.GetBytes((ushort)size).CopyTo(bytes, 2);
        BitConverter.GetBytes((ushort)aces.Count).CopyTo(bytes, 4);
        var position = 8;
        foreach (var ace in aces)
        {
            ace.CopyTo(bytes, position);
            position += ace.Length;
        }

        return bytes;
    }

    private static byte[]? Sid(byte[] bytes, int offset)
    {
        if (offset == 0)
        {
            return null;
        }

        Check(bytes, offset, 8);
        var length = 8 + (bytes[offset + 1] * 4);
        Check(bytes, offset, length);
        var sid = new byte[length];
        Array.Copy(bytes, offset, sid, 0, length);
        return sid;
    }

    private static List<byte[]> Acl(byte[] bytes, int offset)
    {
        var aces = new List<byte[]>();
        if (offset == 0)
        {
            return aces;
        }

        Check(bytes, offset, 8);
        var count = BitConverter.ToUInt16(bytes, offset + 4);
        var position = offset + 8;
        for (var i = 0; i < count; i++)
        {
            Check(bytes, position, 4);
            var size = BitConverter.ToUInt16(bytes, position + 2);
            if (size < 8)
            {
                throw new ArgumentException($"An access control entry at offset {position} has the size {size}.");
            }

            Check(bytes, position, size);
            var ace = new byte[size];
            Array.Copy(bytes, position, ace, 0, size);
            aces.Add(ace);
            position += size;
        }

        return aces;
    }

    private static void Check(byte[] bytes, int offset, int length)
    {
        if (offset < 0 || length < 0 || offset + length > bytes.Length)
        {
            throw new ArgumentException($"The security descriptor ends at {bytes.Length} bytes, before offset {offset} + {length}.");
        }
    }
}

/// <summary>Reads access control entries as text, compares two descriptors entry by entry, and merges the chosen entries.</summary>
public static class AdSecurity
{
    private const byte ObjectInherit = 0x01;
    private const byte ContainerInherit = 0x02;
    private const byte NoPropagate = 0x04;
    private const byte InheritOnly = 0x08;
    private const byte InheritedFlag = 0x10;
    private const byte SuccessfulAccess = 0x40;
    private const byte FailedAccess = 0x80;
    private const int FullControl = 0x000F01FF;
    private const int ReadRights = 0x00020094;
    private const int WriteRights = 0x00020028;

    private static readonly Dictionary<string, string> WellKnown = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["S-1-1-0"] = "Everyone",
        ["S-1-3-0"] = "CREATOR OWNER",
        ["S-1-3-1"] = "CREATOR GROUP",
        ["S-1-3-4"] = "OWNER RIGHTS",
        ["S-1-5-2"] = "NETWORK",
        ["S-1-5-4"] = "INTERACTIVE",
        ["S-1-5-7"] = "ANONYMOUS LOGON",
        ["S-1-5-9"] = "ENTERPRISE DOMAIN CONTROLLERS",
        ["S-1-5-10"] = "SELF",
        ["S-1-5-11"] = "Authenticated Users",
        ["S-1-5-12"] = "RESTRICTED",
        ["S-1-5-15"] = "This Organization",
        ["S-1-5-18"] = "SYSTEM",
        ["S-1-5-19"] = "LOCAL SERVICE",
        ["S-1-5-20"] = "NETWORK SERVICE",
        ["S-1-5-33"] = "WRITE RESTRICTED",
        ["S-1-5-1000"] = "Other Organization",
    };

    private static readonly (int Bit, string Name)[] DsRights =
    {
        (0x00000001, "Create child"), (0x00000002, "Delete child"), (0x00000004, "List contents"), (0x00000008, "Validated write"),
        (0x00000010, "Read property"), (0x00000020, "Write property"), (0x00000040, "Delete tree"), (0x00000080, "List object"),
        (0x00000100, "Control access"), (0x00010000, "Delete"), (0x00020000, "Read permissions"), (0x00040000, "Modify permissions"),
        (0x00080000, "Modify owner"), (0x01000000, "Access system security"), (0x10000000, "Generic all"), (0x20000000, "Generic execute"),
        (0x40000000, "Generic write"), (unchecked((int)0x80000000), "Generic read"),
    };

    /// <summary>Identifies an entry: its bytes without the inherited flag, as hex.</summary>
    public static string Key(byte[] ace)
    {
        var copy = (byte[])ace.Clone();
        copy[1] = (byte)(copy[1] & ~InheritedFlag);
        return BitConverter.ToString(copy).Replace("-", string.Empty).ToLowerInvariant();
    }

    public static bool IsInherited(byte[] ace) => (ace[1] & InheritedFlag) != 0;

    public static bool IsDeny(byte[] ace) => ace[0] is 1 or 6;

    /// <summary>The SID an entry is for (string form).</summary>
    public static string TrusteeSid(byte[] ace)
    {
        var offset = SidOffset(ace);
        var sid = new byte[ace.Length - offset];
        Array.Copy(ace, offset, sid, 0, sid.Length);
        return AdText.Sid(sid) ?? "S-?";
    }

    /// <summary>The binary SIDs an entry or descriptor names (for looking up their names).</summary>
    public static IEnumerable<byte[]> Sids(AdSecurityDescriptor? descriptor)
    {
        if (descriptor is null)
        {
            yield break;
        }

        foreach (var sid in new[] { descriptor.Owner, descriptor.Group }.Where(s => s is not null))
        {
            yield return sid!;
        }

        foreach (var ace in (descriptor.Dacl ?? new List<byte[]>()).Concat(descriptor.Sacl ?? new List<byte[]>()))
        {
            var offset = SidOffset(ace);
            if (offset < ace.Length)
            {
                var sid = new byte[ace.Length - offset];
                Array.Copy(ace, offset, sid, 0, sid.Length);
                yield return sid;
            }
        }
    }

    /// <summary>An entry as text: who, allow or deny (or audit), the rights and where they apply.</summary>
    public static AdAce Describe(byte[] ace, Func<string, string?> trustee, Func<Guid, string?> guidName)
    {
        var type = ace[0];
        var flags = ace[1];
        var mask = BitConverter.ToInt32(ace, 4);
        Guid? objectType = null;
        Guid? inheritedType = null;
        if (type is >= 5 and <= 8)
        {
            var objectFlags = BitConverter.ToInt32(ace, 8);
            var position = 12;
            if ((objectFlags & 1) != 0)
            {
                objectType = new Guid(Slice(ace, position, 16));
                position += 16;
            }

            if ((objectFlags & 2) != 0)
            {
                inheritedType = new Guid(Slice(ace, position, 16));
            }
        }

        var sid = TrusteeSid(ace);
        return new AdAce
        {
            Key = Key(ace),
            Inherited = IsInherited(ace),
            Sid = sid,
            Trustee = Name(sid, trustee),
            Type = type switch
            {
                0 or 5 => "allow",
                1 or 6 => "deny",
                2 or 7 => (flags & (SuccessfulAccess | FailedAccess)) switch
                {
                    SuccessfulAccess => "audit success",
                    FailedAccess => "audit failure",
                    _ => "audit success and failure",
                },
                _ => $"type {type}",
            },
            Rights = Rights(mask, objectType, guidName),
            AppliesTo = AppliesTo(flags, inheritedType, guidName),
        };
    }

    /// <summary>The name of a SID: from the directory, a well-known one, or the SID itself.</summary>
    public static string Name(string sid, Func<string, string?> trustee) =>
        trustee(sid) ?? (WellKnown.TryGetValue(sid, out var known) ? known : sid);

    /// <summary>The permissions of the backup next to the live ones (null live: the object is gone).</summary>
    public static AdPermissions Compare(AdSecurityDescriptor backup, AdSecurityDescriptor? live, bool auditUnreadable, Func<string, string?> trustee, Func<Guid, string?> guidName)
    {
        var result = new AdPermissions
        {
            OwnerBackup = Owner(backup, trustee),
            OwnerLive = live is null ? null : Owner(live, trustee),
            ProtectedBackup = backup.Protected,
            ProtectedLive = live?.Protected ?? false,
            AuditUnreadable = auditUnreadable,
        };
        result.OwnerChanged = live is not null && !Same(backup.Owner, live.Owner);
        result.Entries = Entries(backup.Dacl, live?.Dacl, trustee, guidName);
        result.Audit = auditUnreadable ? new List<AdAce>() : Entries(backup.Sacl, live?.Sacl, trustee, guidName);
        result.Changed = live is not null && (result.OwnerChanged || result.ProtectedBackup != result.ProtectedLive
            || result.Entries.Any(e => !e.Inherited && e.Where != AdDnsRecordPlaces.Both)
            || result.Audit.Any(e => !e.Inherited && e.Where != AdDnsRecordPlaces.Both));
        return result;
    }

    /// <summary>Whether the explicit permission entries, the owner or the protection differ (the search filter; no audit entries).</summary>
    public static bool Differs(AdSecurityDescriptor? backup, AdSecurityDescriptor? live) =>
        backup is not null && live is not null
        && (!Same(backup.Owner, live.Owner) || backup.Protected != live.Protected
            || !new HashSet<string>(Explicit(backup.Dacl).Select(Key)).SetEquals(Explicit(live.Dacl).Select(Key)));

    /// <summary>
    /// The descriptor to write: the live one with the chosen entries of the backup added and the chosen live ones
    /// removed, explicit denies before explicit allows; the inherited entries are left out, as the domain controller
    /// computes them again from the parent. Returns the parts that change (none: nothing to write), what changes of the
    /// permission and audit entries as text, and the owner change as text (written on its own: a domain controller may
    /// refuse an owner the account is not allowed to set).
    /// </summary>
    public static (AdSecurityDescriptor Result, AdSecurityParts Parts, List<string> Changes, string? OwnerChange) Merge(
        AdSecurityDescriptor backup, AdSecurityDescriptor live, AdPermissionChoice choice, Func<string, string?> trustee, Func<Guid, string?> guidName)
    {
        var parts = AdSecurityParts.None;
        var changes = new List<string>();
        string? ownerChange = null;
        var result = new AdSecurityDescriptor { Control = live.Control, Owner = live.Owner, Group = live.Group };

        if ((choice.Owner || choice.All) && backup.Owner is not null && !Same(backup.Owner, live.Owner))
        {
            result.Owner = backup.Owner;
            parts |= AdSecurityParts.Owner;
            ownerChange = $"{Owner(live, trustee)} → {Owner(backup, trustee)}";
        }

        var dacl = Choose(Explicit(backup.Dacl).ToList(), Explicit(live.Dacl).ToList(), choice.All, choice.Add, choice.Remove, trustee, guidName, changes);
        var protect = (choice.Protection || choice.All) && backup.Protected != live.Protected;
        if (protect)
        {
            result.Control = (ushort)(backup.Protected ? result.Control | AdSecurityDescriptor.DaclProtected : result.Control & ~AdSecurityDescriptor.DaclProtected);
            changes.Add($"inherits from the parent: {(live.Protected ? "no" : "yes")} → {(backup.Protected ? "no" : "yes")}");
        }

        if (dacl is not null || protect)
        {
            result.Dacl = dacl ?? Explicit(live.Dacl).ToList();
            parts |= AdSecurityParts.Dacl;
        }

        // The audit entries only where both sides could be read (the caller leaves them out otherwise).
        var sacl = backup.Sacl is null || live.Sacl is null ? null
            : Choose(Explicit(backup.Sacl).ToList(), Explicit(live.Sacl).ToList(), choice.All, choice.AuditAdd, choice.AuditRemove, trustee, guidName, changes);
        if (sacl is not null)
        {
            result.Sacl = sacl;
            parts |= AdSecurityParts.Sacl;
        }

        return (result, parts, changes, ownerChange);
    }

    /// <summary>Explicit denies first, then the other explicit entries, each group in its order ([MS-DTYP] 2.4.5, canonical order).</summary>
    public static List<byte[]> Canonical(IEnumerable<byte[]> aces)
    {
        var list = aces.ToList();
        return list.Where(IsDeny).Concat(list.Where(a => !IsDeny(a))).ToList();
    }

    /// <remarks>An audit entry's type says it is one ("audit success …"), so the texts need no prefix.</remarks>
    private static List<byte[]>? Choose(List<byte[]> backup, List<byte[]> live, bool all, List<string> add, List<string> remove,
        Func<string, string?> trustee, Func<Guid, string?> guidName, List<string> changes)
    {
        var liveKeys = new HashSet<string>(live.Select(Key));
        var backupKeys = new HashSet<string>(backup.Select(Key));
        var adds = backup.Where(a => !liveKeys.Contains(Key(a)) && (all || add.Contains(Key(a)))).ToList();
        var removes = live.Where(a => !backupKeys.Contains(Key(a)) && (all || remove.Contains(Key(a)))).ToList();
        if (adds.Count == 0 && removes.Count == 0)
        {
            return null;
        }

        string Text(byte[] ace)
        {
            var d = Describe(ace, trustee, guidName);
            return $"{d.Type} {d.Trustee}: {d.Rights} ({d.AppliesTo.ToLowerInvariant()})";
        }

        changes.AddRange(adds.Select(a => $"add {Text(a)}"));
        changes.AddRange(removes.Select(a => $"remove {Text(a)}"));
        var removed = new HashSet<string>(removes.Select(Key));
        return Canonical(live.Where(a => !removed.Contains(Key(a))).Concat(adds));
    }

    private static List<AdAce> Entries(List<byte[]>? backup, List<byte[]>? live, Func<string, string?> trustee, Func<Guid, string?> guidName)
    {
        var result = new List<AdAce>();
        var liveKeys = new HashSet<string>((live ?? new List<byte[]>()).Select(a => (IsInherited(a) ? "i" : "e") + Key(a)));
        var backupKeys = new HashSet<string>((backup ?? new List<byte[]>()).Select(a => (IsInherited(a) ? "i" : "e") + Key(a)));
        foreach (var ace in backup ?? new List<byte[]>())
        {
            var entry = Describe(ace, trustee, guidName);
            entry.Where = live is null ? AdDnsRecordPlaces.Backup : liveKeys.Contains((entry.Inherited ? "i" : "e") + entry.Key) ? AdDnsRecordPlaces.Both : AdDnsRecordPlaces.Backup;
            result.Add(entry);
        }

        foreach (var ace in live ?? new List<byte[]>())
        {
            var entry = Describe(ace, trustee, guidName);
            if (!backupKeys.Contains((entry.Inherited ? "i" : "e") + entry.Key))
            {
                entry.Where = AdDnsRecordPlaces.Live;
                result.Add(entry);
            }
        }

        // Explicit entries first (they are what a restore writes), then the inherited ones.
        return result.Where(e => !e.Inherited).Concat(result.Where(e => e.Inherited)).ToList();
    }

    private static IEnumerable<byte[]> Explicit(List<byte[]>? aces) => (aces ?? new List<byte[]>()).Where(a => !IsInherited(a));

    private static string? Owner(AdSecurityDescriptor descriptor, Func<string, string?> trustee) =>
        descriptor.Owner is { } owner && AdText.Sid(owner) is { } sid ? Name(sid, trustee) : null;

    private static bool Same(byte[]? a, byte[]? b) => a is null ? b is null : b is not null && a.SequenceEqual(b);

    private static int SidOffset(byte[] ace)
    {
        if (ace[0] is >= 5 and <= 8)
        {
            var objectFlags = BitConverter.ToInt32(ace, 8);
            return 12 + ((objectFlags & 1) != 0 ? 16 : 0) + ((objectFlags & 2) != 0 ? 16 : 0);
        }

        return 8;
    }

    private static byte[] Slice(byte[] bytes, int offset, int length)
    {
        var slice = new byte[length];
        Array.Copy(bytes, offset, slice, 0, length);
        return slice;
    }

    private static string Rights(int mask, Guid? objectType, Func<Guid, string?> guidName)
    {
        var target = objectType is { } guid ? guidName(guid) ?? guid.ToString("D") : null;
        if (mask == FullControl || (mask & 0x10000000) != 0)
        {
            return target is null ? "Full control" : "Full control: " + target;
        }

        // An extended right or a validated write names the right itself.
        if (target is not null && mask == 0x100)
        {
            return target;
        }

        if (target is not null && mask == 0x8)
        {
            return "Validated write: " + target;
        }

        var names = new List<string>();
        var rest = mask;
        if ((rest & ReadRights) == ReadRights && target is null)
        {
            names.Add("Read");
            rest &= ~ReadRights;
        }

        if ((rest & WriteRights) == WriteRights && target is null)
        {
            names.Add("Write");
            rest &= ~(WriteRights & ~0x20000);
        }

        foreach (var (bit, name) in DsRights)
        {
            if ((rest & bit) != 0)
            {
                names.Add(name);
            }
        }

        var text = names.Count == 0 ? "No rights (0x" + mask.ToString("x", CultureInfo.InvariantCulture) + ")" : string.Join(", ", names);
        return target is null ? text : text + ": " + target;
    }

    private static string AppliesTo(byte flags, Guid? inheritedType, Func<Guid, string?> guidName)
    {
        var className = inheritedType is { } guid ? guidName(guid) ?? guid.ToString("D") : null;
        if ((flags & (ContainerInherit | ObjectInherit)) == 0)
        {
            return "This object only";
        }

        var scope = (flags & NoPropagate) != 0 ? "child" : "descendant";
        if ((flags & InheritOnly) != 0)
        {
            return className is null ? $"All {scope} objects" : $"{Capital(scope)} {className} objects";
        }

        return className is null ? $"This object and all {scope} objects" : $"This object and {scope} {className} objects";
    }

    private static string Capital(string text) => char.ToUpperInvariant(text[0]) + text.Substring(1);
}
