using System.Globalization;
using Backdafuckup.Core.HyperV;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;

namespace Backdafuckup.HyperV;

/// <summary>
/// The Secure Boot fallback on Hyper-V (spec 2026-12-14-1553, E). A VM that gets no backed-up guest state starts with the
/// host's Secure Boot template. The templates of Windows Server 2025 hold the Windows UEFI CA 2023 (spike H6). Older hosts
/// are taken to lack it, so a boot manager signed by it would not start with Secure Boot on.
/// </summary>
public static class HyperVSecureBoot
{
    /// <summary>The build of Windows Server 2025, the first whose Secure Boot templates hold the Windows UEFI CA 2023.</summary>
    public const int FirstBuildWithCa2023 = 26100;

    /// <summary>Whether the Secure Boot templates of a host with this Windows version (e.g. "10.0.26100") hold the Windows UEFI CA 2023.</summary>
    public static bool TemplateHoldsWindowsUefiCa2023(string? osVersion) =>
        osVersion?.Split('.') is { Length: >= 3 } parts && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var build) && build >= FirstBuildWithCa2023;

    /// <summary>
    /// The definition of a VM that starts with the host's template: Secure Boot off, with the warning, when its boot manager
    /// needs the CA 2023 and the host's template lacks it; otherwise unchanged.
    /// </summary>
    public static HyperVVmDefinition Apply(HyperVVmDefinition definition, HyperVHostFacts host, RestoreBootManager? boot, IOperationLog log)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(log);
        if (definition.Generation != 2 || !definition.SecureBoot || boot is not { NeedsWindowsUefiCa2023: true } || TemplateHoldsWindowsUefiCa2023(host.OsVersion))
        {
            return definition;
        }

        log.Warning(SecureBootFallback.Warning(definition.Name, boot,
            $"the Secure Boot templates of {host.ComputerName} (Windows {host.OsVersion}, older than Windows Server 2025)"));
        return definition with { SecureBoot = false };
    }
}
