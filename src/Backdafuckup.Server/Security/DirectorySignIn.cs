using System.Collections.Concurrent;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Ldap;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Security;

/// <summary>Active Directory's settings as stored in the catalog (key <c>auth.ad</c>).</summary>
public sealed record AdSettings
{
    public bool Enabled { get; init; }

    public string Domain { get; init; } = string.Empty;

    public List<string> Controllers { get; init; } = [];

    public bool StartTls { get; init; }

    public string? BaseDn { get; init; }

    public Dictionary<string, string> RoleGroups { get; init; } = new(StringComparer.Ordinal);

    public List<ScopedRoleValue> ScopedGroups { get; init; } = [];

    public Guid? LookupCredentialId { get; init; }

    public List<string> PinnedKeys { get; init; } = [];

    public bool Usable => Enabled && Domain.Length > 0;

    /// <summary>Where users and groups are searched: the setting, else the domain's naming context.</summary>
    public string SearchBase => string.IsNullOrWhiteSpace(BaseDn) ? string.Join(",", Domain.Split('.', StringSplitOptions.RemoveEmptyEntries).Select(p => "DC=" + p)) : BaseDn.Trim();

    /// <summary>The domain controllers in order, with their port.</summary>
    public IEnumerable<(string Host, int Port)> Targets()
    {
        var port = StartTls ? 389 : 636;
        var names = Controllers.Count > 0 ? Controllers : [Domain];
        foreach (var name in names.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()))
        {
            var colon = name.LastIndexOf(':');
            yield return colon > 0 && int.TryParse(name[(colon + 1)..], out var p) ? (name[..colon], p) : (name, port);
        }
    }

    /// <summary>Every group DN the settings name (roles and roles on object groups).</summary>
    public IEnumerable<string> GroupDns() => RoleGroups.Values.Concat(ScopedGroups.Select(g => g.Value)).Where(d => !string.IsNullOrWhiteSpace(d)).Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>The highest role the groups give, or null.</summary>
    public string? RoleFrom(IReadOnlyCollection<string> groups) =>
        UserRoles.Highest(RoleGroups.Where(m => m.Value.Length > 0 && groups.Contains(m.Value, StringComparer.OrdinalIgnoreCase)).Select(m => m.Key));

    /// <summary>The roles on object groups the groups give.</summary>
    public List<(string Role, Guid GroupId)> ScopedFrom(IReadOnlyCollection<string> groups) =>
        [.. ScopedGroups.Where(g => UserRoles.Scoped.Contains(g.Role) && groups.Contains(g.Value, StringComparer.OrdinalIgnoreCase)).Select(g => (g.Role, g.GroupId)).Distinct()];
}

/// <summary>Active Directory's settings in the catalog. A change takes effect at the next sign-in and re-check.</summary>
public sealed class AdSettingsStore(IDbContextFactory<AppDbContext> dbFactory)
{
    private const string Key = "auth.ad";
    private AdSettings? _cached;

    public AdSettings Current
    {
        get
        {
            if (Volatile.Read(ref _cached) is { } cached)
            {
                return cached;
            }

            using var db = dbFactory.CreateDbContext();
            var value = db.Settings.AsNoTracking().FirstOrDefault(s => s.Key == Key)?.Value;
            var settings = value is null ? new AdSettings() : JsonSerializer.Deserialize<AdSettings>(value) ?? new AdSettings();
            Volatile.Write(ref _cached, settings);
            return settings;
        }
    }

    public async Task SaveAsync(AdSettings settings, CancellationToken cancellationToken)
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
    }
}

/// <summary>A directory user as read after a bind: who it is, whether it is disabled, and which of the configured groups it is in (nested ones count).</summary>
public sealed record DirectoryUser(Guid ObjectGuid, string Dn, string SamAccountName, string? UserPrincipalName, string? DisplayName, bool Disabled, IReadOnlyList<string> Groups);

/// <summary>Why a directory sign-in or lookup did not work.</summary>
public enum DirectoryFailure
{
    /// <summary>Wrong password or unknown user (AD does not tell them apart on purpose).</summary>
    Credentials,

    /// <summary>The account cannot sign in: disabled, locked, expired, password expired.</summary>
    Account,

    /// <summary>No domain controller could be reached over TLS.</summary>
    Unreachable,
}

public sealed class DirectoryException(DirectoryFailure failure, string message) : Exception(message)
{
    public DirectoryFailure Failure { get; } = failure;
}

/// <summary>Talks to the domain controllers (a fake in tests).</summary>
public interface IDirectoryClient
{
    /// <summary>Binds as the user (checking the password), reads it and its configured groups.</summary>
    Task<DirectoryUser> SignInAsync(AdSettings settings, string userName, string password, CancellationToken cancellationToken);

    /// <summary>Reads a user by its objectGUID with the lookup account; null if it is gone.</summary>
    Task<DirectoryUser?> LookupAsync(AdSettings settings, string bindName, string password, Guid objectGuid, CancellationToken cancellationToken);

    /// <summary>Connects to each DC, shows its certificate, binds (as the given account) and resolves the configured groups.</summary>
    Task<AdTestResultDto> TestAsync(AdSettings settings, string? bindName, string? password, CancellationToken cancellationToken);
}

/// <summary>
/// <see cref="IDirectoryClient"/> over <see cref="LdapClient"/>: LDAPS or StartTLS, never plain; a DC's certificate is
/// accepted when the server's trust store knows its issuer and its name fits, or when its public key is pinned. DCs are
/// tried in order (5 s each to connect); wrong credentials stop at the first DC (no password is tried twice).
/// </summary>
public sealed class LdapDirectoryClient(ILogger<LdapDirectoryClient> logger) : IDirectoryClient
{
    private const string InChain = "1.2.840.113556.1.4.1941";
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
    private static readonly string[] UserAttributes = ["objectGUID", "sAMAccountName", "userPrincipalName", "displayName", "userAccountControl"];

    public async Task<DirectoryUser> SignInAsync(AdSettings settings, string userName, string password, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var (bindName, sam, upn) = Names(userName, settings.Domain);
        await using var ldap = await ConnectAsync(settings, cancellationToken).ConfigureAwait(false);
        await BindAsync(ldap, bindName, password, cancellationToken).ConfigureAwait(false);
        var filter = upn is null
            ? LdapFilter.Equal("sAMAccountName", sam)
            : LdapFilter.Or(LdapFilter.Equal("userPrincipalName", upn), LdapFilter.Equal("sAMAccountName", sam));
        var entries = await ldap.SearchAsync(settings.SearchBase, subtree: true, LdapFilter.And(LdapFilter.Equal("objectCategory", "person"), LdapFilter.Equal("objectClass", "user"), filter),
            UserAttributes, 2, cancellationToken).ConfigureAwait(false);
        var entry = entries.FirstOrDefault(e => upn is not null && string.Equals(e.String("userPrincipalName"), upn, StringComparison.OrdinalIgnoreCase)) ?? entries.FirstOrDefault()
            ?? throw new DirectoryException(DirectoryFailure.Credentials, $"{userName} signed in, but is not found below {settings.SearchBase}: check the base DN.");
        return await ReadAsync(ldap, settings, entry, cancellationToken).ConfigureAwait(false);
    }

    public async Task<DirectoryUser?> LookupAsync(AdSettings settings, string bindName, string password, Guid objectGuid, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await using var ldap = await ConnectAsync(settings, cancellationToken).ConfigureAwait(false);
        await BindAsync(ldap, Names(bindName, settings.Domain).BindName, password, cancellationToken).ConfigureAwait(false);
        var entry = (await ldap.SearchAsync(settings.SearchBase, subtree: true, LdapFilter.Equal("objectGUID", objectGuid.ToByteArray()), UserAttributes, 1, cancellationToken)
            .ConfigureAwait(false)).FirstOrDefault();
        return entry is null ? null : await ReadAsync(ldap, settings, entry, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AdTestResultDto> TestAsync(AdSettings settings, string? bindName, string? password, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var lines = new List<string>();
        var certificates = new List<AdCertificateDto>();
        LdapClient? first = null;
        foreach (var (host, port) in settings.Targets())
        {
            AdCertificateDto? seen = null;
            try
            {
                var ldap = await LdapClient.ConnectAsync(host, port, settings.StartTls ? LdapTransport.StartTls : LdapTransport.Ldaps,
                    (certificate, errors) => Accept(settings, $"{host}:{port}", certificate, errors, out seen), ConnectTimeout, cancellationToken).ConfigureAwait(false);
                lines.Add($"{host}:{port}: TLS {(settings.StartTls ? "after StartTLS" : "(LDAPS)")}, certificate {(seen!.Trusted ? "trusted" : "pinned")}.");
                if (first is null)
                {
                    first = ldap;
                }
                else
                {
                    await ldap.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                lines.Add($"{host}:{port}: {Reason(ex, seen)}");
            }

            if (seen is not null)
            {
                certificates.Add(seen);
            }
        }

        if (first is null)
        {
            return new AdTestResultDto(false, lines, certificates);
        }

        await using (first)
        {
            if (string.IsNullOrEmpty(bindName) || string.IsNullOrEmpty(password))
            {
                lines.Add("No account to bind with: choose the lookup account, or enter a user to test.");
                return new AdTestResultDto(false, lines, certificates);
            }

            try
            {
                var (name, sam, upn) = Names(bindName, settings.Domain);
                await BindAsync(first, name, password, cancellationToken).ConfigureAwait(false);
                lines.Add($"Signed in as {name}.");
                foreach (var dn in settings.GroupDns())
                {
                    var found = await first.SearchAsync(dn, subtree: false, LdapFilter.Present("objectClass"), ["distinguishedName"], 1, cancellationToken).ConfigureAwait(false);
                    lines.Add(found.Count > 0 ? $"Group {dn}: found." : $"Group {dn}: not found.");
                }

                var entries = await first.SearchAsync(settings.SearchBase, subtree: true,
                    LdapFilter.And(LdapFilter.Equal("objectCategory", "person"), LdapFilter.Equal("objectClass", "user"),
                        upn is null ? LdapFilter.Equal("sAMAccountName", sam) : LdapFilter.Or(LdapFilter.Equal("userPrincipalName", upn), LdapFilter.Equal("sAMAccountName", sam))),
                    UserAttributes, 2, cancellationToken).ConfigureAwait(false);
                if (entries.FirstOrDefault() is { } entry)
                {
                    var user = await ReadAsync(first, settings, entry, cancellationToken).ConfigureAwait(false);
                    var role = settings.RoleFrom(user.Groups);
                    var scoped = settings.ScopedGroups.Where(g => user.Groups.Contains(g.Value, StringComparer.OrdinalIgnoreCase)).Select(g => UserRoles.Display(g.Role)).ToList();
                    lines.Add($"{user.SamAccountName} is in {(user.Groups.Count == 0 ? "none of the groups" : string.Join(", ", user.Groups))}: " +
                              $"{(role is null && scoped.Count == 0 ? "could not sign in." : $"role {UserRoles.Display(role)}{(scoped.Count == 0 ? string.Empty : $", on object groups {string.Join(", ", scoped)}")}.")}" +
                              (user.Disabled ? " The account is disabled." : string.Empty));
                }

                return new AdTestResultDto(lines.All(l => !l.Contains("not found", StringComparison.Ordinal)), lines, certificates);
            }
            catch (DirectoryException ex)
            {
                lines.Add(ex.Message);
                return new AdTestResultDto(false, lines, certificates);
            }
        }
    }

    /// <summary>The name to bind with (DOMAIN\user and user@domain as given, user alone with the domain), the sAMAccountName, and the UPN if one was given.</summary>
    internal static (string BindName, string Sam, string? Upn) Names(string userName, string domain)
    {
        var name = (userName ?? string.Empty).Trim();
        var backslash = name.IndexOf('\\', StringComparison.Ordinal);
        if (backslash > 0)
        {
            return (name, name[(backslash + 1)..], null);
        }

        var at = name.IndexOf('@', StringComparison.Ordinal);
        return at > 0 ? (name, name[..at], name) : ($"{name}@{domain}", name, $"{name}@{domain}");
    }

    private static async Task BindAsync(LdapClient ldap, string name, string password, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(password))
        {
            throw new DirectoryException(DirectoryFailure.Credentials, "A password is needed.");
        }

        try
        {
            await ldap.BindAsync(name, password, cancellationToken).ConfigureAwait(false);
        }
        catch (LdapResultException ex) when (ex.Code == LdapResultException.InvalidCredentials)
        {
            throw Bind(name, ex.Diagnostic);
        }
    }

    /// <summary>AD names the reason in its diagnostic ("… data 52e …"): only the account states are told apart, never unknown user from wrong password.</summary>
    internal static DirectoryException Bind(string name, string? diagnostic)
    {
        var data = diagnostic is null ? null : System.Text.RegularExpressions.Regex.Match(diagnostic, @"data ([0-9a-f]{3})", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Groups[1].Value;
        return data?.ToLowerInvariant() switch
        {
            "533" => new DirectoryException(DirectoryFailure.Account, $"The directory account {name} is disabled."),
            "775" => new DirectoryException(DirectoryFailure.Account, $"The directory account {name} is locked out."),
            "701" => new DirectoryException(DirectoryFailure.Account, $"The directory account {name} has expired."),
            "532" or "773" => new DirectoryException(DirectoryFailure.Account, $"The password of {name} has expired or must be changed: change it in Windows first."),
            "530" or "531" => new DirectoryException(DirectoryFailure.Account, $"The directory does not let {name} sign in at this time or from here."),
            _ => new DirectoryException(DirectoryFailure.Credentials, "Invalid user name or password."),
        };
    }

    private async Task<LdapClient> ConnectAsync(AdSettings settings, CancellationToken cancellationToken)
    {
        var failures = new List<string>();
        foreach (var (host, port) in settings.Targets())
        {
            AdCertificateDto? seen = null;
            try
            {
                return await LdapClient.ConnectAsync(host, port, settings.StartTls ? LdapTransport.StartTls : LdapTransport.Ldaps,
                    (certificate, errors) => Accept(settings, $"{host}:{port}", certificate, errors, out seen), ConnectTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                failures.Add($"{host}:{port}: {Reason(ex, seen)}");
                logger.LogWarning("Directory: {Controller}:{Port} not usable: {Reason}", host, port, Reason(ex, seen));
            }
        }

        throw new DirectoryException(DirectoryFailure.Unreachable, $"No domain controller of {settings.Domain} could be reached over TLS: {string.Join("; ", failures)}.");
    }

    private static bool Accept(AdSettings settings, string controller, X509Certificate2 certificate, SslPolicyErrors errors, out AdCertificateDto seen)
    {
        var key = KeySha256(certificate);
        var pinned = settings.PinnedKeys.Contains(key, StringComparer.OrdinalIgnoreCase);
        var trusted = errors == SslPolicyErrors.None;
        seen = new AdCertificateDto(controller, certificate.Subject, certificate.Issuer, certificate.NotAfter.ToUniversalTime(), key, trusted, pinned);
        return trusted || pinned;
    }

    /// <summary>SHA-256 of the certificate's public key (SubjectPublicKeyInfo), lower-case hex: what is pinned.</summary>
    public static string KeySha256(X509Certificate2 certificate) =>
        Convert.ToHexStringLower(SHA256.HashData((certificate ?? throw new ArgumentNullException(nameof(certificate))).PublicKey.ExportSubjectPublicKeyInfo()));

    private static string Reason(Exception ex, AdCertificateDto? seen) =>
        seen is { Trusted: false, Pinned: false }
            ? $"its certificate ({seen.Subject}, issued by {seen.Issuer}) is not trusted by this server and not pinned; pin its key {seen.KeySha256} after checking it"
            : ex switch
            {
                TimeoutException => "no connection within 5 s",
                System.Net.Sockets.SocketException s => s.Message,
                LdapResultException l => $"StartTLS refused: {l.Message}",
                System.Security.Authentication.AuthenticationException a => $"TLS failed: {a.Message}",
                IOException io => $"connection broke off: {io.Message}",
                _ => ex.Message,
            };

    private static async Task<DirectoryUser> ReadAsync(LdapClient ldap, AdSettings settings, LdapEntry entry, CancellationToken cancellationToken)
    {
        var groups = new List<string>();
        var wanted = settings.GroupDns().ToList();
        if (wanted.Count > 0)
        {
            var found = await ldap.SearchAsync(settings.SearchBase, subtree: true,
                LdapFilter.And(LdapFilter.Equal("objectClass", "group"), LdapFilter.Extensible(InChain, "member", entry.Dn),
                    LdapFilter.Or([.. wanted.Select(dn => LdapFilter.Equal("distinguishedName", dn))])),
                ["distinguishedName"], wanted.Count + 1, cancellationToken).ConfigureAwait(false);
            groups.AddRange(wanted.Where(dn => found.Any(f => string.Equals(f.Dn, dn, StringComparison.OrdinalIgnoreCase))));
        }

        var guid = entry.Bytes("objectGUID") is { Length: 16 } bytes ? new Guid(bytes) : throw new InvalidDataException($"{entry.Dn} has no objectGUID.");
        var uac = int.TryParse(entry.String("userAccountControl"), out var flags) ? flags : 0;
        return new DirectoryUser(guid, entry.Dn, entry.String("sAMAccountName") ?? entry.Dn, entry.String("userPrincipalName"), entry.String("displayName"), (uac & 2) != 0, groups);
    }
}

/// <summary>
/// Failed sign-ins per user name (any source): more than ten within 15 minutes and the name waits until the oldest
/// expires. AD's own lockout applies besides; per address, the login endpoint's rate limiter.
/// </summary>
public sealed class LoginThrottle(TimeProvider time)
{
    /// <summary>The rate limiter policy of the login endpoint (per client address).</summary>
    public const string Policy = "login";

    private const int Limit = 10;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _failures = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How long the name has to wait, or null.</summary>
    public TimeSpan? Blocked(string userName)
    {
        if (!_failures.TryGetValue(userName ?? string.Empty, out var queue))
        {
            return null;
        }

        lock (queue)
        {
            var now = time.GetUtcNow();
            while (queue.Count > 0 && now - queue.Peek() > Window)
            {
                queue.Dequeue();
            }

            return queue.Count >= Limit ? queue.Peek() + Window - now : null;
        }
    }

    public void Failed(string userName)
    {
        var queue = _failures.GetOrAdd(userName ?? string.Empty, _ => new Queue<DateTimeOffset>());
        lock (queue)
        {
            queue.Enqueue(time.GetUtcNow());
        }
    }

    public void Succeeded(string userName) => _failures.TryRemove(userName ?? string.Empty, out _);
}

/// <summary>
/// A sign-in with a directory account (spec 2026-11-22-2200, phase D): bind as the user, the role from its groups (the
/// highest; none and no role on an object group refuses), the user found by objectGUID or created (source ad), its roles
/// set again, the console's cookie issued. Without a lookup account the cookie is not renewed (it ends after 12 hours).
/// </summary>
public static class DirectorySignIn
{
    /// <summary>Whether the sign-in goes to the directory: it is on, and the name is not a local or provider user's.</summary>
    public static bool Applies(AdSettings settings, AppUser? existing) => settings.Usable && (existing is null || existing.Source == UserSources.ActiveDirectory);

    public static async Task<IResult> SignInAsync(LoginRequestDto request, HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(http);
        var services = http.RequestServices;
        var settings = services.GetRequiredService<AdSettingsStore>().Current;
        var audit = services.GetRequiredService<IAuditLog>();
        var time = services.GetRequiredService<TimeProvider>();
        var userName = request.UserName?.Trim() ?? string.Empty;

        IResult Refuse(string reason, int status, string? detail = null)
        {
            audit.Record(new AuditEntry
            {
                UserName = userName, Via = "ad", Action = "auth.sign-in", Route = "POST /api/auth/login", TargetType = "users", TargetName = userName,
                Result = AuditResults.Failed, Detail = JsonSerializer.Serialize(new { reason = detail ?? reason }), RemoteAddress = Audit.Address(http),
            });
            return Results.Problem(reason, statusCode: status);
        }

        DirectoryUser found;
        try
        {
            found = await services.GetRequiredService<IDirectoryClient>().SignInAsync(settings, userName, request.Password ?? string.Empty, http.RequestAborted).ConfigureAwait(false);
        }
        catch (DirectoryException ex)
        {
            return ex.Failure switch
            {
                DirectoryFailure.Credentials => Refuse("Invalid user name or password.", StatusCodes.Status401Unauthorized, $"directory: {ex.Message}"),
                DirectoryFailure.Account => Refuse(ex.Message, StatusCodes.Status403Forbidden),
                _ => Refuse($"The directory cannot be reached: {ex.Message}", StatusCodes.Status503ServiceUnavailable),
            };
        }

        if (found.Disabled)
        {
            return Refuse($"The directory account {found.SamAccountName} is disabled.", StatusCodes.Status403Forbidden);
        }

        var role = settings.RoleFrom(found.Groups);
        var scoped = settings.ScopedFrom(found.Groups);
        if (role is null && scoped.Count == 0)
        {
            return Refuse($"{found.SamAccountName} is not in any backdafuckup group of the directory.", StatusCodes.Status403Forbidden);
        }

        var users = services.GetRequiredService<UserManager<AppUser>>();
        var externalId = found.ObjectGuid.ToString();
        var user = await users.Users.FirstOrDefaultAsync(u => u.Source == UserSources.ActiveDirectory && u.ExternalId == externalId).ConfigureAwait(false);
        if (user is null)
        {
            var name = found.UserPrincipalName ?? $"{found.SamAccountName}@{settings.Domain}";
            if (await users.FindByNameAsync(name).ConfigureAwait(false) is { } taken)
            {
                return Refuse($"The user name {name} belongs to another account ({taken.Source}); ask an administrator to rename or delete that one.", StatusCodes.Status409Conflict);
            }

            user = new AppUser { Id = Guid.CreateVersion7(), UserName = name, Source = UserSources.ActiveDirectory, ExternalId = externalId };
            var created = await users.CreateAsync(user).ConfigureAwait(false);
            if (!created.Succeeded)
            {
                return Refuse($"{name} could not be created: {string.Join(" ", created.Errors.Select(e => e.Description))}", StatusCodes.Status409Conflict);
            }
        }

        if (await users.IsLockedOutAsync(user).ConfigureAwait(false))
        {
            return Refuse($"{user.UserName} is locked in backdafuckup.", StatusCodes.Status403Forbidden);
        }

        user.DisplayName = found.DisplayName ?? user.DisplayName;
        user.LastSignInUtc = time.GetUtcNow();
        await users.UpdateAsync(user).ConfigureAwait(false);
        await SetRoleAsync(users, user, role).ConfigureAwait(false);
        var onGroups = await OidcSignIn.SyncScopedAsync(services.GetRequiredService<AppDbContext>(), user.Id, scoped, ScopedRoleSources.Directory, time.GetUtcNow(), http.RequestAborted)
            .ConfigureAwait(false);

        // Without a lookup account nobody notices a removal from the groups: the cookie then ends after its 12 hours.
        var properties = settings.LookupCredentialId is null
            ? new AuthenticationProperties { IsPersistent = true, ExpiresUtc = time.GetUtcNow().AddHours(12), AllowRefresh = false }
            : new AuthenticationProperties { IsPersistent = true };
        await services.GetRequiredService<SignInManager<AppUser>>().SignInAsync(user, properties).ConfigureAwait(false);
        audit.Record(new AuditEntry
        {
            UserName = user.UserName ?? userName, UserId = user.Id, Role = role, Via = "ad", Action = "auth.sign-in", Route = "POST /api/auth/login", TargetType = "users",
            TargetId = user.Id.ToString(), TargetName = user.UserName, Result = AuditResults.Succeeded, RemoteAddress = Audit.Address(http),
            Detail = JsonSerializer.Serialize(new { groups = found.Groups, onGroups }),
        });
        return Results.NoContent();
    }

    /// <summary>Sets the user's global role (null: none); true if it changed.</summary>
    internal static async Task<bool> SetRoleAsync(UserManager<AppUser> users, AppUser user, string? role)
    {
        var current = (await users.GetRolesAsync(user).ConfigureAwait(false)).Where(r => UserRoles.Rank(r) >= 0).ToList();
        if (role is null ? current.Count == 0 : current.Count == 1 && current[0] == role)
        {
            return false;
        }

        await users.RemoveFromRolesAsync(user, current).ConfigureAwait(false);
        if (role is not null)
        {
            await users.AddToRoleAsync(user, role).ConfigureAwait(false);
        }

        return true;
    }
}

/// <summary>
/// Re-checks directory users every 15 minutes with the lookup account: a user who is gone, disabled or in none of the
/// groups loses its roles at once (its security stamp changes, so its cookie and tokens stop working); others get the
/// roles their groups give now. Without a lookup account it does nothing.
/// </summary>
public sealed class DirectoryRecheck(IServiceScopeFactory scopes, AdSettingsStore store, TimeProvider time, ILogger<DirectoryRecheck> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, time);
        do
        {
            try
            {
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Directory re-check failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    /// <summary>One pass over the directory users; how many lost or changed their roles.</summary>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        var settings = store.Current;
        if (!settings.Usable || settings.LookupCredentialId is not { } credentialId)
        {
            return 0;
        }

        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<AppDbContext>();
        var users = services.GetRequiredService<UserManager<AppUser>>();
        var client = services.GetRequiredService<IDirectoryClient>();
        var audit = services.GetRequiredService<IAuditLog>();
        var credential = await db.Credentials.AsNoTracking().FirstOrDefaultAsync(c => c.Id == credentialId, cancellationToken).ConfigureAwait(false);
        if (credential is null)
        {
            logger.LogWarning("Directory re-check: the lookup account {Id} no longer exists", credentialId);
            return 0;
        }

        var password = services.GetRequiredService<CredentialProtector>().Unprotect(credential.ProtectedSecret);
        var changed = 0;
        foreach (var user in await users.Users.Where(u => u.Source == UserSources.ActiveDirectory).ToListAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!Guid.TryParse(user.ExternalId, out var guid))
            {
                continue;
            }

            DirectoryUser? found;
            try
            {
                found = await client.LookupAsync(settings, credential.Username, password, guid, cancellationToken).ConfigureAwait(false);
            }
            catch (DirectoryException ex)
            {
                // The directory is not reachable or the lookup account does not work: nothing is taken away for that.
                logger.LogWarning("Directory re-check stopped: {Reason}", ex.Message);
                return changed;
            }

            var role = found is { Disabled: false } ? settings.RoleFrom(found.Groups) : null;
            var scoped = found is { Disabled: false } ? settings.ScopedFrom(found.Groups) : [];
            var before = (await db.ScopedRoleAssignments.AsNoTracking().Where(a => a.UserId == user.Id && a.Source == ScopedRoleSources.Directory)
                .Select(a => new { a.Role, a.GroupId }).ToListAsync(cancellationToken).ConfigureAwait(false)).Select(a => (a.Role, a.GroupId)).ToHashSet();
            var roleChanged = await DirectorySignIn.SetRoleAsync(users, user, role).ConfigureAwait(false);
            await OidcSignIn.SyncScopedAsync(db, user.Id, scoped, ScopedRoleSources.Directory, time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            if (!roleChanged && before.SetEquals(scoped))
            {
                continue;
            }

            changed++;
            await users.UpdateSecurityStampAsync(user).ConfigureAwait(false);
            var why = found is null ? "gone from the directory" : found.Disabled ? "disabled in the directory" : role is null && scoped.Count == 0 ? "in none of the groups" : "groups changed";
            logger.LogInformation("Directory re-check: {User} {Why}; role now {Role}", user.UserName, why, UserRoles.Display(role));
            audit.Record(new AuditEntry
            {
                UserName = "directory re-check", Via = "server", Action = "users.directory-recheck", TargetType = "users", TargetId = user.Id.ToString(), TargetName = user.UserName,
                Result = AuditResults.Succeeded, Role = role, Detail = JsonSerializer.Serialize(new { why, role, onGroups = scoped.Count }),
            });
        }

        return changed;
    }
}
