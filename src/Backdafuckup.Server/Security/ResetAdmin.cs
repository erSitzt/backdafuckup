using System.Security.Cryptography;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Microsoft.AspNetCore.Identity;

namespace Backdafuckup.Server.Security;

/// <summary>
/// <c>backdafuckup reset-admin &lt;name&gt;</c> on the server host (file system access to the configuration, like the setup
/// token): creates the local user, or resets its password, unlocks it and makes it an Administrator. The new password is
/// printed once. The way back in when every administrator is lost.
/// </summary>
public static class ResetAdmin
{
    public static async Task<int> RunAsync(IServiceProvider services, string name, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await using var scope = services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18)).Replace('+', '-').Replace('/', '_');
        var user = await users.FindByNameAsync(name.Trim());
        IdentityResult result;
        if (user is null)
        {
            user = new AppUser { Id = Guid.CreateVersion7(), UserName = name.Trim(), Source = UserSources.Local };
            result = await users.CreateAsync(user, password);
        }
        else if (user.Source != UserSources.Local)
        {
            Console.Error.WriteLine($"{user.UserName} signs in through {user.Source}, not with a local password; choose another name for a local administrator.");
            return 2;
        }
        else
        {
            result = await users.ResetPasswordAsync(user, await users.GeneratePasswordResetTokenAsync(user), password);
        }

        if (!result.Succeeded)
        {
            Console.Error.WriteLine($"{name} could not be reset: {string.Join(" ", result.Errors.Select(e => e.Description))}");
            return 1;
        }

        await users.SetLockoutEndDateAsync(user, null);
        await users.ResetAccessFailedCountAsync(user);
        await users.RemoveFromRolesAsync(user, [.. (await users.GetRolesAsync(user)).Where(r => UserRoles.Rank(r) >= 0)]);
        await users.AddToRoleAsync(user, UserRoles.Administrator);
        await users.UpdateSecurityStampAsync(user);
        logger.LogWarning("reset-admin on the server host: {User} is a local Administrator with a new password", user.UserName);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.AuditEvents.Add(new AuditEventEntity
        {
            TimeUtc = DateTimeOffset.UtcNow, UserId = user.Id, UserName = Environment.UserName, Via = "cli", Action = "users.reset-admin", TargetType = "users",
            TargetId = user.Id.ToString(), TargetName = user.UserName, Result = AuditResults.Succeeded, RemoteAddress = Environment.MachineName,
        });
        await db.SaveChangesAsync();
        Console.WriteLine($"{user.UserName} is a local Administrator. Its new password (shown once): {password}");
        return 0;
    }
}
