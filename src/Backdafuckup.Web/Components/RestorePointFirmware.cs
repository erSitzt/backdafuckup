using Backdafuckup.Contracts;
using Backdafuckup.Web.Services;

namespace Backdafuckup.Web.Components;

/// <summary>
/// What a VM's or computer's restore point holds of its firmware state (spec 2026-12-14-1553, F): its UEFI variables
/// and its vTPM, as the restore wizard and instant recovery show them next to the other facts of the restore point.
/// </summary>
public static class RestorePointFirmware
{
    /// <summary>The restore point's firmware is UEFI (vSphere says "efi", the others "uefi").</summary>
    public static bool IsUefi(string? firmware) =>
        string.Equals(firmware, "efi", StringComparison.OrdinalIgnoreCase)
        || string.Equals(firmware, "uefi", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The platform the restore point comes from: <paramref name="sourceKind"/> (the kind of the connection it was
    /// backed up from), else what its saved firmware state says; null when neither tells.
    /// </summary>
    public static string? Platform(RestorePointDto point, string? sourceKind)
    {
        ArgumentNullException.ThrowIfNull(point);
        return sourceKind ?? point.FirmwareState?.Kind switch
        {
            "vmware-nvram" => "VSphere",
            "xen-nvram" => "XenServer",
            "hyperv-vmgs" => "HyperV",
            _ => null,
        };
    }

    /// <summary>
    /// A UEFI VM or computer whose restore point holds no UEFI variables: the new VM starts with the target's default
    /// Secure Boot keys, and the restore turns Secure Boot off if its boot manager needs a certificate they lack. Not
    /// said of XCP-ng VMs: their older restore points carry the UEFI variables in the VM's metadata without recording
    /// it.
    /// </summary>
    public static bool StartsWithDefaults(RestorePointDto point, string? sourceKind)
    {
        ArgumentNullException.ThrowIfNull(point);
        return point.FirmwareState is { Saved: false } && IsUefi(point.Firmware)
               && (point.ObjectKind == RestorePointObjectKinds.Computer
                   || Platform(point, sourceKind) is "VSphere" or "HyperV");
    }

    /// <summary>
    /// The facts, e.g. "UEFI variables: saved (292.0 KB) · vTPM: yes, key provider kp1"; null when there is nothing
    /// to say (other restore points, a BIOS VM without vTPM, a copy on tape whose details lack them).
    /// </summary>
    public static string? Facts(RestorePointDto point, string? sourceKind)
    {
        ArgumentNullException.ThrowIfNull(point);
        if (point.FirmwareState is not { } state)
        {
            return null;
        }

        var parts = new List<string>();
        if (state.Saved)
        {
            // An encrypted VM home without a vTPM names its key provider here; with one, the vTPM does.
            var provider = state.Encrypted && !state.HasVtpm && state.KeyProvider is { } own
                ? $", key provider {own}"
                : string.Empty;
            var encrypted = state.Encrypted ? " encrypted" : string.Empty;
            parts.Add($"UEFI variables: saved{encrypted} ({Fmt.Bytes(state.SizeBytes)}){provider}");
        }
        else if (StartsWithDefaults(point, sourceKind))
        {
            parts.Add("UEFI variables: not saved");
        }

        if (state.HasVtpm)
        {
            parts.Add(state.KeyProvider is { } provider ? $"vTPM: yes, key provider {provider}" : "vTPM: yes");
        }

        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }
}
