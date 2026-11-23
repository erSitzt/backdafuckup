using Backdafuckup.Contracts;

namespace Backdafuckup.Web.Services;

/// <summary>
/// The tooltip of an action the signed-in user's role does not allow, in the words of <see cref="Components.RoleGate"/>:
/// for controls a RoleGate cannot wrap (menu entries, switches), which are disabled with this as their title instead.
/// </summary>
public static class RoleNeeds
{
    /// <summary>"Needs the Operator role", with "or SQL publisher on an object group" for a scoped role.</summary>
    public static string Text(string minimum, string? orScoped = null) =>
        $"Needs the {UserRoles.Display(minimum)} role{(orScoped is null ? "" : $" or {UserRoles.Display(orScoped)} on an object group")}";

    /// <summary>The tooltip when the user lacks the role; null (no title) when the action is allowed.</summary>
    public static string? Needs(this AuthState auth, string minimum, string? orScoped = null) =>
        auth.Can(minimum, orScoped) ? null : Text(minimum, orScoped);
}
