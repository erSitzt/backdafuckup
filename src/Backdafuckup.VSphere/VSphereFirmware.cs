using System.Globalization;
using System.Text;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;
using Backdafuckup.VSphere.Vim;

namespace Backdafuckup.VSphere;

/// <summary>
/// A vSphere VM's firmware state (spec 2026-12-14-1553, B): where its <c>.nvram</c> (UEFI variables: Secure Boot keys,
/// boot entries) lies, the <c>.vmx</c> lines an encrypted VM home carries its wrapped key and vTPM identity in, and reading
/// both at backup time over the datastore HTTP interface. An encrypted VM's files read as ciphertext: a restore writes them
/// back unchanged, and only the original key opens them (spikes V1, V2 and V2b).
/// </summary>
internal static class VSphereFirmware
{
    /// <summary>The <c>.vmx</c> lines an encrypted VM home needs in a new VM (spike V2b): its wrapped key and its vTPM's identity.</summary>
    public static readonly IReadOnlyList<string> VmxKeys = ["encryption.keySafe", "encryption.data", "vtpm.present", "vtpm.ekCSR", "vtpm.ekCRT"];

    /// <summary>The largest <c>.nvram</c> or <c>.vmx</c> read (they are some hundred KB).</summary>
    public const long MaxFileBytes = 16L << 20;

    /// <summary>"[ds1] app01/app01.vmx" → ("ds1", "app01/app01.vmx"); null for a name without the datastore in brackets.</summary>
    public static (string Datastore, string Path)? Split(string? datastorePath)
    {
        if (datastorePath is null || !datastorePath.StartsWith('[') || datastorePath.IndexOf(']', StringComparison.Ordinal) is not (> 1 and var end))
        {
            return null;
        }

        var path = datastorePath[(end + 1)..].TrimStart();
        return path.Length == 0 ? null : (datastorePath[1..end], path);
    }

    /// <summary>
    /// The VM's NVRAM file: <c>extraConfig["nvram"]</c> (a name in the VM's folder, or "[ds] path"), else
    /// <c>&lt;vmx name&gt;.nvram</c> next to the <c>.vmx</c>. Right after <c>CreateVM_Task</c> the option already names the
    /// file, which does not exist yet (spike V1). Null when <paramref name="vmxPath"/> is no datastore path.
    /// </summary>
    public static (string Datastore, string Path)? NvramPath(string? vmxPath, string? nvramOption)
    {
        if (Split(vmxPath) is not { } vmx)
        {
            return null;
        }

        var folder = vmx.Path.Contains('/', StringComparison.Ordinal) ? vmx.Path[..(vmx.Path.LastIndexOf('/') + 1)] : string.Empty;
        if (string.IsNullOrWhiteSpace(nvramOption))
        {
            var name = vmx.Path[(vmx.Path.LastIndexOf('/') + 1)..];
            return (vmx.Datastore, folder + (name.EndsWith(".vmx", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name) + ".nvram");
        }

        if (Split(nvramOption) is { } absolute)
        {
            return absolute;
        }

        // "/vmfs/volumes/<datastore>/folder/file.nvram": the datastore by name (a UUID there does not resolve, and the read fails).
        const string Volumes = "/vmfs/volumes/";
        if (nvramOption.StartsWith(Volumes, StringComparison.Ordinal) && nvramOption.IndexOf('/', Volumes.Length) is > 0 and var slash)
        {
            return (nvramOption[Volumes.Length..slash], nvramOption[(slash + 1)..]);
        }

        return (vmx.Datastore, folder + nvramOption.TrimStart('/'));
    }

    /// <summary>The value of an <c>extraConfig</c> option (keys compare without case, as the <c>.vmx</c> does).</summary>
    public static string? ExtraConfig(VimObject? extraConfig, string key) =>
        extraConfig?.Items.FirstOrDefault(o => string.Equals(o.Str("key"), key, StringComparison.OrdinalIgnoreCase))?.Str("value");

    /// <summary>The <see cref="VmxKeys"/> lines of a <c>.vmx</c>, in the file's order: the key as spelled there, the value between the quotes.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> ReadVmxLines(string vmx)
    {
        ArgumentNullException.ThrowIfNull(vmx);
        var lines = new List<KeyValuePair<string, string>>();
        foreach (var line in vmx.Split('\n'))
        {
            if (Parse(line) is { } pair && VmxKeys.Contains(pair.Key, StringComparer.OrdinalIgnoreCase))
            {
                lines.Add(pair);
            }
        }

        return lines;
    }

    /// <summary>
    /// <paramref name="vmx"/> without its own <c>encryption.*</c> and <c>vtpm.*</c> lines, with <paramref name="lines"/>
    /// appended as they were saved (spike V2b). Everything else stays as the file has it.
    /// </summary>
    public static string MergeVmx(string vmx, IReadOnlyList<KeyValuePair<string, string>> lines)
    {
        ArgumentNullException.ThrowIfNull(vmx);
        ArgumentNullException.ThrowIfNull(lines);
        var newline = vmx.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var kept = vmx.Split('\n').Select(l => l.TrimEnd('\r'))
            .Where(l => Parse(l) is not { } pair || !(pair.Key.StartsWith("encryption.", StringComparison.OrdinalIgnoreCase) || pair.Key.StartsWith("vtpm.", StringComparison.OrdinalIgnoreCase)))
            .ToList();
        while (kept.Count > 0 && kept[^1].Length == 0)
        {
            kept.RemoveAt(kept.Count - 1);
        }

        var text = new StringBuilder();
        foreach (var line in kept)
        {
            text.Append(line).Append(newline);
        }

        foreach (var (key, value) in lines)
        {
            text.Append(CultureInfo.InvariantCulture, $"{key} = \"{value}\"").Append(newline);
        }

        return text.ToString();
    }

    /// <summary>
    /// After the backup's snapshot: the VM's <c>.nvram</c>, and for an encrypted VM home also its key and the
    /// <see cref="VmxKeys"/> lines of its <c>.vmx</c>, read through the VM's host. Null for a BIOS VM, and when a file cannot
    /// be read: that is a warning naming host, datastore and path (Warned), never a failed backup. The log is the VM's.
    /// </summary>
    /// <param name="row">The VM's <c>config.firmware</c>, <c>config.files.vmPathName</c>, <c>config.extraConfig</c>, <c>config.keyId</c> and <c>config.hardware.device</c>.</param>
    public static async Task<(VmFirmwareState? State, bool Warned)> CaptureAsync(VSphereHypervisorSession session, VSphereVm vm, VimObjectContent row, IOperationLog log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(vm);
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(log);
        if (row.Str("config.firmware") != "efi")
        {
            return (null, false);
        }

        var hasVtpm = row["config.hardware.device"]?.Items.Any(d => d.Type == "VirtualTPM") == true;
        var keyId = row["config.keyId"];
        var provider = keyId?.Child("providerId")?.Str("id");
        var vmxPath = row.Str("config.files.vmPathName");
        if (NvramPath(vmxPath, ExtraConfig(row["config.extraConfig"], "nvram")) is not { } nvram || Split(vmxPath) is not { } vmx)
        {
            log.Warning($"vCenter names no datastore path for the configuration file of {vm.Name} ({vmxPath ?? "none"}), so its UEFI variables (Secure Boot keys, boot entries) " +
                        "are not saved with this restore point. A restore starts the VM with fresh ones.");
            return (null, true);
        }

        if (vm.HostId is null)
        {
            log.Warning($"{vm.Name} runs on no ESXi host that vCenter names, so its UEFI variables ([{nvram.Datastore}] {nvram.Path}) are not saved with this restore point. " +
                        "A restore starts the VM with fresh ones.");
            return (null, true);
        }

        var host = new ManagedObjectReference("HostSystem", vm.HostId);
        try
        {
            var content = await VSphereDatastoreHttp.GetAsync(session, host, nvram.Datastore, nvram.Path, MaxFileBytes, cancellationToken).ConfigureAwait(false);
            IReadOnlyList<KeyValuePair<string, string>>? lines = null;
            var warned = false;
            if (keyId is not null)
            {
                var text = Encoding.UTF8.GetString(await VSphereDatastoreHttp.GetAsync(session, host, vmx.Datastore, vmx.Path, MaxFileBytes, cancellationToken).ConfigureAwait(false));
                lines = ReadVmxLines(text);
                if (!lines.Any(l => l.Key.Equals("encryption.keySafe", StringComparison.OrdinalIgnoreCase)))
                {
                    warned = true;
                    log.Warning($"The VM home of {vm.Name} is encrypted, but [{vmx.Datastore}] {vmx.Path} holds no encryption.keySafe line. A restore cannot open its saved UEFI variables " +
                                "with the original key and gives the VM fresh ones" + (hasVtpm ? " and a new, empty vTPM." : "."));
                }
            }

            log.Info($"UEFI variables (Secure Boot keys, boot entries) saved from [{nvram.Datastore}] {nvram.Path} ({Size(content.LongLength)}), " +
                     (keyId is null ? "not encrypted." : $"encrypted by key provider {provider ?? "(unnamed)"}, with the .vmx lines {string.Join(", ", lines!.Select(l => l.Key))}.") +
                     (hasVtpm ? " The VM has a vTPM; its contents are in that file." : string.Empty));
            return (new VmFirmwareState
            {
                Kind = VmFirmwareKinds.VmwareNvram,
                Content = content,
                Encrypted = keyId is not null,
                KeyProviderId = provider,
                KeyId = keyId?.Str("keyId"),
                VmxLines = lines,
                HasVtpm = hasVtpm,
            }, warned);
        }
        catch (IOException ex)
        {
            log.Warning($"The UEFI variables (Secure Boot keys, boot entries) of {vm.Name} are not saved with this restore point: {ex.Message} A restore starts the VM with fresh ones.");
            return (null, true);
        }
    }

    /// <summary>A file's size for the log: bytes up to 10 KB, else KB.</summary>
    public static string Size(long bytes) => bytes < 10 * 1024
        ? bytes.ToString("N0", CultureInfo.InvariantCulture) + " bytes"
        : (bytes / 1024.0).ToString("0", CultureInfo.InvariantCulture) + " KB";

    /// <summary>A <c>.vmx</c> line <c>key = "value"</c> as key and the value between the quotes; null for other lines.</summary>
    private static KeyValuePair<string, string>? Parse(string line)
    {
        var equals = line.IndexOf('=', StringComparison.Ordinal);
        if (equals <= 0)
        {
            return null;
        }

        var key = line[..equals].Trim();
        var value = line[(equals + 1)..].Trim();
        if (key.Length == 0 || key.StartsWith('#'))
        {
            return null;
        }

        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            value = value[1..^1];
        }

        return new KeyValuePair<string, string>(key, value);
    }
}
