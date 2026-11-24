namespace Backdafuckup.Contracts;

/// <summary>
/// The four fixed roles, each including the rights of the one before: Read-only, Restore operator, Operator,
/// Administrator. A user has one role.
/// </summary>
public static class UserRoles
{
    public const string ReadOnly = "ReadOnly";

    public const string RestoreOperator = "RestoreOperator";

    public const string Operator = "Operator";

    public const string Administrator = "Administrator";

    /// <summary>
    /// Only on object groups, next to a global role: publishes SQL Server databases as new databases onto the instances of
    /// its groups, unpublishes its own publishes, exports and downloads database backups (spec 2026-11-23-1344).
    /// </summary>
    public const string SqlPublisher = "SqlPublisher";

    /// <summary>
    /// No global role: the user has roles on object groups only (a SQL publisher sees the SQL area and its own sessions).
    /// Accepted where a role is set; stored as no role at all.
    /// </summary>
    public const string None = "None";

    /// <summary>The roles that can be given on object groups.</summary>
    public static IReadOnlyList<string> Scoped { get; } = [ReadOnly, RestoreOperator, Operator, SqlPublisher];

    /// <summary>From the fewest rights to the most.</summary>
    public static IReadOnlyList<string> Ascending { get; } = [ReadOnly, RestoreOperator, Operator, Administrator];

    /// <summary>The role's place in <see cref="Ascending"/>; -1 for anything else.</summary>
    public static int Rank(string? role) => role switch
    {
        ReadOnly => 0,
        RestoreOperator => 1,
        Operator => 2,
        Administrator => 3,
        _ => -1,
    };

    /// <summary>The highest of these roles, or null when none is one of ours.</summary>
    public static string? Highest(IEnumerable<string> roles) => roles.Where(r => Rank(r) >= 0).OrderByDescending(Rank).FirstOrDefault();

    public static string Display(string? role) => role switch
    {
        ReadOnly => "Read-only",
        RestoreOperator => "Restore operator",
        Operator => "Operator",
        Administrator => "Administrator",
        SqlPublisher => "SQL publisher",
        None => "None (roles on groups only)",
        null => "no role",
        _ => role,
    };
}

/// <summary>Where a user signs in: a local account, Active Directory, or an identity provider (OIDC).</summary>
public static class UserSources
{
    public const string Local = "local";

    public const string ActiveDirectory = "ad";

    public const string Oidc = "oidc";
}

/// <param name="Source">local, ad or oidc (<see cref="UserSources"/>).</param>
/// <param name="Role">The user's role (<see cref="UserRoles"/>), or null.</param>
/// <param name="Locked">Locked out: by an administrator, or for a while after failed sign-ins.</param>
/// <param name="IsYou">The signed-in user.</param>
/// <param name="Scoped">Roles on object groups (SQL publisher on dev-sql).</param>
public sealed record UserDto(
    Guid Id, string UserName, string? DisplayName, string Source, string? Role, DateTimeOffset? LastSignInUtc, bool Locked, bool IsYou,
    IReadOnlyList<ScopedRoleDto>? Scoped = null);

/// <summary>A role on the objects of a group.</summary>
/// <param name="Source">Who gave it (<see cref="ScopedRoleSources"/>); one from the identity provider is set again at each sign-in.</param>
public sealed record ScopedRoleDto(string Role, Guid GroupId, string? GroupName = null, string? Source = null);

/// <summary>Kinds of rules of an object group: what of a VM or computer they compare.</summary>
public static class ObjectGroupRuleKinds
{
    /// <summary>The name, with * and ? (dev-sql-*).</summary>
    public const string Name = "name";

    /// <summary>An XCP-ng VM's tag.</summary>
    public const string XenTag = "xen-tag";

    /// <summary>A vSphere VM's folder or one of its subfolders, by path (Datacenter/vm/dev).</summary>
    public const string VSphereFolder = "vsphere-folder";

    /// <summary>Every VM of a connection (its id).</summary>
    public const string Connection = "connection";

    /// <summary>Every computer (physical machine), the value unused.</summary>
    public const string Computers = "computers";

    public static IReadOnlyList<string> All { get; } = [Name, XenTag, VSphereFolder, Connection, Computers];
}

/// <param name="Instance">A SQL instance on the VM or computer; null for all of it.</param>
public sealed record ObjectGroupMemberDto(string NativeId, string? Instance = null, string? Name = null);

public sealed record ObjectGroupRuleDto(string Kind, string Value);

/// <param name="ObjectCount">How many VMs and computers are in it now.</param>
/// <param name="UsedBy">Who has a role on it ("dev1: SQL publisher").</param>
public sealed record ObjectGroupDto(
    Guid Id, string Name, string? Description, IReadOnlyList<ObjectGroupMemberDto> Members, IReadOnlyList<ObjectGroupRuleDto> Rules, int ObjectCount, IReadOnlyList<string> UsedBy);

public sealed record SaveObjectGroupDto(string Name, string? Description, IReadOnlyList<ObjectGroupMemberDto> Members, IReadOnlyList<ObjectGroupRuleDto> Rules);

/// <summary>A VM or computer in a group, and why (a member, or which rule).</summary>
public sealed record GroupObjectDto(string Kind, string NativeId, string Name, string? Connection, string Why, string? Instance = null);

/// <summary>What a group (saved or not) holds now.</summary>
public sealed record ObjectGroupPreviewDto(IReadOnlyList<GroupObjectDto> Objects, IReadOnlyList<string> Warnings);

/// <summary>Where the signed-in user may publish SQL Server databases.</summary>
/// <param name="All">Every target (a global Restore operator or above).</param>
/// <param name="VmNativeIds">Otherwise these VMs and computers (with any instance, or the ones in <paramref name="Instances"/>).</param>
/// <param name="Instances">Single instances allowed as "native id/instance".</param>
/// <param name="Groups">The groups that allow them.</param>
public sealed record SqlPublishTargetsDto(bool All, IReadOnlyList<string> VmNativeIds, IReadOnlyList<string> Instances, IReadOnlyList<string> Groups);

/// <summary>A local user (password rules as at the setup: 12 characters at least).</summary>
public sealed record CreateUserDto(string UserName, string? DisplayName, string Password, string Role);

public sealed record SetUserRoleDto(string Role);

/// <summary>A new password for a local user, set by an administrator.</summary>
public sealed record ResetPasswordDto(string NewPassword);

/// <summary>The signed-in local user changes their own password.</summary>
public sealed record ChangePasswordDto(string CurrentPassword, string NewPassword);

/// <summary>
/// Sign-in through an identity provider (OIDC: Entra ID, Keycloak): authorization code flow with PKCE. The role comes from
/// a claim (<see cref="RoleClaim"/>: Entra ID app roles "roles", Keycloak "groups" or "roles") whose values map to the four
/// roles; the highest wins, none refuses the sign-in.
/// </summary>
/// <param name="Authority">The issuer, e.g. https://login.microsoftonline.com/&lt;tenant id&gt;/v2.0 or https://keycloak.example/realms/corp.</param>
/// <param name="ClientSecret">Write only: a new secret; null keeps the stored one.</param>
/// <param name="HasClientSecret">Read only: a secret is stored.</param>
/// <param name="RoleValues">The claim value per role (<see cref="UserRoles"/>); a role without one is not given through the provider.</param>
/// <param name="UserNameClaim">The claim that names the user (default preferred_username, then email, upn).</param>
/// <param name="ScopedValues">Claim values that give a role on an object group (spec 2026-11-23-1344, F4).</param>
public sealed record OidcSettingsDto(
    bool Enabled, string DisplayName, string Authority, string ClientId, string? ClientSecret, bool HasClientSecret, string RoleClaim,
    IReadOnlyDictionary<string, string> RoleValues, string? UserNameClaim = null, string? CallbackUrl = null, IReadOnlyList<ScopedRoleValueDto>? ScopedValues = null);

/// <summary>
/// A value of the provider's role claim (or later a directory group) that gives a role on an object group: whoever has it
/// gets the role there at each sign-in, and loses it when they no longer have it.
/// </summary>
public sealed record ScopedRoleValueDto(string Value, string Role, Guid GroupId, string? GroupName = null);

/// <summary>
/// Sign-in through Active Directory (spec 2026-11-22-2200, phase D): LDAPS or StartTLS only, the role from AD groups
/// (nested ones count), roles on object groups from AD groups too.
/// </summary>
/// <param name="Domain">The DNS domain (corp.example): the default for user names without one, and the DCs when none are named.</param>
/// <param name="Controllers">Domain controllers in the order they are tried (host or host:port); empty: the domain name.</param>
/// <param name="StartTls">StartTLS on 389 instead of LDAPS on 636.</param>
/// <param name="BaseDn">Where users and groups are searched; empty: from the domain (DC=corp,DC=example).</param>
/// <param name="RoleGroups">Role → group DN (one per role).</param>
/// <param name="ScopedGroups">Group DN → a role on an object group (Value is the group DN).</param>
/// <param name="LookupCredentialId">A Windows credential that reads the directory: re-checks directory users every 15 minutes and allows them API tokens.</param>
/// <param name="PinnedKeys">SHA-256 of the DCs' public keys (hex) accepted when the server's trust store does not know their issuer.</param>
public sealed record AdSettingsDto(
    bool Enabled, string Domain, IReadOnlyList<string> Controllers, bool StartTls, string? BaseDn, IReadOnlyDictionary<string, string> RoleGroups,
    IReadOnlyList<ScopedRoleValueDto>? ScopedGroups = null, Guid? LookupCredentialId = null, IReadOnlyList<string>? PinnedKeys = null);

/// <summary>A test of the directory settings, optionally signing in as a user.</summary>
public sealed record AdTestRequestDto(AdSettingsDto Settings, string? UserName = null, string? Password = null);

/// <summary>A domain controller's certificate as the test saw it.</summary>
/// <param name="Trusted">The server's trust store knows its issuer and the name fits.</param>
/// <param name="Pinned">Its public key is among the pinned ones.</param>
public sealed record AdCertificateDto(string Controller, string Subject, string Issuer, DateTimeOffset NotAfter, string KeySha256, bool Trusted, bool Pinned);

/// <summary>What the test found: per DC a line, the certificates, and each configured group (found or not).</summary>
public sealed record AdTestResultDto(bool Ok, IReadOnlyList<string> Lines, IReadOnlyList<AdCertificateDto> Certificates);

/// <summary>Where a role on a group comes from.</summary>
public static class ScopedRoleSources
{
    /// <summary>Given by an administrator on Users &amp; Roles.</summary>
    public const string Manual = "manual";

    /// <summary>From a claim value of the identity provider, set again at each sign-in.</summary>
    public const string Oidc = "oidc";

    /// <summary>From an Active Directory group, set again at each sign-in and re-check.</summary>
    public const string Directory = "ad";
}

/// <summary>What the console's sign-in page offers besides a password.</summary>
/// <param name="OidcDisplayName">"Sign in with …" when an identity provider is set up and on.</param>
/// <param name="OidcStartUrl">Where that link goes.</param>
/// <param name="DirectoryDomain">The Active Directory domain whose accounts sign in with their password, when that is on.</param>
public sealed record SignInSourcesDto(string? OidcDisplayName, string? OidcStartUrl, string? DirectoryDomain = null);

/// <summary>The identity provider's discovery document as fetched by the server.</summary>
public sealed record OidcTestResultDto(bool Ok, string Message, string? Issuer, string? AuthorizationEndpoint);
