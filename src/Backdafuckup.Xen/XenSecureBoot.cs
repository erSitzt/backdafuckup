using System.Formats.Tar;
using System.Text;
using System.Text.Json.Nodes;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;
using Backdafuckup.Xen.Xapi;

namespace Backdafuckup.Xen;

/// <summary>
/// The Secure Boot fallback on XCP-ng (spec 2026-12-14-1553, E). A VM without UEFI variables of its own starts with the pool's
/// UEFI certificates. If their db lacks the Windows UEFI CA 2023, a boot manager signed by it does not start with Secure Boot
/// on.
/// </summary>
public static class XenSecureBoot
{
    /// <summary>What the warning calls the keys such a VM starts with.</summary>
    public const string PoolDefaults = "the pool's UEFI certificates (secureboot-certs install)";

    private static readonly byte[] Ca2023 = Encoding.ASCII.GetBytes(BootManagerSigner.WindowsUefiCa2023);

    /// <summary>
    /// The certificates a new VM's UEFI variables start with: the pool's custom ones if set, else its UEFI certificates. Both
    /// are base64 of a tar archive with <c>PK.auth</c>, <c>KEK.auth</c>, <c>db.auth</c> and <c>dbx.auth</c>. Null: none.
    /// </summary>
    public static string? PoolCertificates(JsonObject? pool) =>
        pool is null ? null
        : pool.Str("custom_uefi_certificates") is { Length: > 0 } custom ? custom
        : pool.Str("uefi_certificates") is { Length: > 0 } certificates ? certificates
        : null;

    /// <summary>
    /// Whether the db of the certificates (<see cref="PoolCertificates"/>) holds the Windows UEFI CA 2023. Certificates that
    /// cannot be read count as lacking it: Secure Boot off with a warning is better than a VM that does not start.
    /// </summary>
    public static bool HoldsWindowsUefiCa2023(string? certificates)
    {
        if (string.IsNullOrEmpty(certificates))
        {
            return false;
        }

        try
        {
            using var reader = new TarReader(new MemoryStream(Convert.FromBase64String(certificates)));
            while (reader.GetNextEntry() is { } entry)
            {
                if (entry.DataStream is null || !string.Equals(Path.GetFileName(entry.Name), "db.auth", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                using var db = new MemoryStream();
                entry.DataStream.CopyTo(db);
                return db.GetBuffer().AsSpan(0, (int)db.Length).IndexOf(Ca2023) >= 0;
            }
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or IOException)
        {
            return false;
        }

        return false;
    }

    /// <summary>
    /// Whether a VM whose UEFI variables start with the pool's certificates needs Secure Boot off: its boot manager is
    /// signed by the Windows UEFI CA 2023 and the pool's db lacks it.
    /// </summary>
    public static bool NeedsSecureBootOff(JsonObject? pool, RestoreBootManager? boot) =>
        boot is { NeedsWindowsUefiCa2023: true } && !HoldsWindowsUefiCa2023(PoolCertificates(pool));

    /// <summary>
    /// For a VM made from the backed-up metadata: one with Secure Boot but without UEFI variables in <c>NVRAM</c> starts with
    /// the pool's certificates. If its boot manager needs the CA 2023 and they lack it, Secure Boot goes off, with the
    /// warning.
    /// </summary>
    public static async Task ApplyAsync(XapiSession xapi, string vmRef, JsonObject vm, string vmName, RestoreBootManager? boot, IOperationLog log,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(xapi);
        ArgumentNullException.ThrowIfNull(vm);
        ArgumentNullException.ThrowIfNull(log);
        if (boot is not { NeedsWindowsUefiCa2023: true }
            || !string.Equals(vm.Map("platform").GetValueOrDefault("secureboot"), "true", StringComparison.OrdinalIgnoreCase)
            || vm.Map("NVRAM").GetValueOrDefault("EFI-variables") is { Length: > 0 })
        {
            return;
        }

        var pool = (await xapi.GetAllRecordsAsync("pool", cancellationToken).ConfigureAwait(false)).Values.FirstOrDefault();
        if (!NeedsSecureBootOff(pool, boot))
        {
            return;
        }

        await SetPlatformAsync(xapi, vmRef, "secureboot", "false", cancellationToken).ConfigureAwait(false);
        log.Warning(SecureBootFallback.Warning(vmName, boot, PoolDefaults));
    }

    /// <summary>Sets a key of the VM's <c>platform</c> map.</summary>
    internal static async Task SetPlatformAsync(XapiSession xapi, string vmRef, string key, string value, CancellationToken cancellationToken)
    {
        await xapi.CallAsync("VM.remove_from_platform", cancellationToken, vmRef, key).ConfigureAwait(false);
        await xapi.CallAsync("VM.add_to_platform", cancellationToken, vmRef, key, value).ConfigureAwait(false);
    }
}
