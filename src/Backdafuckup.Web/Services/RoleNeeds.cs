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

    /// <summary>"Needs the Restore operator role (also on a group that holds it)", for an action on an object.</summary>
    public static string TextOn(string minimum) => $"Needs the {UserRoles.Display(minimum)} role (or it on a group that holds this)";

    /// <summary>The tooltip of an action on an object; null when allowed.</summary>
    public static string? NeedsOn(this AuthState auth, string minimum, string? nativeId) =>
        auth.CanOn(minimum, nativeId) ? null : TextOn(minimum);

    /// <summary>The tooltip of an action on several objects (a job's VMs); null when allowed.</summary>
    public static string? NeedsOnAll(this AuthState auth, string minimum, IEnumerable<string> nativeIds) =>
        auth.CanOnAll(minimum, nativeIds) ? null : $"Needs the {UserRoles.Display(minimum)} role (or it on groups that hold every VM of it)";

    /// <summary>
    /// Why a computer cannot be restored as a VM with a role on an object group: it would go into a pool or vCenter of the
    /// user's choice, which only the global role allows (its files come back through the agent instead).
    /// </summary>
    public const string ComputerAsVmText = "Restoring a computer as a VM needs the Restore operator role for everything; with it on a group, its files come back through Files and folders";

    /// <summary>The tooltip of restoring a computer as a VM (whole or instant); null when allowed.</summary>
    public static string? NeedsComputerAsVm(this AuthState auth) => auth.Can(UserRoles.RestoreOperator) ? null : ComputerAsVmText;

    /// <summary>The tooltip when the user lacks the role; null (no title) when the action is allowed.</summary>
    public static string? Needs(this AuthState auth, string minimum, string? orScoped = null) =>
        auth.Can(minimum, orScoped) ? null : Text(minimum, orScoped);
}
