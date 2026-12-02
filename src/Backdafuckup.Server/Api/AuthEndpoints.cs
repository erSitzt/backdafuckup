using System.Security.Cryptography;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Api;

/// <summary>
/// First-run setup: while no user exists, a one-time token is written to the log and to &lt;data&gt;/setup-token.
/// Whoever has access to the server console or file system can create the first administrator with it.
/// The token stays valid until an administrator was actually created, so a rejected password does not burn it.
/// </summary>
public sealed class SetupTokenService(ServerPaths paths, ILogger<SetupTokenService> logger)
{
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _setupGate = new(1, 1);
    private string? _token;

    /// <summary>Serializes setup attempts so two concurrent requests cannot both create an administrator.</summary>
    public async Task<IDisposable> EnterSetupAsync(CancellationToken cancellationToken)
    {
        await _setupGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new GateRelease(_setupGate);
    }

    public string EnsureToken()
    {
        lock (_lock)
        {
            if (_token is not null)
            {
                return _token;
            }

            _token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            File.WriteAllText(paths.SetupTokenPath, _token);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(paths.SetupTokenPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            logger.LogWarning("No administrator exists yet. Open the web console and use the setup token {Token} (also stored in {Path}).", _token, paths.SetupTokenPath);
            return _token;
        }
    }

    public bool IsValid(string token)
    {
        lock (_lock)
        {
            return _token is not null
                && CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(_token), System.Text.Encoding.UTF8.GetBytes(token ?? string.Empty));
        }
    }

    /// <summary>Called once the first administrator exists.</summary>
    public void Invalidate()
    {
        lock (_lock)
        {
            _token = null;
            File.Delete(paths.SetupTokenPath);
        }
    }

    private sealed class GateRelease(SemaphoreSlim gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                gate.Release();
            }
        }
    }
}

public static class AuthEndpoints
{
    public const string AdministratorRole = "Administrator";

    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var setup = app.MapGroup("/api/setup").AllowAnonymous();
        setup.MapGet("/status", async (AppDbContext db, CancellationToken ct) => new SetupStatusDto(!await db.Users.AnyAsync(ct)));
        setup.MapPost("/", async (SetupRequestDto request, AppDbContext db, UserManager<AppUser> users, RoleManager<IdentityRole<Guid>> roles, SetupTokenService tokens, HttpContext http, CancellationToken ct) =>
        {
            using var gate = await tokens.EnterSetupAsync(ct);
            if (await db.Users.AnyAsync(ct))
            {
                return Results.Problem("Setup was already completed.", statusCode: StatusCodes.Status409Conflict);
            }

            if (!tokens.IsValid(request.SetupToken?.Trim() ?? string.Empty))
            {
                return Results.Problem("The setup token is invalid. It is shown in the server log and stored in the setup-token file.", statusCode: StatusCodes.Status403Forbidden);
            }

            if (!await roles.RoleExistsAsync(AdministratorRole))
            {
                await roles.CreateAsync(new IdentityRole<Guid>(AdministratorRole) { Id = Guid.CreateVersion7() });
            }

            // A rejected user name or password leaves the token valid, so the user can simply correct the input.
            var user = new AppUser { Id = Guid.CreateVersion7(), UserName = request.UserName };
            var result = await users.CreateAsync(user, request.Password);
            if (!result.Succeeded)
            {
                return Results.ValidationProblem(result.Errors.ToDictionary(e => e.Code, e => new[] { e.Description }));
            }

            await users.AddToRoleAsync(user, AdministratorRole);
            tokens.Invalidate();
            http.RequestServices.GetRequiredService<Security.IAuditLog>().Record(new Security.AuditEntry
            {
                UserName = user.UserName ?? string.Empty, UserId = user.Id, Role = AdministratorRole, Via = "console", Action = "setup.create", Route = "POST /api/setup",
                TargetType = "users", TargetId = user.Id.ToString(), TargetName = user.UserName, Result = Security.AuditResults.Succeeded,
                RemoteAddress = Security.Audit.Address(http),
            });
            return Results.NoContent();
        });

        var auth = app.MapGroup("/api/auth");
        auth.MapPost("/login", async (
            LoginRequestDto request, SignInManager<AppUser> signIn, UserManager<AppUser> users, TimeProvider time, Security.IAuditLog audit, Security.AdSettingsStore directory,
            Security.LoginThrottle throttle, HttpContext http) =>
        {
            var name = request.UserName?.Trim() ?? string.Empty;
            if (throttle.Blocked(name) is { } wait)
            {
                return Results.Problem($"Too many failed sign-ins for {name}. Try again in {Math.Max(1, Math.Ceiling(wait.TotalMinutes))} minutes.", statusCode: StatusCodes.Status429TooManyRequests);
            }

            // A name that is not a local (or provider) user's signs in with the directory, when it is set up.
            var existing = await users.FindByNameAsync(name);
            if (Security.DirectorySignIn.Applies(directory.Current, existing))
            {
                var answer = await Security.DirectorySignIn.SignInAsync(request, http);
                if (answer is IStatusCodeHttpResult { StatusCode: StatusCodes.Status204NoContent })
                {
                    throttle.Succeeded(name);
                }
                else if (answer is IStatusCodeHttpResult { StatusCode: StatusCodes.Status401Unauthorized })
                {
                    throttle.Failed(name);
                }

                return answer;
            }

            var result = await signIn.PasswordSignInAsync(request.UserName ?? string.Empty, request.Password ?? string.Empty, isPersistent: true, lockoutOnFailure: true);
            var user = existing;
            if (result.Succeeded)
            {
                throttle.Succeeded(name);
            }
            else
            {
                throttle.Failed(name);
            }

            if (result.Succeeded && user is not null)
            {
                user.LastSignInUtc = time.GetUtcNow();
                await users.UpdateAsync(user);
            }

            // Every attempt, with the reason; never the password.
            audit.Record(new Security.AuditEntry
            {
                UserName = request.UserName ?? string.Empty, UserId = user?.Id, Role = user is null ? null : Backdafuckup.Contracts.UserRoles.Highest(await users.GetRolesAsync(user)),
                Via = "console", Action = "auth.sign-in", Route = "POST /api/auth/login", TargetType = "users", TargetId = user?.Id.ToString(), TargetName = request.UserName,
                Result = result.Succeeded ? Security.AuditResults.Succeeded : Security.AuditResults.Failed,
                Detail = result.Succeeded ? null : System.Text.Json.JsonSerializer.Serialize(new { reason = result.IsLockedOut ? "locked out" : user is null ? "unknown user" : "wrong password" }),
                RemoteAddress = Security.Audit.Address(http),
            });

            return result.Succeeded ? Results.NoContent()
                : result.IsLockedOut ? Results.Problem("Too many failed attempts. Try again in 15 minutes.", statusCode: StatusCodes.Status423Locked)
                : Results.Problem("Invalid user name or password.", statusCode: StatusCodes.Status401Unauthorized);
        }).AllowAnonymous().AddEndpointFilter(async (context, next) =>
            context.HttpContext.RequestServices.GetRequiredService<Security.LoginAddressLimit>().TryAcquire(context.HttpContext)
                ? await next(context)
                : Results.StatusCode(StatusCodes.Status429TooManyRequests));
        auth.MapPost("/logout", async (SignInManager<AppUser> signIn) =>
        {
            await signIn.SignOutAsync();
            return Results.NoContent();
        });
        auth.MapGet("/me", async (HttpContext http, UserManager<AppUser> users, AppDbContext db, CancellationToken ct) =>
        {
            var user = await users.GetUserAsync(http.User);
            return user is null
                ? Results.Unauthorized()
                : Results.Ok(new CurrentUserDto(user.UserName ?? string.Empty, (await users.GetRolesAsync(user)).ToList(), await Security.ScopedRoles.OfAsync(db, user.Id, ct)));
        });
        auth.MapGet("/scope", async (HttpContext http) =>
        {
            var scope = await Security.ObjectScopeExtensions.ScopeAsync(http);
            return Results.Ok(new UserScopeDto(scope.Visible.ToDictionary(id => id, id => UserRoles.Ascending[scope.RankOn(id)], StringComparer.OrdinalIgnoreCase)));
        }).WithDescription("The VMs and computers the signed-in user's roles on object groups reach, with the highest role on each (empty with a global role of Operator or above, or without roles on groups).");
    }
}
