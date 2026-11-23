using System.Security.Claims;
using System.Text.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Backdafuckup.Server.Security;

/// <summary>The identity provider's settings as stored in the catalog (the client secret protected).</summary>
public sealed record OidcSettings
{
    public bool Enabled { get; init; }

    public string DisplayName { get; init; } = "Microsoft";

    public string Authority { get; init; } = string.Empty;

    public string ClientId { get; init; } = string.Empty;

    public string? ProtectedClientSecret { get; init; }

    public string RoleClaim { get; init; } = "roles";

    public Dictionary<string, string> RoleValues { get; init; } = new(StringComparer.Ordinal);

    public string? UserNameClaim { get; init; }

    /// <summary>Claim values that give a role on an object group (F4).</summary>
    public List<ScopedRoleValue> ScopedValues { get; init; } = [];

    /// <summary>Whether a sign-in can start: on, with an authority and a client.</summary>
    public bool Usable => Enabled && Authority.Length > 0 && ClientId.Length > 0;
}

/// <summary>A claim value that gives a role on an object group.</summary>
public sealed record ScopedRoleValue(string Value, string Role, Guid GroupId);

/// <summary>
/// The identity provider's settings in the catalog (key <c>auth.oidc</c>). A change takes effect at the next sign-in: the
/// handler's options are rebuilt from here.
/// </summary>
public sealed class OidcSettingsStore(IDbContextFactory<AppDbContext> dbFactory, IOptionsMonitorCache<OpenIdConnectOptions> optionsCache)
{
    private const string Key = "auth.oidc";
    private OidcSettings? _cached;

    public OidcSettings Current
    {
        get
        {
            if (Volatile.Read(ref _cached) is { } cached)
            {
                return cached;
            }

            using var db = dbFactory.CreateDbContext();
            var value = db.Settings.AsNoTracking().FirstOrDefault(s => s.Key == Key)?.Value;
            var settings = value is null ? new OidcSettings() : JsonSerializer.Deserialize<OidcSettings>(value) ?? new OidcSettings();
            Volatile.Write(ref _cached, settings);
            return settings;
        }
    }

    public async Task SaveAsync(OidcSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == Key, cancellationToken).ConfigureAwait(false);
            if (row is null)
            {
                db.Settings.Add(new AppSetting { Key = Key, Value = JsonSerializer.Serialize(settings) });
            }
            else
            {
                row.Value = JsonSerializer.Serialize(settings);
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        Volatile.Write(ref _cached, settings);
        optionsCache.TryRemove(OidcSignIn.Scheme);
    }
}

/// <summary>Builds the OIDC handler's options from the stored settings, each time they are asked for after a change.</summary>
public sealed class ConfigureOidcOptions(OidcSettingsStore store, CredentialProtector protector, IConfiguration configuration) : IConfigureNamedOptions<OpenIdConnectOptions>
{
    public void Configure(OpenIdConnectOptions options) => Configure(OidcSignIn.Scheme, options);

    public void Configure(string? name, OpenIdConnectOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (name != OidcSignIn.Scheme)
        {
            return;
        }

        var settings = store.Current;
        options.Authority = settings.Authority.Length > 0 ? settings.Authority : "https://identity-provider.invalid/";
        options.ClientId = settings.ClientId.Length > 0 ? settings.ClientId : "not-configured";
        options.ClientSecret = settings.ProtectedClientSecret is { } secret ? protector.Unprotect(secret) : null;
        options.ResponseType = "code";
        options.UsePkce = true;
        options.Scope.Clear();
        foreach (var scope in new[] { "openid", "profile", "email" })
        {
            options.Scope.Add(scope);
        }

        options.CallbackPath = OidcSignIn.CallbackPath;
        options.SignInScheme = IdentityConstants.ApplicationScheme;
        options.MapInboundClaims = false;
        options.SaveTokens = false;
        options.GetClaimsFromUserInfoEndpoint = false;
        // Only a test against a provider on plain HTTP turns this off.
        options.RequireHttpsMetadata = configuration.GetValue("Auth:OidcRequireHttpsMetadata", true);
        options.Events.OnTokenValidated = OidcSignIn.SignInAsync;
        options.Events.OnRemoteFailure = OidcSignIn.FailedAsync;
    }
}

/// <summary>
/// A sign-in through the identity provider (spec 2026-11-22-2200, phase E): its token validated, the role from the
/// configured claim (the highest of the four values; none refuses), the user found by issuer and subject or created
/// (source oidc), its role set again, and the console's cookie issued like for a password sign-in.
/// </summary>
public static class OidcSignIn
{
    public const string Scheme = "oidc";

    public const string CallbackPath = "/signin-oidc";

    public const string StartPath = "/api/auth/oidc/start";

    /// <summary>The role from the claim's values: the highest mapped one, null if none matches.</summary>
    public static string? RoleFrom(IEnumerable<string> claimValues, IReadOnlyDictionary<string, string> roleValues)
    {
        var values = claimValues.ToHashSet(StringComparer.Ordinal);
        return UserRoles.Highest(roleValues.Where(m => m.Value.Length > 0 && values.Contains(m.Value)).Select(m => m.Key));
    }

    /// <summary>The roles on object groups the claim's values give (each once).</summary>
    public static List<(string Role, Guid GroupId)> ScopedFrom(IEnumerable<string> claimValues, IEnumerable<ScopedRoleValue> scopedValues)
    {
        var values = claimValues.ToHashSet(StringComparer.Ordinal);
        return [.. scopedValues.Where(m => m.Value.Length > 0 && values.Contains(m.Value) && UserRoles.Scoped.Contains(m.Role)).Select(m => (m.Role, m.GroupId)).Distinct()];
    }

    /// <summary>
    /// Sets the user's roles on groups that come from <paramref name="source"/> to <paramref name="wanted"/>: the ones no
    /// longer wanted go, the missing ones come (for groups that still exist). Roles an administrator gave stay as they are.
    /// </summary>
    /// <returns>The roles from the source now, as "SQL publisher on dev-sql".</returns>
    public static async Task<List<string>> SyncScopedAsync(
        AppDbContext db, Guid userId, IReadOnlyCollection<(string Role, Guid GroupId)> wanted, string source, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(wanted);
        var groupIds = wanted.Select(w => w.GroupId).ToList();
        var groups = await db.ObjectGroups.Where(g => groupIds.Contains(g.Id)).ToDictionaryAsync(g => g.Id, g => g.Name, cancellationToken).ConfigureAwait(false);
        var want = wanted.Where(w => groups.ContainsKey(w.GroupId)).ToList();
        var existing = await db.ScopedRoleAssignments.Where(a => a.UserId == userId).ToListAsync(cancellationToken).ConfigureAwait(false);
        db.ScopedRoleAssignments.RemoveRange(existing.Where(a => a.Source == source && !want.Contains((a.Role, a.GroupId))));
        foreach (var (role, groupId) in want.Where(w => !existing.Any(a => a.Role == w.Role && a.GroupId == w.GroupId)))
        {
            db.ScopedRoleAssignments.Add(new ScopedRoleAssignmentEntity { UserId = userId, Role = role, GroupId = groupId, Source = source, CreatedUtc = now });
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return [.. want.Select(w => $"{UserRoles.Display(w.Role)} on {groups[w.GroupId]}")];
    }

    /// <summary>The user name from the token: the configured claim, else preferred_username, email, upn, name, the subject.</summary>
    public static string UserNameFrom(ClaimsPrincipal principal, string? claim) =>
        new[] { claim, "preferred_username", "email", "upn", "name", "sub" }.OfType<string>().Select(c => principal.FindFirst(c)?.Value).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))
        ?? throw new InvalidOperationException("The identity provider's token names no user.");

    public static async Task SignInAsync(Microsoft.AspNetCore.Authentication.OpenIdConnect.TokenValidatedContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var services = context.HttpContext.RequestServices;
        var settings = services.GetRequiredService<OidcSettingsStore>().Current;
        var audit = services.GetRequiredService<IAuditLog>();
        var token = context.Principal ?? throw new InvalidOperationException("The identity provider sent no identity.");
        var issuer = token.FindFirst("iss")?.Value ?? settings.Authority;
        var subject = token.FindFirst("sub")?.Value ?? throw new InvalidOperationException("The identity provider's token has no subject (sub).");
        var userName = UserNameFrom(token, settings.UserNameClaim);
        var values = token.FindAll(settings.RoleClaim).Select(c => c.Value).ToList();

        void Refuse(string reason)
        {
            audit.Record(new AuditEntry
            {
                UserName = userName, Via = "oidc", Action = "auth.sign-in", Route = $"GET {CallbackPath}", TargetType = "users", TargetName = userName,
                Result = AuditResults.Failed, Detail = JsonSerializer.Serialize(new { reason }), RemoteAddress = Audit.Address(context.HttpContext),
            });
            context.Fail(reason);
        }

        if (token.HasClaim(c => c.Type == "_claim_names"))
        {
            Refuse($"{userName} is in too many groups for the token to list them (the provider sends a reference to Microsoft Graph instead); map app roles (claim 'roles') rather than groups.");
            return;
        }

        // A value that only gives a role on a group signs in without a global role: a SQL publisher then sees the SQL area only.
        var scoped = ScopedFrom(values, settings.ScopedValues);
        var role = RoleFrom(values, settings.RoleValues);
        if (role is null && scoped.Count == 0)
        {
            Refuse($"{userName} has none of the values that map to a backdafuckup role in the claim '{settings.RoleClaim}' (it has: {(values.Count == 0 ? "none" : string.Join(", ", values))}).");
            return;
        }

        var users = services.GetRequiredService<UserManager<AppUser>>();
        var externalId = $"{issuer}|{subject}";
        var user = await users.Users.FirstOrDefaultAsync(u => u.Source == UserSources.Oidc && u.ExternalId == externalId).ConfigureAwait(false);
        if (user is null)
        {
            if (await users.FindByNameAsync(userName).ConfigureAwait(false) is { } taken)
            {
                Refuse($"The user name {userName} belongs to another account ({taken.Source}); ask an administrator to rename or delete that one.");
                return;
            }

            user = new AppUser { Id = Guid.CreateVersion7(), UserName = userName, Source = UserSources.Oidc, ExternalId = externalId };
            var created = await users.CreateAsync(user).ConfigureAwait(false);
            if (!created.Succeeded)
            {
                Refuse($"{userName} could not be created: {string.Join(" ", created.Errors.Select(e => e.Description))}");
                return;
            }
        }

        if (await users.IsLockedOutAsync(user).ConfigureAwait(false))
        {
            Refuse($"{userName} is locked in backdafuckup.");
            return;
        }

        user.DisplayName = token.FindFirst("name")?.Value ?? user.DisplayName;
        user.LastSignInUtc = DateTimeOffset.UtcNow;
        await users.UpdateAsync(user).ConfigureAwait(false);
        var current = (await users.GetRolesAsync(user).ConfigureAwait(false)).Where(r => UserRoles.Rank(r) >= 0).ToList();
        if (role is null ? current.Count > 0 : current.Count != 1 || current[0] != role)
        {
            await users.RemoveFromRolesAsync(user, current).ConfigureAwait(false);
            if (role is not null)
            {
                await users.AddToRoleAsync(user, role).ConfigureAwait(false);
            }
        }

        var onGroups = await SyncScopedAsync(
            services.GetRequiredService<AppDbContext>(), user.Id, scoped, ScopedRoleSources.Oidc, DateTimeOffset.UtcNow, context.HttpContext.RequestAborted).ConfigureAwait(false);

        // The console's cookie, as for a password sign-in.
        var signIn = services.GetRequiredService<SignInManager<AppUser>>();
        context.Principal = await signIn.CreateUserPrincipalAsync(user).ConfigureAwait(false);
        context.Properties!.IsPersistent = true;
        audit.Record(new AuditEntry
        {
            UserName = userName, UserId = user.Id, Role = role, Via = "oidc", Action = "auth.sign-in", Route = $"GET {CallbackPath}", TargetType = "users",
            TargetId = user.Id.ToString(), TargetName = userName, Result = AuditResults.Succeeded, RemoteAddress = Audit.Address(context.HttpContext),
            Detail = onGroups.Count == 0 ? null : JsonSerializer.Serialize(new { onGroups }),
        });
    }

    /// <summary>A failed sign-in goes back to the console's sign-in page with the reason.</summary>
    public static Task FailedAsync(RemoteFailureContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var reason = context.Failure?.Message ?? "The sign-in failed.";
        context.Response.Redirect("/?signin-error=" + Uri.EscapeDataString(reason));
        context.HandleResponse();
        return Task.CompletedTask;
    }
}
