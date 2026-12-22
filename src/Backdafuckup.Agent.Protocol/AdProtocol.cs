using System;
using System.Collections.Generic;

namespace Backdafuckup.Agent.Protocol;

/// <summary>What an Active Directory job does (<see cref="AdJobRequest.Kind"/>).</summary>
public static class AdJobKinds
{
    /// <summary>Creates the work folder for a backup's directory (ACL: SYSTEM and Administrators) and checks its free space.</summary>
    public const string Prepare = "prepare";

    /// <summary>Recovers the transferred ntds.dit in the work folder and serves it read-only with dsamain on a free port.</summary>
    public const string Mount = "mount";

    /// <summary>Stops dsamain and deletes the work folder (it holds every password hash of the domain).</summary>
    public const string Unmount = "unmount";

    /// <summary>The containers and OUs one level below <see cref="AdJobRequest.BaseDn"/>, with their state.</summary>
    public const string Tree = "tree";

    /// <summary>Objects of the backup that match the search, one page, with their state in the live directory.</summary>
    public const string Search = "search";

    /// <summary>One object: all attributes in the backup and live, their differences, and the memberships.</summary>
    public const string Object = "object";

    /// <summary>What a restore of <see cref="AdJobRequest.Objects"/> would write, step by step; writes nothing.</summary>
    public const string Plan = "plan";

    /// <summary>Restores <see cref="AdJobRequest.Objects"/> into the live directory (reanimate, re-create, write attributes).</summary>
    public const string Restore = "restore";

    /// <summary>
    /// Creates an empty staging folder <c>Policies\{GPO}.bdfu-new</c> in this DC's SYSVOL for each of
    /// <see cref="AdJobRequest.Gpos"/>; the server copies the backup's GPT into it, the restore swaps it in.
    /// </summary>
    public const string GpoPrepare = "gpo-prepare";

    /// <summary>The DNS zones of the backup (in every naming context that holds them), with their live state.</summary>
    public const string DnsZones = "dns-zones";

    /// <summary>One DNS zone (<see cref="AdJobRequest.ObjectGuid"/>): its settings in the backup and live.</summary>
    public const string DnsZone = "dns-zone";

    /// <summary>One page of a DNS zone's names (<see cref="AdJobRequest.ObjectGuid"/>), each with its records in the backup and live.</summary>
    public const string DnsNames = "dns-names";

    /// <summary>The group policies of the backup with their links (domain, OUs, sites) and WMI filters, and every WMI filter.</summary>
    public const string Gpos = "gpos";

    /// <summary>Sites, subnets, site links, site link bridges and transports of the configuration partition, with their live state.</summary>
    public const string Sites = "sites";

    /// <summary>Whether <see cref="AdJobRequest.Objects"/> can be restored authoritatively, and what that means. Changes nothing.</summary>
    public const string AuthoritativeCheck = "authoritative-check";

    /// <summary>
    /// Authoritative restore: AD DS stops, the backup's database (transferred into the work folder
    /// <see cref="AdJobRequest.StagedId"/>) takes the place of the DC's own, ntdsutil marks the objects as authoritative.
    /// </summary>
    public const string Authoritative = "authoritative";
}

/// <summary>A group policy to restore: its container (GPC) by objectGUID in the backup, its files (GPT) from the backup's SYSVOL.</summary>
public sealed class AdGpoChoice
{
    /// <summary>The objectGUID of the groupPolicyContainer in the backup.</summary>
    public Guid Guid { get; set; }

    /// <summary>The links (gPLink of the domain, the OUs and the sites) that the backup had and the live directory lacks are added back.</summary>
    public bool Links { get; set; } = true;

    /// <summary>The policy's WMI filter is brought back (reanimated, re-created with its id, or written back) if it is not as in the backup.</summary>
    public bool WmiFilter { get; set; } = true;
}

/// <summary>Gpos: the group policies of the backup and the WMI filters.</summary>
public sealed class AdGpoList
{
    public List<AdGpoView> Policies { get; set; } = new List<AdGpoView>();

    /// <summary>Every WMI filter of the backup (<c>CN=SOM,CN=WMIPolicy,CN=System</c>), used by a policy or not.</summary>
    public List<AdWmiFilter> WmiFilters { get; set; } = new List<AdWmiFilter>();
}

/// <summary>A group policy of the backup with its links and WMI filter.</summary>
public sealed class AdGpoView
{
    public AdEntry Policy { get; set; } = new AdEntry();

    /// <summary>Where the backup linked it: the domain, OUs and sites.</summary>
    public List<AdGpoLink> Links { get; set; } = new List<AdGpoLink>();

    /// <summary>The objectGUID of its WMI filter in the backup (one of <see cref="AdGpoList.WmiFilters"/>); null: none.</summary>
    public Guid? WmiFilter { get; set; }

    /// <summary>The filter id it names (<c>gPCWQLFilter</c>) when the backup has no such filter.</summary>
    public string? MissingWmiFilter { get; set; }
}

/// <summary>A link of a group policy in the backup (a segment of a container's gPLink).</summary>
public sealed class AdGpoLink
{
    /// <summary>The domain, OU or site in the backup.</summary>
    public string Dn { get; set; } = string.Empty;

    /// <summary>Its DN in the live directory; null if gone.</summary>
    public string? LiveDn { get; set; }

    /// <summary>A site in the configuration partition (linking there needs rights on the site, e.g. Enterprise Admins).</summary>
    public bool Site { get; set; }

    /// <summary>The link is disabled (gPLink option 1).</summary>
    public bool Disabled { get; set; }

    /// <summary>The link is enforced (gPLink option 2).</summary>
    public bool Enforced { get; set; }

    /// <summary>The live container has the link too.</summary>
    public bool Linked { get; set; }

    /// <summary>The container's state (<see cref="AdObjectStates"/>): only a live one can be linked again.</summary>
    public string ContainerState { get; set; } = AdObjectStates.Unchanged;
}

/// <summary>A WMI filter of the backup (msWMI-Som) next to its live state.</summary>
public sealed class AdWmiFilter
{
    public Guid Guid { get; set; }

    public string Dn { get; set; } = string.Empty;

    public string? LiveDn { get; set; }

    /// <summary>msWMI-ID, e.g. <c>{42AA770B-…}</c>: what a policy's gPCWQLFilter names.</summary>
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>Its queries, each <c>namespace: query</c>.</summary>
    public List<string> Queries { get; set; } = new List<string>();

    /// <summary>One of <see cref="AdObjectStates"/>.</summary>
    public string State { get; set; } = AdObjectStates.Unchanged;

    /// <summary>The live filter's queries when they differ from the backup's.</summary>
    public List<string>? LiveQueries { get; set; }

    /// <summary>The display names of the backup's policies that use it.</summary>
    public List<string> UsedBy { get; set; } = new List<string>();
}

/// <summary>Where the server copies a GPO's files to.</summary>
public sealed class AdGpoStaging
{
    public Guid Guid { get; set; }

    /// <summary>The GPO's name in SYSVOL and AD, e.g. <c>{31B2F340-016D-11D2-945F-00C04FB984F9}</c>.</summary>
    public string Name { get; set; } = string.Empty;

    public string? DisplayName { get; set; }

    /// <summary>The empty staging folder on the DC.</summary>
    public string Folder { get; set; } = string.Empty;
}

/// <summary>What a restore does with an object (<see cref="AdRestoreItem.Action"/>).</summary>
public static class AdRestoreActions
{
    /// <summary>Brings a deleted or recycled object back from Deleted Objects (same objectGUID and SID).</summary>
    public const string Reanimate = "reanimate";

    /// <summary>Creates the object anew from the backup (new objectGUID and SID).</summary>
    public const string Recreate = "recreate";

    /// <summary>Writes attributes of a live object back (and moves or renames it, if chosen).</summary>
    public const string Modify = "modify";

    /// <summary>A group policy: its files (GPT) swapped in, its container (GPC) restored, versions raised, links added.</summary>
    public const string Gpo = "gpo";

    /// <summary>Nothing to restore.</summary>
    public const string None = "none";
}

/// <summary>The outcome of an object in a restore (<see cref="AdRestoreItem.Outcome"/>).</summary>
public static class AdRestoreOutcomes
{
    public const string Planned = "planned";

    public const string Done = "done";

    public const string Skipped = "skipped";

    public const string Failed = "failed";
}

/// <summary>An object chosen for a restore.</summary>
public sealed class AdRestoreObject
{
    public Guid Guid { get; set; }

    /// <summary>The attributes to write back; null: every restorable attribute that differs from the backup.</summary>
    public List<string>? Attributes { get; set; }

    /// <summary>A live object that was moved or renamed goes back into the backup's container and name.</summary>
    public bool MoveBack { get; set; }

    /// <summary>The object is added back to the groups it was a direct member of in the backup.</summary>
    public bool Memberships { get; set; } = true;

    /// <summary>Permission entries, owner and protection to restore; null: the permissions stay as they are live.</summary>
    public AdPermissionChoice? Permissions { get; set; }
}

/// <summary>What a restore writes of an object's security descriptor, entry by entry (keys of <see cref="AdAce.Key"/>).</summary>
public sealed class AdPermissionChoice
{
    /// <summary>Explicit permission entries of the backup to add.</summary>
    public List<string> Add { get; set; } = new List<string>();

    /// <summary>Explicit permission entries of the live object to remove.</summary>
    public List<string> Remove { get; set; } = new List<string>();

    /// <summary>Explicit audit entries of the backup to add (needs "Manage auditing and security log").</summary>
    public List<string> AuditAdd { get; set; } = new List<string>();

    /// <summary>Explicit audit entries of the live object to remove.</summary>
    public List<string> AuditRemove { get; set; } = new List<string>();

    /// <summary>The owner as in the backup.</summary>
    public bool Owner { get; set; }

    /// <summary>Inheritance from the parent on or off as in the backup.</summary>
    public bool Protection { get; set; }

    /// <summary>The explicit permission entries, the owner and the protection become the backup's (for an object that comes back).</summary>
    public bool All { get; set; }
}

/// <summary>An object's permissions in the backup next to the live ones.</summary>
public sealed class AdPermissions
{
    public string? OwnerBackup { get; set; }

    public string? OwnerLive { get; set; }

    public bool OwnerChanged { get; set; }

    /// <summary>Inheritance from the parent is off (the DACL is protected) in the backup.</summary>
    public bool ProtectedBackup { get; set; }

    public bool ProtectedLive { get; set; }

    /// <summary>The permission entries (DACL): explicit ones compared entry by entry, inherited ones for information.</summary>
    public List<AdAce> Entries { get; set; } = new List<AdAce>();

    /// <summary>The audit entries (SACL).</summary>
    public List<AdAce> Audit { get; set; } = new List<AdAce>();

    /// <summary>The audit entries could not be read: the account lacks "Manage auditing and security log".</summary>
    public bool AuditUnreadable { get; set; }

    /// <summary>Explicit entries, owner, protection or explicit audit entries differ.</summary>
    public bool Changed { get; set; }

    /// <summary>A note, e.g. that AdminSDHolder rewrites the permissions of this object.</summary>
    public string? Note { get; set; }
}

/// <summary>One access control entry, as text.</summary>
public sealed class AdAce
{
    /// <summary>Identifies the entry (its bytes without the inherited flag), for <see cref="AdPermissionChoice"/>.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary><c>both</c>, <c>backup</c> or <c>live</c> (<see cref="AdDnsRecordPlaces"/>).</summary>
    public string Where { get; set; } = AdDnsRecordPlaces.Both;

    /// <summary>Inherited from a parent (not restored here: it follows the parent's permissions).</summary>
    public bool Inherited { get; set; }

    /// <summary>The account or group, e.g. <c>LabGroupA</c>, or the SID when it is unknown.</summary>
    public string Trustee { get; set; } = string.Empty;

    public string Sid { get; set; } = string.Empty;

    /// <summary><c>allow</c>, <c>deny</c>, <c>audit success</c>, <c>audit failure</c>, <c>audit success and failure</c>.</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>E.g. <c>Full control</c>, <c>Read, Write</c>, <c>Reset Password</c>, <c>Write property: description</c>.</summary>
    public string Rights { get; set; } = string.Empty;

    /// <summary>E.g. <c>This object only</c>, <c>This object and all descendant objects</c>, <c>Descendant user objects</c>.</summary>
    public string AppliesTo { get; set; } = string.Empty;
}

/// <summary>An object of a restore: what was planned or done, step by step.</summary>
public sealed class AdRestoreItem
{
    public Guid Guid { get; set; }

    /// <summary>Its DN in the backup.</summary>
    public string Dn { get; set; } = string.Empty;

    public string ObjectClass { get; set; } = string.Empty;

    /// <summary>Its state before the restore (<see cref="AdObjectStates"/>).</summary>
    public string State { get; set; } = string.Empty;

    /// <summary>One of <see cref="AdRestoreActions"/>.</summary>
    public string Action { get; set; } = AdRestoreActions.None;

    /// <summary>One of <see cref="AdRestoreOutcomes"/>.</summary>
    public string Outcome { get; set; } = AdRestoreOutcomes.Planned;

    /// <summary>Why it was skipped or failed (with the DC, the DN and the LDAP result).</summary>
    public string? Reason { get; set; }

    /// <summary>Its DN in the live directory after the restore.</summary>
    public string? LiveDn { get; set; }

    /// <summary>A re-created object's new objectGUID.</summary>
    public Guid? NewGuid { get; set; }

    public List<AdRestoreStep> Steps { get; set; } = new List<AdRestoreStep>();

    public List<string> Warnings { get; set; } = new List<string>();
}

/// <summary>One write of a restore.</summary>
public sealed class AdRestoreStep
{
    /// <summary><c>reanimate</c>, <c>add</c>, <c>modify</c>, <c>move</c>, <c>member</c>, <c>password</c>, <c>account</c>.</summary>
    public string Operation { get; set; } = string.Empty;

    /// <summary>The DN the operation writes.</summary>
    public string Target { get; set; } = string.Empty;

    /// <summary>What it writes, e.g. <c>description: "Marketing" → "Sales"</c> (never a password).</summary>
    public string Text { get; set; } = string.Empty;

    public bool Done { get; set; }
}

/// <summary>An object of the backup compared with the live directory (matched by objectGUID).</summary>
public static class AdObjectStates
{
    /// <summary>Live, and not changed since the backup (its whenChanged is the same).</summary>
    public const string Unchanged = "unchanged";

    /// <summary>Live, and changed since the backup.</summary>
    public const string Changed = "changed";

    /// <summary>
    /// In Deleted Objects: with the Recycle Bin with all its attributes and links; without it a tombstone that kept only
    /// some attributes.
    /// </summary>
    public const string Deleted = "deleted";

    /// <summary>Recycled (Recycle Bin): a tombstone after the deleted-object lifetime; it can still be reanimated.</summary>
    public const string Recycled = "recycled";

    /// <summary>Not in the live directory at all (removed after the tombstone lifetime): only a re-creation brings it back.</summary>
    public const string Gone = "gone";
}

/// <summary>A Windows account for an Active Directory job. Sent only inside a job request, never stored by the agent.</summary>
public sealed class AdAccount
{
    /// <summary><c>DOMAIN\user</c> or <c>user@domain</c>.</summary>
    public string UserName { get; set; } = string.Empty;

    public string Password { get; set; } = string.Empty;
}

/// <summary>What an Active Directory job asks of the agent (<c>GET api/agent/ad-jobs/{id}</c>).</summary>
public sealed class AdJobRequest
{
    public Guid JobId { get; set; }

    /// <summary>One of <see cref="AdJobKinds"/>.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>The explore session; names the work folder (<c>%ProgramData%\backdafuckup\ad\{MountId}</c>) and the dsamain instance.</summary>
    public Guid MountId { get; set; }

    /// <summary>The account for LDAP to the backup (dsamain) and to the live directory. Not needed by prepare and unmount.</summary>
    public AdAccount? Account { get; set; }

    /// <summary>Prepare: the size of the files that will be transferred (ntds.dit and logs).</summary>
    public long RequiredBytes { get; set; }

    /// <summary>Mount: the agent unmounts by itself when no job used the mount for this long (the server's idle timeout plus a margin).</summary>
    public int IdleMinutes { get; set; } = 75;

    /// <summary>Tree and search: where to look; null: the domain.</summary>
    public string? BaseDn { get; set; }

    /// <summary>Search: part of the name, sAMAccountName, display name or UPN; null or empty: everything.</summary>
    public string? Text { get; set; }

    /// <summary>Search: <c>user</c>, <c>group</c>, <c>computer</c>, <c>contact</c>, <c>organizationalUnit</c>, <c>groupPolicyContainer</c>; empty: all.</summary>
    public List<string> Classes { get; set; } = new List<string>();

    /// <summary>Search: only objects in these <see cref="AdObjectStates"/>; empty: all.</summary>
    public List<string> States { get; set; } = new List<string>();

    /// <summary>Search: the whole subtree below <see cref="BaseDn"/> (default) or one level.</summary>
    public bool Subtree { get; set; } = true;

    public int PageSize { get; set; } = 200;

    /// <summary>Search: the paging cookie of the previous page (base64); null: the first page.</summary>
    public string? Cookie { get; set; }

    /// <summary>Object: the objectGUID.</summary>
    public Guid ObjectGuid { get; set; }

    /// <summary>Plan and restore: the objects, restored parents first.</summary>
    public List<AdRestoreObject> Objects { get; set; } = new List<AdRestoreObject>();

    /// <summary>Plan and restore: objects that are gone are created anew (new objectGUID and SID).</summary>
    public bool Recreate { get; set; }

    /// <summary>
    /// Plan and restore: where objects go whose container is not in the live directory (and not restored with them);
    /// null: they are skipped.
    /// </summary>
    public string? TargetParentDn { get; set; }

    /// <summary>
    /// Restore: the password for user accounts that come back without one (tombstone or re-created). Null: they stay
    /// disabled and must change the password at the next logon. Never logged or stored.
    /// </summary>
    public string? NewPassword { get; set; }

    /// <summary>Plan: a password will be entered for accounts without one (the preview shows those steps without it).</summary>
    public bool PasswordEntered { get; set; }

    /// <summary>Gpo-prepare, plan and restore: the group policies.</summary>
    public List<AdGpoChoice> Gpos { get; set; } = new List<AdGpoChoice>();

    /// <summary>Plan and restore: DNS zones, their settings and names.</summary>
    public List<AdDnsChoice> Dns { get; set; } = new List<AdDnsChoice>();

    /// <summary>Objects of the configuration partition's sites to restore (sites, subnets, site links, bridges, transports).</summary>
    public List<AdRestoreObject> Sites { get; set; } = new List<AdRestoreObject>();

    /// <summary>Where <see cref="ObjectGuid"/> is: null the domain, <see cref="AdRoots.Configuration"/> the configuration partition.</summary>
    public string? Root { get; set; }

    /// <summary>Authoritative: when the restore point was made.</summary>
    public DateTime? BackupUtc { get; set; }

    /// <summary>Authoritative: the work folder (a prepare job's <see cref="MountId"/>) with the fresh copy of the database.</summary>
    public Guid StagedId { get; set; }
}

public static class AdRoots
{
    public const string Configuration = "config";
}

/// <summary>The outcome of an Active Directory job (<c>POST api/agent/ad-jobs/{id}/result</c>).</summary>
public sealed class AdJobResult
{
    public Guid JobId { get; set; }

    public bool Success { get; set; }

    /// <summary>What failed, naming the DC (host, port), the DN and the LDAP result where it applies.</summary>
    public string? Error { get; set; }

    /// <summary>Lines for the session log (never a password).</summary>
    public List<string> Log { get; set; } = new List<string>();

    /// <summary>The session is not mounted on this DC (unmounted after its idle time, or the agent restarted).</summary>
    public bool NotMounted { get; set; }

    public AdPrepareInfo? Prepare { get; set; }

    public AdMountInfo? Mount { get; set; }

    /// <summary>Tree and search: the entries of this page.</summary>
    public List<AdEntry> Entries { get; set; } = new List<AdEntry>();

    /// <summary>Search: the cookie for the next page; null: this was the last page.</summary>
    public string? Cookie { get; set; }

    /// <summary>Search: how many objects of the backup this page looked at (the state filter may have dropped some).</summary>
    public int Scanned { get; set; }

    public AdObjectView? Object { get; set; }

    /// <summary>Plan and restore: the objects with their steps and outcomes.</summary>
    public List<AdRestoreItem> Restore { get; set; } = new List<AdRestoreItem>();

    /// <summary>Gpo-prepare: the staging folders.</summary>
    public List<AdGpoStaging> GpoStaging { get; set; } = new List<AdGpoStaging>();

    /// <summary>Dns-zones: the zones of the backup.</summary>
    public List<AdDnsZone> DnsZones { get; set; } = new List<AdDnsZone>();

    /// <summary>Dns-zone: the zone and its settings.</summary>
    public AdDnsZoneView? DnsZone { get; set; }

    /// <summary>Dns-names: the names of this page (with <see cref="Cookie"/> and <see cref="Scanned"/>).</summary>
    public List<AdDnsName> DnsNames { get; set; } = new List<AdDnsName>();

    /// <summary>Gpos: the policies with their links and WMI filters.</summary>
    public AdGpoList? GpoList { get; set; }

    public List<AdSiteObject> SiteObjects { get; set; } = new List<AdSiteObject>();

    /// <summary>Authoritative-check and authoritative: the conditions, what comes back and what happened.</summary>
    public AdAuthoritativeReport? Authoritative { get; set; }
}

/// <summary>Kinds of <see cref="AdSiteObject"/>.</summary>
public static class AdSiteKinds
{
    public const string Site = "site";
    public const string Subnet = "subnet";
    public const string SiteLink = "siteLink";
    public const string Bridge = "siteLinkBridge";
    public const string Transport = "transport";
}

/// <summary>An object below CN=Sites of the backup's configuration partition (servers and their settings are not listed).</summary>
public sealed class AdSiteObject
{
    public AdEntry Entry { get; set; } = new AdEntry();

    /// <summary><see cref="AdSiteKinds"/>.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>IP or SMTP, for site links, bridges and transports.</summary>
    public string? Transport { get; set; }

    /// <summary>In the backup: the site of a subnet, the sites of a site link, the site links of a bridge.</summary>
    public List<string> Refs { get; set; } = new List<string>();

    /// <summary>The same live, if the object is there.</summary>
    public List<string> RefsLive { get; set; } = new List<string>();

    public int? Cost { get; set; }

    /// <summary>Replication interval in minutes.</summary>
    public int? Interval { get; set; }

    public string? Location { get; set; }

    /// <summary>Transports: "Bridge all site links" (options bit 2 not set).</summary>
    public bool? BridgeAll { get; set; }

    /// <summary>Sites: domain controllers the backup had in the site that are not there live (they register themselves).</summary>
    public List<string> ServersMissing { get; set; } = new List<string>();

    /// <summary>Attributes that differ from the live object.</summary>
    public List<string> Differs { get; set; } = new List<string>();
}

public sealed class AdPrepareInfo
{
    /// <summary>The work folder, empty, with its ACL set.</summary>
    public string Folder { get; set; } = string.Empty;

    public long FreeBytes { get; set; }
}

/// <summary>The backup's directory, served by dsamain.</summary>
public sealed class AdMountInfo
{
    public int Port { get; set; }

    public int ProcessId { get; set; }

    /// <summary>The DC this agent runs on (for log lines and the confirmation).</summary>
    public string LiveHost { get; set; } = string.Empty;

    /// <summary>The domain's DN in the backup and live.</summary>
    public string? BackupDomainDn { get; set; }

    public string? LiveDomainDn { get; set; }

    /// <summary>The live directory: Recycle Bin enabled, tombstone and deleted-object lifetimes (days).</summary>
    public bool RecycleBin { get; set; }

    public int? TombstoneLifetimeDays { get; set; }

    public int? DeletedObjectLifetimeDays { get; set; }

    /// <summary>What the ESE recovery of the copied database reported.</summary>
    public string? Recovery { get; set; }
}

/// <summary>An object in a tree or search result.</summary>
public sealed class AdEntry
{
    public Guid Guid { get; set; }

    /// <summary>Its DN in the backup.</summary>
    public string Dn { get; set; } = string.Empty;

    /// <summary>Its DN in the live directory (in Deleted Objects for deleted objects); null if gone.</summary>
    public string? LiveDn { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>The most specific object class, e.g. <c>user</c>, <c>group</c>, <c>organizationalUnit</c>.</summary>
    public string ObjectClass { get; set; } = string.Empty;

    /// <summary>One of <see cref="AdObjectStates"/>.</summary>
    public string State { get; set; } = AdObjectStates.Unchanged;

    public string? SamAccountName { get; set; }

    /// <summary>displayName in the backup (e.g. a group policy's name).</summary>
    public string? DisplayName { get; set; }

    public string? Description { get; set; }

    /// <summary>Can hold other objects (OU, container, domain).</summary>
    public bool Container { get; set; }

    /// <summary>whenChanged in the backup and live (generalized time, UTC).</summary>
    public string? ChangedInBackup { get; set; }

    public string? ChangedLive { get; set; }

    /// <summary>The explicit permissions, owner or protection differ; null: not compared (only with the search filter <see cref="AdSearchFilters.Permissions"/>).</summary>
    public bool? PermissionsChanged { get; set; }
}

/// <summary>Search filters besides the <see cref="AdObjectStates"/>.</summary>
public static class AdSearchFilters
{
    /// <summary>Objects whose explicit permissions, owner or protection differ from the backup.</summary>
    public const string Permissions = "permissions";
}

/// <summary>One object of the backup next to its live state.</summary>
public sealed class AdObjectView
{
    public Guid Guid { get; set; }

    public string Dn { get; set; } = string.Empty;

    public string? LiveDn { get; set; }

    public string ObjectClass { get; set; } = string.Empty;

    /// <summary>One of <see cref="AdObjectStates"/>.</summary>
    public string State { get; set; } = AdObjectStates.Unchanged;

    /// <summary>objectSid in string form (S-1-5-21-…), if the object has one.</summary>
    public string? Sid { get; set; }

    /// <summary>The DN of the parent in the backup, and whether it exists live (by its objectGUID; a restore needs it).</summary>
    public string? ParentDn { get; set; }

    public string? LiveParentDn { get; set; }

    /// <summary>The attributes of both sides, ordered by name.</summary>
    public List<AdAttribute> Attributes { get; set; } = new List<AdAttribute>();

    /// <summary>The groups the object is a direct member of (back link <c>memberOf</c>, same domain).</summary>
    public List<AdValue> MemberOfBackup { get; set; } = new List<AdValue>();

    public List<AdValue> MemberOfLive { get; set; } = new List<AdValue>();

    /// <summary>Its permissions (security descriptor) in the backup and live; null if they could not be read.</summary>
    public AdPermissions? Permissions { get; set; }
}

/// <summary>An attribute of an object in the backup and live.</summary>
public sealed class AdAttribute
{
    public string Name { get; set; } = string.Empty;

    /// <summary><c>string</c>, <c>dn</c>, <c>int</c>, <c>bool</c>, <c>time</c>, <c>guid</c>, <c>sid</c>, <c>binary</c>.</summary>
    public string Syntax { get; set; } = "string";

    public List<AdValue> Backup { get; set; } = new List<AdValue>();

    public List<AdValue> Live { get; set; } = new List<AdValue>();

    /// <summary>The values differ (DN values by the GUID of the object they point to).</summary>
    public bool Changed { get; set; }

    /// <summary>A restore can write it back (not system-only, constructed, a back link, a secret or an identity).</summary>
    public bool Restorable { get; set; }

    /// <summary>Why it cannot be restored, or how (e.g. "back link: restored through the group's member").</summary>
    public string? Note { get; set; }

    /// <summary>A linked attribute (its values point to other objects).</summary>
    public bool Linked { get; set; }
}

/// <summary>One value as text; DN values also carry the objectGUID of the object they point to.</summary>
public sealed class AdValue
{
    public string Text { get; set; } = string.Empty;

    public Guid? Guid { get; set; }
}

/// <summary>Where a DNS zone is kept (<see cref="AdDnsZone.Partition"/>).</summary>
public static class AdDnsPartitions
{
    /// <summary>DomainDnsZones: every DNS server of the domain.</summary>
    public const string Domain = "domain";

    /// <summary>ForestDnsZones: every DNS server of the forest.</summary>
    public const string Forest = "forest";

    /// <summary><c>CN=MicrosoftDNS,CN=System</c> of the domain: every DC of the domain (Windows 2000 compatible).</summary>
    public const string Legacy = "legacy";

    /// <summary>Another application partition.</summary>
    public const string Custom = "custom";
}

/// <summary>A DNS zone of the backup and its live state.</summary>
public sealed class AdDnsZone
{
    /// <summary>The objectGUID of the dnsZone in the backup.</summary>
    public Guid Guid { get; set; }

    /// <summary>The zone's name, e.g. <c>corp.example</c>.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Its DN in the backup.</summary>
    public string Dn { get; set; } = string.Empty;

    /// <summary>Its naming context, e.g. <c>DC=DomainDnsZones,DC=corp,DC=example</c>.</summary>
    public string NamingContext { get; set; } = string.Empty;

    /// <summary>One of <see cref="AdDnsPartitions"/>.</summary>
    public string Partition { get; set; } = AdDnsPartitions.Domain;

    /// <summary>The root hints (<c>RootDNSServers</c>), not a zone of names.</summary>
    public bool RootHints { get; set; }

    /// <summary>
    /// One of <see cref="AdObjectStates"/>: changed means other settings; deleted also when the DNS server renamed it to
    /// <c>..Deleted-…</c>. The names are compared one by one (<see cref="AdJobKinds.DnsNames"/>).
    /// </summary>
    public string State { get; set; } = AdObjectStates.Unchanged;

    /// <summary>Its DN in the live directory (in Deleted Objects when deleted); null if gone or unavailable.</summary>
    public string? LiveDn { get; set; }

    /// <summary>Why the live state is unknown (this DC does not hold the naming context); the state is then gone.</summary>
    public string? Unavailable { get; set; }

    /// <summary>A live zone of the same name in another naming context, when this one is deleted or gone.</summary>
    public string? LiveElsewhere { get; set; }
}

/// <summary>A setting of a DNS zone (a dnsProperty value), in the backup and live.</summary>
public sealed class AdDnsSetting
{
    /// <summary>The property id ([MS-DNSP] 2.3.2.1), e.g. 2 for dynamic updates.</summary>
    public uint Id { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>The value as text; null: not set on that side.</summary>
    public string? Backup { get; set; }

    public string? Live { get; set; }

    public bool Changed { get; set; }
}

public sealed class AdDnsZoneView
{
    public AdDnsZone Zone { get; set; } = new AdDnsZone();

    public List<AdDnsSetting> Settings { get; set; } = new List<AdDnsSetting>();
}

/// <summary>Where a DNS record is (<see cref="AdDnsRecord.Where"/>).</summary>
public static class AdDnsRecordPlaces
{
    /// <summary>In the backup and live (perhaps with another TTL, or static instead of dynamic: <see cref="AdDnsRecord.Changed"/>).</summary>
    public const string Both = "both";

    /// <summary>Only in the backup: deleted since.</summary>
    public const string Backup = "backup";

    /// <summary>Only live: added since.</summary>
    public const string Live = "live";
}

/// <summary>A DNS record of a name, in the backup and/or live.</summary>
public sealed class AdDnsRecord
{
    /// <summary>Identifies the record within its name: its type and data (not TTL or timestamp).</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>The record type, e.g. <c>A</c>, <c>SRV</c>, or <c>TYPE65</c>.</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>The data as text, e.g. <c>192.0.2.10</c> or <c>0 100 389 dc1.corp.example</c>.</summary>
    public string Data { get; set; } = string.Empty;

    /// <summary>One of <see cref="AdDnsRecordPlaces"/>.</summary>
    public string Where { get; set; } = AdDnsRecordPlaces.Both;

    /// <summary>In the backup (null if only live).</summary>
    public uint? BackupTtl { get; set; }

    /// <summary>Static (no timestamp) in the backup; null if only live.</summary>
    public bool? BackupStatic { get; set; }

    /// <summary>The timestamp in the backup (UTC, a dynamic record's last registration).</summary>
    public DateTime? BackupTimestamp { get; set; }

    public uint? LiveTtl { get; set; }

    public bool? LiveStatic { get; set; }

    public DateTime? LiveTimestamp { get; set; }

    /// <summary>In both, with another TTL or static instead of dynamic (or the other way round).</summary>
    public bool Changed { get; set; }
}

/// <summary>A name of a DNS zone in the backup, next to its live state.</summary>
public sealed class AdDnsName
{
    /// <summary>The name relative to the zone; <c>@</c> is the zone itself.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The objectGUID of the dnsNode in the backup.</summary>
    public Guid Guid { get; set; }

    /// <summary>
    /// One of <see cref="AdObjectStates"/>: unchanged (same records), changed (other records), deleted (the DNS server
    /// tombstoned it, or it is in Deleted Objects), recycled, gone.
    /// </summary>
    public string State { get; set; } = AdObjectStates.Unchanged;

    /// <summary>Live, the DNS server deleted its last record (<c>dNSTombstoned</c>), so it answers nothing for it.</summary>
    public bool Tombstoned { get; set; }

    public string? LiveDn { get; set; }

    /// <summary>The records of both sides: those of the backup first, in its order, then the live-only ones.</summary>
    public List<AdDnsRecord> Records { get; set; } = new List<AdDnsRecord>();
}

/// <summary>A DNS zone to restore, or some of its settings and names.</summary>
public sealed class AdDnsChoice
{
    /// <summary>The objectGUID of the dnsZone in the backup.</summary>
    public Guid Zone { get; set; }

    /// <summary>A deleted or gone zone comes back with all its names and settings (the other choices are then ignored).</summary>
    public bool Restore { get; set; }

    /// <summary>The settings (dnsProperty ids) to write back as in the backup.</summary>
    public List<uint> Settings { get; set; } = new List<uint>();

    public List<AdDnsNameChoice> Names { get; set; } = new List<AdDnsNameChoice>();
}

/// <summary>A name of a zone: the backup's records to write and the live records to remove.</summary>
public sealed class AdDnsNameChoice
{
    public string Name { get; set; } = string.Empty;

    /// <summary><see cref="AdDnsRecord.Key"/>s of the backup's records to write (a live one with the same key is replaced).</summary>
    public List<string> Add { get; set; } = new List<string>();

    /// <summary><see cref="AdDnsRecord.Key"/>s of live-only records to remove.</summary>
    public List<string> Remove { get; set; } = new List<string>();
}
