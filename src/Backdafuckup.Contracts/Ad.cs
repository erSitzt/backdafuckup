namespace Backdafuckup.Contracts;

/// <summary>A domain controller that can open a restore point's directory (its agent runs dsamain).</summary>
/// <param name="Usable">Online, with the capability, and of the restore point's domain.</param>
/// <param name="Reason">Why it cannot be used.</param>
/// <param name="BackupSource">The DC the restore point is from: it can always open its own backup, also on a VM with a VM generation id.</param>
public sealed record AdTargetDto(Guid AgentId, string HostName, string? Address, string? Domain, bool Online, bool Usable, string? Reason, bool BackupSource = false);

/// <summary>Opens a restore point's directory on a live DC of the same domain, as a Windows account of the domain.</summary>
public sealed record OpenAdExploreDto(Guid RestorePointId, Guid AgentId, Guid CredentialId);

/// <summary>States of an AD explore session.</summary>
public static class AdExploreStates
{
    /// <summary>The backup's directory is being copied to the DC and mounted (see <see cref="AdExploreDto.Step"/>).</summary>
    public const string Opening = "Opening";

    public const string Ready = "Ready";

    public const string Failed = "Failed";

    public const string Closed = "Closed";
}

public sealed record AdExploreDto(
    Guid Id,
    Guid SessionId,
    Guid RestorePointId,
    string VmName,
    DateTimeOffset RestorePointCreatedUtc,
    string? Domain,
    string TargetHost,
    string Account,
    string State,
    string? Step,
    long TransferredBytes,
    long TotalBytes,
    string? Error,
    AdMountDto? Mount,
    DateTimeOffset OpenedUtc,
    int IdleMinutes);

/// <summary>The mounted backup and the live directory's settings.</summary>
public sealed record AdMountDto(string? DomainDn, string LiveHost, bool RecycleBin, int? TombstoneLifetimeDays, int? DeletedObjectLifetimeDays, string? Recovery);

/// <summary>States of an object of the backup in the live directory: unchanged, changed, deleted, recycled, gone.</summary>
public sealed record AdEntryDto(
    Guid Guid,
    string Dn,
    string? LiveDn,
    string Name,
    string ObjectClass,
    string State,
    string? SamAccountName,
    string? DisplayName,
    string? Description,
    bool Container,
    string? ChangedInBackup,
    string? ChangedLive,
    bool? PermissionsChanged = null);

/// <param name="Classes">user, group, computer, contact, organizationalUnit, groupPolicyContainer; empty: all.</param>
/// <param name="States">Only these states; empty: all. <c>permissions</c>: also objects whose explicit permissions, owner or protection differ.</param>
/// <param name="Cookie">The previous page's cookie; null: the first page.</param>
public sealed record AdSearchDto(string? BaseDn = null, string? Text = null, List<string>? Classes = null, List<string>? States = null, bool Subtree = true, int PageSize = 200, string? Cookie = null);

/// <param name="Cookie">For the next page; null: the last page.</param>
/// <param name="Scanned">Objects of the backup this page looked at (a state filter may have dropped some).</param>
public sealed record AdSearchPageDto(List<AdEntryDto> Entries, string? Cookie, int Scanned);

public sealed record AdValueDto(string Text, Guid? Guid);

public sealed record AdAttributeDto(string Name, string Syntax, List<AdValueDto> Backup, List<AdValueDto> Live, bool Changed, bool Restorable, string? Note, bool Linked);

public sealed record AdObjectDto(
    Guid Guid,
    string Dn,
    string? LiveDn,
    string ObjectClass,
    string State,
    string? Sid,
    string? ParentDn,
    string? LiveParentDn,
    List<AdAttributeDto> Attributes,
    List<AdValueDto> MemberOfBackup,
    List<AdValueDto> MemberOfLive,
    AdPermissionsDto? Permissions = null);

/// <summary>An object's permissions in the backup next to the live ones (explicit entries compared one by one).</summary>
/// <param name="AuditUnreadable">The audit entries could not be read ("Manage auditing and security log" missing).</param>
/// <param name="Note">E.g. that AdminSDHolder rewrites the permissions of this object.</param>
public sealed record AdPermissionsDto(
    string? OwnerBackup,
    string? OwnerLive,
    bool OwnerChanged,
    bool ProtectedBackup,
    bool ProtectedLive,
    List<AdAceDto> Entries,
    List<AdAceDto> Audit,
    bool AuditUnreadable,
    bool Changed,
    string? Note);

/// <param name="Key">Identifies the entry in <see cref="AdPermissionChoiceDto"/>.</param>
/// <param name="Where">both, backup or live.</param>
public sealed record AdAceDto(string Key, string Where, bool Inherited, string Trustee, string Sid, string Type, string Rights, string AppliesTo);

/// <summary>The permission entries (by key), owner and protection a restore writes back; the rest stays as it is live.</summary>
/// <param name="All">Every explicit entry, the owner and the protection as in the backup (a restore of several objects).</param>
public sealed record AdPermissionChoiceDto(
    List<string>? Add = null, List<string>? Remove = null, List<string>? AuditAdd = null, List<string>? AuditRemove = null, bool Owner = false, bool Protection = false,
    bool All = false);

/// <summary>An object to restore: null attributes means every restorable one that differs from the backup.</summary>
/// <param name="Permissions">Permission entries to write back; null: they stay as they are (an object that comes back takes the backup's).</param>
public sealed record AdRestoreObjectDto(Guid Guid, List<string>? Attributes = null, bool MoveBack = false, bool Memberships = true, AdPermissionChoiceDto? Permissions = null);

/// <param name="Recreate">Objects that are gone are created anew (new objectGUID and SID).</param>
/// <param name="TargetParentDn">Where objects go whose container is not in the live directory; null: they are skipped.</param>
/// <param name="NewPassword">For accounts that come back without a password; null: they stay disabled (change at next logon). Never stored.</param>
/// <param name="ConfirmDomain">Restore only: the live domain's DNS name, typed by the user as confirmation.</param>
/// <param name="Gpos">Group policies: their files (GPT) and container (GPC), versions raised, links optional.</param>
/// <param name="PasswordEntered">Preview: a password will be entered (the preview shows those steps without it).</param>
/// <param name="Dns">DNS zones: whole zones, settings, or records of names.</param>
/// <param name="Sites">Sites, subnets, site links, bridges and transports of the configuration partition.</param>
public sealed record AdRestoreRequestDto(
    List<AdRestoreObjectDto> Objects, bool Recreate = false, string? TargetParentDn = null, string? NewPassword = null, string? ConfirmDomain = null,
    List<AdGpoRestoreDto>? Gpos = null, bool PasswordEntered = false, List<AdDnsRestoreDto>? Dns = null, List<AdRestoreObjectDto>? Sites = null);

/// <summary>An object below CN=Sites of the backup's configuration partition, with its state live.</summary>
/// <param name="Kind">site, subnet, siteLink, siteLinkBridge, transport.</param>
/// <param name="Refs">In the backup: the site of a subnet, the sites of a site link, the site links of a bridge.</param>
/// <param name="RefsLive">The same live.</param>
/// <param name="Interval">Replication interval of a site link, in minutes.</param>
/// <param name="BridgeAll">Transports: "Bridge all site links".</param>
/// <param name="ServersMissing">Sites: domain controllers of the backup that are not there live.</param>
/// <param name="Differs">Attributes that differ from the live object.</param>
public sealed record AdSiteObjectDto(
    AdEntryDto Entry, string Kind, string? Transport, List<string> Refs, List<string> RefsLive, int? Cost, int? Interval, string? Location, bool? BridgeAll,
    List<string> ServersMissing, List<string> Differs);

/// <param name="Guid">The objectGUID of the groupPolicyContainer in the backup.</param>
/// <param name="Links">Add back the links (gPLink of the domain, OUs and sites) the backup had.</param>
/// <param name="WmiFilter">Bring back the policy's WMI filter if it is not as in the backup.</param>
public sealed record AdGpoRestoreDto(Guid Guid, bool Links = true, bool WmiFilter = true);

/// <summary>The group policies of a directory backup with their links and WMI filters, and every WMI filter.</summary>
public sealed record AdGpoListDto(List<AdGpoDto> Policies, List<AdWmiFilterDto> WmiFilters);

/// <param name="WmiFilter">The objectGUID of its WMI filter in the backup (one of the list's filters); null: none.</param>
/// <param name="MissingWmiFilter">The filter id it names when the backup has no such filter.</param>
public sealed record AdGpoDto(AdEntryDto Policy, List<AdGpoLinkDto> Links, Guid? WmiFilter, string? MissingWmiFilter);

/// <param name="Dn">The domain, OU or site the backup linked the policy to.</param>
/// <param name="Site">A site in the configuration partition.</param>
/// <param name="Linked">The live container has the link too.</param>
/// <param name="ContainerState">The container's state: only a live one can be linked again.</param>
public sealed record AdGpoLinkDto(string Dn, string? LiveDn, bool Site, bool Disabled, bool Enforced, bool Linked, string ContainerState);

/// <param name="Id">msWMI-ID: what a policy's gPCWQLFilter names.</param>
/// <param name="Queries">Each "namespace: query".</param>
/// <param name="LiveQueries">The live filter's queries when they differ.</param>
/// <param name="UsedBy">The backup's policies that use it.</param>
public sealed record AdWmiFilterDto(
    Guid Guid, string Dn, string? LiveDn, string Id, string Name, string? Description, List<string> Queries, string State, List<string>? LiveQueries, List<string> UsedBy);

public sealed record AdRestoreStepDto(string Operation, string Target, string Text, bool Done);

/// <param name="Action">reanimate, recreate, modify, none.</param>
/// <param name="Outcome">planned, done, skipped, failed.</param>
public sealed record AdRestoreItemDto(
    Guid Guid, string Dn, string ObjectClass, string State, string Action, string Outcome, string? Reason, string? LiveDn, Guid? NewGuid,
    List<AdRestoreStepDto> Steps, List<string> Warnings);

/// <summary>What a restore would do (the preview), and where: the live DC and domain the confirmation names.</summary>
public sealed record AdRestorePlanDto(string LiveHost, string? LiveDomain, List<AdRestoreItemDto> Items);

/// <summary>A DNS zone of the backup and its live state.</summary>
/// <param name="Partition">domain (DomainDnsZones), forest (ForestDnsZones), legacy (the domain's CN=System), custom.</param>
/// <param name="RootHints">The root hints (RootDNSServers), not a zone of names.</param>
/// <param name="State">unchanged, changed (other settings), deleted, recycled, gone.</param>
/// <param name="Unavailable">Why the live state is unknown: the DC does not hold the zone's partition.</param>
/// <param name="LiveElsewhere">A live zone of the same name in another partition (a deleted or gone zone is then not restored).</param>
public sealed record AdDnsZoneDto(
    Guid Guid, string Name, string Dn, string NamingContext, string Partition, bool RootHints, string State, string? LiveDn, string? Unavailable, string? LiveElsewhere);

/// <summary>A zone setting (dnsProperty) in the backup and live; null: not set on that side.</summary>
public sealed record AdDnsSettingDto(uint Id, string Name, string? Backup, string? Live, bool Changed);

public sealed record AdDnsZoneViewDto(AdDnsZoneDto Zone, List<AdDnsSettingDto> Settings);

/// <summary>A record of a name, in the backup and/or live.</summary>
/// <param name="Key">Identifies the record within its name (type and data); used in a restore's choices.</param>
/// <param name="Where">both, backup (only in the backup), live (only live).</param>
/// <param name="BackupStatic">Static (no timestamp) in the backup; null if only live.</param>
/// <param name="Changed">In both, with another TTL, or static on one side and dynamic on the other.</param>
public sealed record AdDnsRecordDto(
    string Key, string Type, string Data, string Where, uint? BackupTtl, bool? BackupStatic, DateTime? BackupTimestamp, uint? LiveTtl, bool? LiveStatic,
    DateTime? LiveTimestamp, bool Changed);

/// <param name="Name">Relative to the zone; @ is the zone itself.</param>
/// <param name="State">unchanged, changed, deleted (tombstoned by the DNS server, or in Deleted Objects), recycled, gone.</param>
/// <param name="Tombstoned">Live, the DNS server deleted its last record.</param>
public sealed record AdDnsNameDto(string Name, Guid Guid, string State, bool Tombstoned, string? LiveDn, List<AdDnsRecordDto> Records);

/// <param name="States">Only names in these states; empty: all.</param>
/// <param name="Cookie">The previous page's cookie; null: the first page.</param>
public sealed record AdDnsNamesQueryDto(string? Text = null, List<string>? States = null, int PageSize = 200, string? Cookie = null);

/// <param name="Cookie">For the next page; null: the last page.</param>
/// <param name="Scanned">Names of the backup this page looked at (a state filter may have dropped some).</param>
public sealed record AdDnsNamesPageDto(List<AdDnsNameDto> Names, string? Cookie, int Scanned);

/// <summary>A DNS zone to restore.</summary>
/// <param name="Zone">The objectGUID of the zone in the backup.</param>
/// <param name="Restore">A deleted or gone zone comes back whole, with all its names and settings.</param>
/// <param name="Settings">Ids of settings to write as in the backup.</param>
/// <param name="Names">Records of names to write or remove.</param>
public sealed record AdDnsRestoreDto(Guid Zone, bool Restore = false, List<uint>? Settings = null, List<AdDnsNameRestoreDto>? Names = null);

/// <param name="Add">Keys of the backup's records to write (a live record with the same key is replaced).</param>
/// <param name="Remove">Keys of live-only records to remove.</param>
public sealed record AdDnsNameRestoreDto(string Name, List<string>? Add = null, List<string>? Remove = null);

/// <summary>An authoritative restore: the objects (containers with everything below them), by the backup's objectGUID.</summary>
/// <param name="ConfirmHost">Restore only: the domain controller's name, typed by the user, because AD DS stops there.</param>
public sealed record AdAuthoritativeRequestDto(List<Guid> Objects, string? ConfirmHost = null);

/// <param name="Id">Stable name, e.g. partners, age, replication.</param>
/// <param name="State">ok, note or refused; a refused one stops the restore, without an override.</param>
/// <param name="Hint">What the user can do about it.</param>
public sealed record AdAuthoritativeCheckDto(string Id, string Title, string State, string Text, string? Hint);

/// <param name="Tree">A container with everything below it.</param>
/// <param name="Count">Objects of the backup it brings.</param>
public sealed record AdAuthoritativeObjectDto(Guid Guid, string Dn, string ObjectClass, bool Tree, int Count);

/// <summary>Whether objects can be restored authoritatively, what comes back and what it means.</summary>
/// <param name="OnlyDc">The domain has no other writable domain controller: refused.</param>
/// <param name="Partners">The other domain controllers that answer.</param>
/// <param name="Roles">FSMO roles of this domain controller.</param>
/// <param name="PasswordsBack">Users whose password is another one now, or who are gone.</param>
/// <param name="ComputersBroken">Computers that changed their password since: they lose their trust with the domain.</param>
/// <param name="Newer">Objects in the chosen containers that the backup does not have there; they stay.</param>
/// <param name="Memberships">Group memberships of the backup that are missing now and are added.</param>
public sealed record AdAuthoritativeCheckResultDto(
    string Host, bool Possible, bool OnlyDc, List<AdAuthoritativeCheckDto> Checks, List<AdAuthoritativeObjectDto> Objects, List<string> Partners, List<string> Roles,
    int Users, int Groups, int Computers, int Others, int PasswordsBack, int ComputersBroken, List<string> ComputersBrokenNames,
    int Newer, List<string> NewerNames, int Memberships, List<string> MembershipNames);
