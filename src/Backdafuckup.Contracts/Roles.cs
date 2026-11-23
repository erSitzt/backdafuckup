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
public sealed record UserDto(Guid Id, string UserName, string? DisplayName, string Source, string? Role, DateTimeOffset? LastSignInUtc, bool Locked, bool IsYou);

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
public sealed record OidcSettingsDto(
    bool Enabled, string DisplayName, string Authority, string ClientId, string? ClientSecret, bool HasClientSecret, string RoleClaim,
    IReadOnlyDictionary<string, string> RoleValues, string? UserNameClaim = null, string? CallbackUrl = null);

/// <summary>What the console's sign-in page offers besides a password.</summary>
/// <param name="OidcDisplayName">"Sign in with …" when an identity provider is set up and on.</param>
/// <param name="OidcStartUrl">Where that link goes.</param>
public sealed record SignInSourcesDto(string? OidcDisplayName, string? OidcStartUrl);

/// <summary>The identity provider's discovery document as fetched by the server.</summary>
public sealed record OidcTestResultDto(bool Ok, string Message, string? Issuer, string? AuthorizationEndpoint);
