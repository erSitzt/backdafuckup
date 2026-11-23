using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Security;

/// <summary>Sign-in through an identity provider: what the sign-in page offers, the start of a sign-in, and the settings for administrators.</summary>
public static class SignInSourceEndpoints
{
    public static void MapSignInSourceEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/auth/sources", (OidcSettingsStore store, AdSettingsStore directory) =>
        {
            var oidc = store.Current;
            var ad = directory.Current;
            return Results.Ok(new SignInSourcesDto(oidc.Usable ? oidc.DisplayName : null, oidc.Usable ? OidcSignIn.StartPath : null, ad.Usable ? ad.Domain : null));
        }).AllowAnonymous().WithDescription("What the sign-in page offers besides a local password: an identity provider and the Active Directory domain, if set up and on.");

        app.MapGet(OidcSignIn.StartPath, (OidcSettingsStore store) =>
            store.Current.Usable
                ? Results.Challenge(new AuthenticationProperties { RedirectUri = "/" }, [OidcSignIn.Scheme])
                : Results.Redirect("/?signin-error=" + Uri.EscapeDataString("No identity provider is set up.")))
            .AllowAnonymous().WithDescription("Starts a sign-in through the identity provider (a redirect to it); it comes back to /signin-oidc.");

        var sources = app.MapGroup("/api/sign-in-sources");
        sources.MapGet("/oidc", async (OidcSettingsStore store, AppDbContext db, HttpContext http, CancellationToken ct) => Results.Ok(ToDto(store.Current, http, await GroupNamesAsync(db, ct))))
            .WithDescription("The identity provider's settings (without the client secret) and the callback URL to register there.");

        sources.MapPut("/oidc", async (OidcSettingsDto request, OidcSettingsStore store, CredentialProtector protector, IConfiguration configuration, AppDbContext db, HttpContext http,
            CancellationToken ct) =>
        {
            var groups = await GroupNamesAsync(db, ct);
            var problems = Validate(request, store.Current, configuration, groups);
            if (problems.Count > 0)
            {
                return Results.ValidationProblem(problems);
            }

            var settings = new OidcSettings
            {
                Enabled = request.Enabled,
                DisplayName = string.IsNullOrWhiteSpace(request.DisplayName) ? "identity provider" : request.DisplayName.Trim(),
                Authority = request.Authority.Trim(),
                ClientId = request.ClientId.Trim(),
                ProtectedClientSecret = string.IsNullOrEmpty(request.ClientSecret) ? store.Current.ProtectedClientSecret : protector.Protect(request.ClientSecret),
                RoleClaim = request.RoleClaim.Trim(),
                RoleValues = request.RoleValues.Where(v => UserRoles.Rank(v.Key) >= 0 && !string.IsNullOrWhiteSpace(v.Value))
                    .ToDictionary(v => v.Key, v => v.Value.Trim(), StringComparer.Ordinal),
                UserNameClaim = string.IsNullOrWhiteSpace(request.UserNameClaim) ? null : request.UserNameClaim.Trim(),
                ScopedValues = [.. (request.ScopedValues ?? []).Where(v => !string.IsNullOrWhiteSpace(v.Value))
                    .Select(v => new ScopedRoleValue(v.Value.Trim(), v.Role, v.GroupId)).Distinct()],
            };
            await store.SaveAsync(settings, ct);
            Audit.Detail(http, new
            {
                settings.Enabled, settings.Authority, settings.ClientId, settings.RoleClaim, settings.RoleValues, secretChanged = !string.IsNullOrEmpty(request.ClientSecret),
                scopedValues = settings.ScopedValues.Select(v => $"{v.Value}: {UserRoles.Display(v.Role)} on {groups.GetValueOrDefault(v.GroupId)}"),
            });
            return Results.Ok(ToDto(settings, http, groups));
        }).WithDescription("Saves the identity provider's settings; an empty client secret keeps the stored one. The next sign-in uses them.");

        sources.MapGet("/ad", async (AdSettingsStore store, AppDbContext db, CancellationToken ct) => Results.Ok(ToDto(store.Current, await GroupNamesAsync(db, ct))))
            .WithDescription("Active Directory's settings: domain, domain controllers, TLS, the role groups, roles on object groups, the lookup account and the pinned keys.");

        sources.MapPut("/ad", async (AdSettingsDto request, AdSettingsStore store, AppDbContext db, HttpContext http, CancellationToken ct) =>
        {
            var groups = await GroupNamesAsync(db, ct);
            var problems = await ValidateAsync(request, groups, db, ct);
            if (problems.Count > 0)
            {
                return Results.ValidationProblem(problems);
            }

            var settings = FromDto(request);
            await store.SaveAsync(settings, ct);
            Audit.Detail(http, new
            {
                settings.Enabled, settings.Domain, settings.Controllers, settings.StartTls, settings.BaseDn, settings.RoleGroups, settings.LookupCredentialId, settings.PinnedKeys,
                scopedGroups = settings.ScopedGroups.Select(v => $"{v.Value}: {UserRoles.Display(v.Role)} on {groups.GetValueOrDefault(v.GroupId)}"),
            });
            return Results.Ok(ToDto(settings, groups));
        }).WithDescription("Saves Active Directory's settings. The next sign-in and re-check use them.");

        sources.MapPost("/ad/test", async (AdTestRequestDto request, IDirectoryClient client, AppDbContext db, CredentialProtector protector, CancellationToken ct) =>
        {
            var settings = FromDto(request.Settings);
            var (name, password) = (request.UserName, request.Password);
            if (string.IsNullOrWhiteSpace(name) && settings.LookupCredentialId is { } lookup
                && await db.Credentials.AsNoTracking().FirstOrDefaultAsync(c => c.Id == lookup, ct) is { } credential)
            {
                (name, password) = (credential.Username, protector.Unprotect(credential.ProtectedSecret));
            }

            return Results.Ok(await client.TestAsync(settings, name, password, ct));
        }).WithDescription("Connects to each domain controller (showing its certificate), binds as the given user or the lookup account, and resolves the configured groups and the user's role.");

        sources.MapPost("/oidc/test", async (OidcSettingsDto request, IHttpClientFactory clients, CancellationToken ct) =>
        {
            if (!Uri.TryCreate(request.Authority?.Trim(), UriKind.Absolute, out var authority))
            {
                return Results.Ok(new OidcTestResultDto(false, "The authority is not a URL.", null, null));
            }

            var discovery = new Uri(authority.AbsoluteUri.TrimEnd('/') + "/.well-known/openid-configuration");
            try
            {
                using var client = clients.CreateClient("oidc-test");
                client.Timeout = TimeSpan.FromSeconds(15);
                var document = await client.GetFromJsonAsync<JsonObject>(discovery, ct) ?? throw new InvalidDataException("The discovery document is empty.");
                var issuer = document["issuer"]?.GetValue<string>();
                var authorize = document["authorization_endpoint"]?.GetValue<string>();
                var same = string.Equals(issuer?.TrimEnd('/'), authority.AbsoluteUri.TrimEnd('/'), StringComparison.Ordinal);
                return Results.Ok(new OidcTestResultDto(same && authorize is not null,
                    same ? $"{discovery} answers; issuer {issuer}." : $"{discovery} answers, but names the issuer {issuer}, not {authority.AbsoluteUri.TrimEnd('/')}: use the issuer as authority.",
                    issuer, authorize));
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidDataException or NotSupportedException)
            {
                return Results.Ok(new OidcTestResultDto(false, $"{discovery} could not be read: {ex.Message}", null, null));
            }
        }).WithDescription("Fetches the identity provider's discovery document for the given authority (through this server), to check the settings before saving them.");
    }

    private static Dictionary<string, string[]> Validate(OidcSettingsDto request, OidcSettings stored, IConfiguration configuration, IReadOnlyDictionary<Guid, string> groups)
    {
        var problems = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var https = configuration.GetValue("Auth:OidcRequireHttpsMetadata", true);
        if (!Uri.TryCreate(request.Authority?.Trim(), UriKind.Absolute, out var authority) || (https && authority.Scheme != Uri.UriSchemeHttps))
        {
            problems["authority"] = [$"The authority is the identity provider's issuer URL{(https ? " over HTTPS" : string.Empty)}, e.g. https://login.microsoftonline.com/<tenant id>/v2.0."];
        }

        if (request.Enabled && string.IsNullOrWhiteSpace(request.ClientId))
        {
            problems["clientId"] = ["The client (application) id is needed."];
        }

        if (request.Enabled && string.IsNullOrEmpty(request.ClientSecret) && stored.ProtectedClientSecret is null)
        {
            problems["clientSecret"] = ["The client secret is needed."];
        }

        if (string.IsNullOrWhiteSpace(request.RoleClaim))
        {
            problems["roleClaim"] = ["Name the claim that carries the roles (Entra ID app roles: roles; Keycloak groups: groups)."];
        }

        var scoped = (request.ScopedValues ?? []).Where(v => !string.IsNullOrWhiteSpace(v.Value)).ToList();
        if (request.Enabled && !request.RoleValues.Any(v => UserRoles.Rank(v.Key) >= 0 && !string.IsNullOrWhiteSpace(v.Value)) && scoped.Count == 0)
        {
            problems["roleValues"] = ["Map at least one role to a claim value, or nobody can sign in through the provider."];
        }

        if (scoped.FirstOrDefault(v => !UserRoles.Scoped.Contains(v.Role)) is { } wrong)
        {
            problems["scopedValues"] = [$"'{wrong.Role}' cannot be given on a group; one of {string.Join(", ", UserRoles.Scoped)}."];
        }
        else if (scoped.FirstOrDefault(v => !groups.ContainsKey(v.GroupId)) is { } missing)
        {
            problems["scopedValues"] = [$"The value {missing.Value} names a group that does not exist ({missing.GroupId})."];
        }

        return problems;
    }

    private static OidcSettingsDto ToDto(OidcSettings s, HttpContext http, IReadOnlyDictionary<Guid, string> groups) => new(
        s.Enabled, s.DisplayName, s.Authority, s.ClientId, null, s.ProtectedClientSecret is not null, s.RoleClaim, s.RoleValues, s.UserNameClaim,
        $"{http.Request.Scheme}://{http.Request.Host}{OidcSignIn.CallbackPath}",
        [.. s.ScopedValues.Select(v => new ScopedRoleValueDto(v.Value, v.Role, v.GroupId, groups.GetValueOrDefault(v.GroupId)))]);

    private static AdSettings FromDto(AdSettingsDto request) => new()
    {
        Enabled = request.Enabled,
        Domain = request.Domain?.Trim().TrimEnd('.').ToLowerInvariant() ?? string.Empty,
        Controllers = [.. (request.Controllers ?? []).Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim())],
        StartTls = request.StartTls,
        BaseDn = string.IsNullOrWhiteSpace(request.BaseDn) ? null : request.BaseDn.Trim(),
        RoleGroups = (request.RoleGroups ?? new Dictionary<string, string>()).Where(v => UserRoles.Rank(v.Key) >= 0 && !string.IsNullOrWhiteSpace(v.Value))
            .ToDictionary(v => v.Key, v => v.Value.Trim(), StringComparer.Ordinal),
        ScopedGroups = [.. (request.ScopedGroups ?? []).Where(v => !string.IsNullOrWhiteSpace(v.Value)).Select(v => new ScopedRoleValue(v.Value.Trim(), v.Role, v.GroupId)).Distinct()],
        LookupCredentialId = request.LookupCredentialId,
        PinnedKeys = [.. (request.PinnedKeys ?? []).Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim().Replace(":", string.Empty, StringComparison.Ordinal).ToLowerInvariant()).Distinct()],
    };

    private static AdSettingsDto ToDto(AdSettings s, IReadOnlyDictionary<Guid, string> groups) => new(
        s.Enabled, s.Domain, s.Controllers, s.StartTls, s.BaseDn, s.RoleGroups,
        [.. s.ScopedGroups.Select(v => new ScopedRoleValueDto(v.Value, v.Role, v.GroupId, groups.GetValueOrDefault(v.GroupId)))], s.LookupCredentialId, s.PinnedKeys);

    private static async Task<Dictionary<string, string[]>> ValidateAsync(AdSettingsDto request, IReadOnlyDictionary<Guid, string> groups, AppDbContext db, CancellationToken ct)
    {
        var problems = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var settings = FromDto(request);
        if (request.Enabled && !System.Text.RegularExpressions.Regex.IsMatch(settings.Domain, @"^[a-z0-9-]+(\.[a-z0-9-]+)+$"))
        {
            problems["domain"] = ["The domain is its DNS name, e.g. corp.example."];
        }

        if (request.Enabled && settings.RoleGroups.Count == 0 && settings.ScopedGroups.Count == 0)
        {
            problems["roleGroups"] = ["Name at least one group (its distinguished name) for a role, or nobody can sign in with the directory."];
        }

        if (settings.ScopedGroups.FirstOrDefault(v => !UserRoles.Scoped.Contains(v.Role)) is { } wrong)
        {
            problems["scopedGroups"] = [$"'{wrong.Role}' cannot be given on a group; one of {string.Join(", ", UserRoles.Scoped)}."];
        }
        else if (settings.ScopedGroups.FirstOrDefault(v => !groups.ContainsKey(v.GroupId)) is { } missing)
        {
            problems["scopedGroups"] = [$"The directory group {missing.Value} names an object group that does not exist ({missing.GroupId})."];
        }

        if (settings.LookupCredentialId is { } lookup
            && !await db.Credentials.AnyAsync(c => c.Id == lookup && c.Kind == Data.CredentialKind.Windows, ct))
        {
            problems["lookupCredentialId"] = ["The lookup account is a Windows credential under Credentials (DOMAIN\\user or user@domain)."];
        }

        if (settings.PinnedKeys.FirstOrDefault(k => !System.Text.RegularExpressions.Regex.IsMatch(k, "^[0-9a-f]{64}$")) is { } key)
        {
            problems["pinnedKeys"] = [$"'{key}' is not a SHA-256 in hex (64 characters)."];
        }

        return problems;
    }

    private static async Task<Dictionary<Guid, string>> GroupNamesAsync(AppDbContext db, CancellationToken ct) =>
        await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToDictionaryAsync(db.ObjectGroups, g => g.Id, g => g.Name, ct);
}
