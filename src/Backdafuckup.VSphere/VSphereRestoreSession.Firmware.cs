using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;
using Backdafuckup.VSphere.Vim;

namespace Backdafuckup.VSphere;

/// <summary>What a restore did with the restore point's firmware state (UEFI variables, vTPM) of a vSphere VM.</summary>
internal enum VSphereFirmwareOutcome
{
    /// <summary>The restore point holds none: older restore points, BIOS VMs, computers, a read that failed at the backup.</summary>
    NotSaved,

    /// <summary>The backed-up <c>.nvram</c> is the new VM's (an unencrypted VM home; spike V1).</summary>
    Restored,

    /// <summary>The VM home is encrypted with the original key again, with the backed-up <c>.nvram</c> and vTPM (path 1; spike V2b).</summary>
    RestoredEncrypted,

    /// <summary>A new, empty vTPM and a VM home encrypted with a new key: fresh UEFI variables (path 2).</summary>
    NewVtpm,

    /// <summary>Saved, but not applied (no key, no privileges, a failed upload): fresh UEFI variables.</summary>
    Fresh,
}

/// <summary>
/// The firmware state of a restore (spec 2026-12-14-1553, B), between <c>CreateVM_Task</c> and the first power-on:
/// <list type="bullet">
/// <item>An unencrypted VM home: the backed-up <c>.nvram</c> is uploaded under the name the new VM's
/// <c>extraConfig["nvram"]</c> gives (spike V1).</item>
/// <item>An encrypted VM home, path 1 (spike V2b): the VM is unregistered, its <c>.vmx</c> gets the backed-up
/// <c>encryption.*</c> and <c>vtpm.*</c> lines, the encrypted <c>.nvram</c> goes beside it, and the VM is registered again
/// in the same folder, pool and host. vCenter opens it with the original key from the key provider; the disks stay
/// unencrypted. If the key provider cannot serve the key, the VM registers locked: the plain <c>.vmx</c> goes back.</item>
/// <item>Path 2: a new, empty vTPM, the VM home encrypted by the original key provider if vCenter still lists it, else by
/// the default one. TPM contents are lost.</item>
/// </list>
/// Without the Cryptographer privileges for a path, it is left out with a warning.
/// </summary>
internal sealed partial class VSphereRestoreSession
{
    /// <summary>What became of the restore point's firmware state; set by <see cref="CreateVmAsync"/>.</summary>
    internal VSphereFirmwareOutcome FirmwareOutcome { get; private set; }

    /// <summary>
    /// The new VM starts with fresh UEFI variables (the ESXi defaults, which lack a Secure Boot certificate the backed-up VM
    /// may have added): no firmware state in the restore point, or one that could not be applied. The Secure Boot fallback
    /// (spec 2026-12-14-1553, E) decides from this, before the first power-on, whether Secure Boot must go off.
    /// </summary>
    internal bool FreshUefiVariables => FirmwareOutcome is not (VSphereFirmwareOutcome.Restored or VSphereFirmwareOutcome.RestoredEncrypted);

    /// <summary>Where the new VM's files are, and the host that serves them over HTTP.</summary>
    private sealed record VmFiles(ManagedObjectReference Host, string HostName, string VmxDatastore, string VmxPath, string NvramDatastore, string NvramPath)
    {
        public string Vmx => $"[{VmxDatastore}] {VmxPath}";

        public string Nvram => $"[{NvramDatastore}] {NvramPath}";
    }

    private async Task RestoreFirmwareAsync(VSphereConfig config, ManagedObjectReference folder, ManagedObjectReference pool, CancellationToken cancellationToken)
    {
        FirmwareOutcome = VSphereFirmwareOutcome.NotSaved;
        if (config.Firmware != "efi")
        {
            return;
        }

        if (config.FirmwareState is not { Kind: VmFirmwareKinds.VmwareNvram } state)
        {
            if (_plan.Machine is null)
            {
                _log.Info("The restore point holds no UEFI variables (it is older than their backup, or they could not be read then): " +
                          $"{_plan.VmName} starts with fresh ones, the ESXi defaults.");
                if (_plan.Manifest.Vm.HasVtpm)
                {
                    _log.Warning($"{_plan.Manifest.Vm.Name} had a vTPM, but the restore point holds neither its UEFI variables nor its key: {_plan.VmName} comes back " +
                                 "without a vTPM. BitLocker in the guest may ask for its recovery key at the first start.");
                }
            }

            return;
        }

        if (await VmFilesAsync(cancellationToken).ConfigureAwait(false) is not { } files)
        {
            FirmwareOutcome = VSphereFirmwareOutcome.Fresh;
            _log.Warning($"vCenter {Vim.Endpoint} names no datastore path or host for the files of {_plan.VmName}, so its UEFI variables cannot be written back: " +
                         "it starts with fresh ones, the ESXi defaults.");
            return;
        }

        if (!state.Encrypted)
        {
            await UploadNvramAsync(state, files, cancellationToken).ConfigureAwait(false);
            return;
        }

        string reason;
        if (state.VmxLines?.Any(l => l.Key.Equals("encryption.keySafe", StringComparison.OrdinalIgnoreCase)) != true)
        {
            reason = "the restore point holds no wrapped key (encryption.keySafe) for its VM home";
        }
        else if (await MissingPrivilegesAsync(folder, ["Cryptographer.RegisterVM", "VirtualMachine.Inventory.Register", "VirtualMachine.Inventory.Unregister"], cancellationToken)
                     .ConfigureAwait(false) is { Count: > 0 } missing)
        {
            reason = $"the account lacks {string.Join(", ", missing)} on VM folder {(await NamesAsync([folder], cancellationToken).ConfigureAwait(false))[0]}, " +
                     "which registering an encrypted VM anew needs";
        }
        else if (await OriginalKeyAsync(state, files, folder, pool, cancellationToken).ConfigureAwait(false) is { } failed)
        {
            reason = failed;
        }
        else
        {
            FirmwareOutcome = VSphereFirmwareOutcome.RestoredEncrypted;
            return;
        }

        await NewVtpmAsync(state, reason, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Secure Boot was turned off by the fallback (spec 2026-12-14-1553, E).</summary>
    internal bool SecureBootTurnedOff { get; private set; }

    /// <summary>
    /// The Secure Boot fallback (spec 2026-12-14-1553, E): a VM that starts with the ESXi default UEFI variables, whose
    /// Secure Boot keys lack the Windows UEFI CA 2023, cannot start a boot manager signed by it. Secure Boot goes off, with
    /// a warning that says how to turn it on again.
    /// </summary>
    private async Task SecureBootFallbackAsync(VSphereConfig config, CancellationToken cancellationToken)
    {
        if (config.EfiSecureBoot != true || !FreshUefiVariables || _plan.BootManager is not { NeedsWindowsUefiCa2023: true } boot)
        {
            return;
        }

        var spec = VimXml.E("spec", VimXml.E("bootOptions", VimXml.E("efiSecureBootEnabled", "false")));
        try
        {
            await Vim.WaitForTaskAsync(await Vim.StartTaskAsync("ReconfigVM_Task", _vm!, cancellationToken, spec).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is VimFaultException or VimTaskException)
        {
            _log.Warning($"{_plan.VmName} starts with the default Secure Boot keys of a new ESXi VM, which lack the {BootManagerSigner.WindowsUefiCa2023} its boot manager " +
                         $"{boot.Path} is signed by, and vCenter {Vim.Endpoint} refused to turn Secure Boot off ({ex.Message}): with Secure Boot on it will not start. " +
                         $"Turn Secure Boot off in its VM options before starting it; see {SecureBootFallback.ManualSection}.");
            return;
        }

        SecureBootTurnedOff = true;
        _log.Warning(SecureBootFallback.Warning(_plan.VmName, boot, "the default Secure Boot keys of a new ESXi VM"));
    }

    /// <summary>
    /// A VM whose restore point holds no UEFI variables (or a computer's) starts with the ESXi defaults for sure: if its boot
    /// manager needs the Windows UEFI CA 2023, it is created with Secure Boot off (no reconfigure, no privilege of its own).
    /// </summary>
    private VSphereConfig SecureBootOffAtCreation(VSphereConfig config)
    {
        if (config.Firmware != "efi" || config.EfiSecureBoot != true || config.FirmwareState is { Kind: VmFirmwareKinds.VmwareNvram }
            || _plan.BootManager is not { NeedsWindowsUefiCa2023: true } boot)
        {
            return config;
        }

        SecureBootTurnedOff = true;
        _log.Warning(SecureBootFallback.Warning(_plan.VmName, boot, "the default Secure Boot keys of a new ESXi VM"));
        return config with { EfiSecureBoot = null };
    }

    /// <summary>The new VM's <c>.vmx</c> and <c>.nvram</c> (<c>extraConfig["nvram"]</c>, spike V1) and its host; null if vCenter names none.</summary>
    private async Task<VmFiles?> VmFilesAsync(CancellationToken cancellationToken)
    {
        var row = (await Vim.RetrievePropertiesAsync([_vm!], ["config.files.vmPathName", "config.extraConfig", "runtime.host"], cancellationToken).ConfigureAwait(false)).FirstOrDefault();
        var vmxPath = row?.Str("config.files.vmPathName");
        if (row?["runtime.host"]?.AsRef() is not { } host || VSphereFirmware.Split(vmxPath) is not { } vmx
            || VSphereFirmware.NvramPath(vmxPath, VSphereFirmware.ExtraConfig(row["config.extraConfig"], "nvram")) is not { } nvram)
        {
            return null;
        }

        var hostName = (await NamesAsync([host], cancellationToken).ConfigureAwait(false))[0];
        return new VmFiles(host, hostName, vmx.Datastore, vmx.Path, nvram.Datastore, nvram.Path);
    }

    /// <summary>An unencrypted VM home: the backed-up <c>.nvram</c> under the new VM's NVRAM name (spike V1).</summary>
    private async Task UploadNvramAsync(VmFirmwareState state, VmFiles files, CancellationToken cancellationToken)
    {
        try
        {
            await PutAsync(files, files.NvramDatastore, files.NvramPath, state.Content, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsVsphereFailure(ex))
        {
            FirmwareOutcome = VSphereFirmwareOutcome.Fresh;
            _log.Warning($"The backed-up UEFI variables could not be written to {files.Nvram} through ESXi host {files.HostName}: {ex.Message} " +
                         $"{_plan.VmName} starts with fresh ones, the ESXi defaults: its boot entries are the defaults, and a Secure Boot certificate the VM had added is missing.");
            return;
        }

        FirmwareOutcome = VSphereFirmwareOutcome.Restored;
        _log.Info($"UEFI variables (Secure Boot keys, boot entries) restored: {files.Nvram} ({VSphereFirmware.Size(state.Content.LongLength)}) written through ESXi host {files.HostName}.");
    }

    /// <summary>
    /// Path 1 (spike V2b): the VM registered again with the backed-up encryption and vTPM lines and its encrypted
    /// <c>.nvram</c>. Null when vCenter opened it with the original key; else why not, with the VM back as it was created.
    /// </summary>
    private async Task<string?> OriginalKeyAsync(VmFirmwareState state, VmFiles files, ManagedObjectReference folder, ManagedObjectReference pool, CancellationToken cancellationToken)
    {
        var provider = state.KeyProviderId ?? "(unnamed)";
        try
        {
            await UnregisterAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsVsphereFailure(ex))
        {
            return $"vCenter could not unregister it to apply the original key ({ex.Message})";
        }

        byte[]? plain = null;
        var vmxWritten = false;
        var nvramWritten = false;
        string? failure = null;
        try
        {
            plain = await VSphereDatastoreHttp.GetAsync(_owner, files.Host, files.VmxDatastore, files.VmxPath, VSphereFirmware.MaxFileBytes, cancellationToken).ConfigureAwait(false);
            var merged = Encoding.UTF8.GetBytes(VSphereFirmware.MergeVmx(Encoding.UTF8.GetString(plain), state.VmxLines!));
            vmxWritten = true;
            await PutAsync(files, files.VmxDatastore, files.VmxPath, merged, cancellationToken).ConfigureAwait(false);
            nvramWritten = true;
            await PutAsync(files, files.NvramDatastore, files.NvramPath, state.Content, cancellationToken).ConfigureAwait(false);
            var vm = await RegisterAsync(folder, pool, files, cancellationToken).ConfigureAwait(false);
            var row = (await Vim.RetrievePropertiesAsync([vm], ["runtime.cryptoState", "runtime.question"], cancellationToken).ConfigureAwait(false)).FirstOrDefault();
            await AnswerMovedAsync(vm, row?["runtime.question"], cancellationToken).ConfigureAwait(false);
            if (row?.Str("runtime.cryptoState") == "locked")
            {
                failure = $"key provider {provider} could not serve the key of its VM home: vCenter registered the VM locked";
            }
        }
        catch (Exception ex) when (IsVsphereFailure(ex))
        {
            failure = $"registering it with the original key failed ({ex.Message})";
        }

        if (failure is not null)
        {
            await RevertToPlainAsync(files, vmxWritten ? plain : null, nvramWritten, folder, pool, cancellationToken).ConfigureAwait(false);
            return failure;
        }

        _log.Info($"UEFI variables (Secure Boot keys, boot entries) restored with the original key: the VM home of {_plan.VmName} is encrypted by key provider {provider} again, " +
                  $"{(state.HasVtpm ? "and its vTPM keeps its contents " : string.Empty)}({files.Nvram}, {VSphereFirmware.Size(state.Content.LongLength)}; " +
                  $"the .vmx lines {string.Join(", ", state.VmxLines!.Select(l => l.Key))}). Its disks are restored unencrypted.");
        return null;
    }

    /// <summary>
    /// Undoes path 1: unregisters the VM if it is registered, puts the plain <c>.vmx</c> back (when it was replaced),
    /// removes the uploaded encrypted <c>.nvram</c>, and registers the VM again. Throws when the VM cannot be registered.
    /// </summary>
    private async Task RevertToPlainAsync(VmFiles files, byte[]? plain, bool nvramWritten, ManagedObjectReference folder, ManagedObjectReference pool, CancellationToken cancellationToken)
    {
        try
        {
            if (_vm is not null)
            {
                await UnregisterAsync(cancellationToken).ConfigureAwait(false);
            }

            if (plain is not null)
            {
                await PutAsync(files, files.VmxDatastore, files.VmxPath, plain, cancellationToken).ConfigureAwait(false);
            }

            if (nvramWritten)
            {
                await DeleteDatastoreFileAsync(files.Nvram, cancellationToken).ConfigureAwait(false);
            }

            var vm = await RegisterAsync(folder, pool, files, cancellationToken).ConfigureAwait(false);
            var row = (await Vim.RetrievePropertiesAsync([vm], ["runtime.question"], cancellationToken).ConfigureAwait(false)).FirstOrDefault();
            await AnswerMovedAsync(vm, row?["runtime.question"], cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsVsphereFailure(ex))
        {
            throw new InvalidOperationException($"{_plan.VmName} could not be registered again from {files.Vmx} after its original key could not be applied: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Path 2: a new, empty vTPM and the VM home encrypted by the original key provider, or the default one when vCenter
    /// no longer lists it. A native key provider takes an empty key id; another needs a key from <c>GenerateKey</c>.
    /// </summary>
    private async Task NewVtpmAsync(VmFirmwareState state, string reason, CancellationToken cancellationToken)
    {
        FirmwareOutcome = VSphereFirmwareOutcome.Fresh;
        var vm = _vm!;
        if (!state.HasVtpm)
        {
            _log.Warning($"The UEFI variables were saved encrypted with the VM home, and {reason}: {_plan.VmName} starts unencrypted with fresh UEFI variables, the ESXi defaults.");
            return;
        }

        if (await MissingPrivilegesAsync(vm, ["Cryptographer.Encrypt"], cancellationToken).ConfigureAwait(false) is { Count: > 0 } missing)
        {
            _log.Warning($"The backed-up VM had a vTPM with its VM home encrypted, and {reason}. {_plan.VmName} gets no vTPM and stays unencrypted: the account lacks " +
                         $"{string.Join(", ", missing)} on it. It starts with fresh UEFI variables; BitLocker may ask for its recovery key, and Windows 11 needs a TPM.");
            return;
        }

        var (chosen, problem) = await KeyProviderAsync(state.KeyProviderId, cancellationToken).ConfigureAwait(false);
        if (chosen is not { } provider)
        {
            _log.Warning($"The backed-up VM had a vTPM with its VM home encrypted, and {reason}. {_plan.VmName} gets no vTPM and stays unencrypted: {problem} " +
                         "It starts with fresh UEFI variables; BitLocker may ask for its recovery key, and Windows 11 needs a TPM.");
            return;
        }

        try
        {
            var keyId = provider.Native
                // GenerateKey refuses a native key provider; an empty key id lets vCenter make the key (spike V2).
                ? CryptoKeyId(string.Empty, provider.Id)
                : await GenerateKeyAsync(provider.Id, cancellationToken).ConfigureAwait(false);
            var spec = VimXml.E(
                "spec",
                VimXml.E("deviceChange", VimXml.E("operation", "add"), VimXml.Typed("device", "VirtualTPM", VimXml.E("key", -1))),
                VimXml.Typed("crypto", "CryptoSpecEncrypt", keyId));
            await Vim.WaitForTaskAsync(await Vim.StartTaskAsync("ReconfigVM_Task", vm, cancellationToken, spec).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsVsphereFailure(ex))
        {
            _log.Warning($"The backed-up VM had a vTPM with its VM home encrypted, and {reason}. Adding a new vTPM with key provider {provider.Id} failed ({ex.Message}): " +
                         $"{_plan.VmName} has no vTPM and stays unencrypted. It starts with fresh UEFI variables; BitLocker may ask for its recovery key, and Windows 11 needs a TPM.");
            return;
        }

        FirmwareOutcome = VSphereFirmwareOutcome.NewVtpm;
        var which = provider.Id == state.KeyProviderId ? $"key provider {provider.Id}, as before"
            : $"the default key provider {provider.Id} (vCenter no longer lists the original {state.KeyProviderId ?? "(unnamed)"})";
        _log.Warning($"The backed-up VM had a vTPM with its VM home encrypted, and {reason}. {_plan.VmName} gets a new, empty vTPM, its VM home encrypted by {which}. " +
                     "What the old vTPM held is lost: BitLocker may ask for its recovery key at the first start, and keys bound to the TPM (Windows Hello, certificates) " +
                     "must be set up again. It starts with fresh UEFI variables, the ESXi defaults.");
    }

    /// <summary>The original key provider if vCenter lists it, else the default one; with why there is none.</summary>
    private async Task<((string Id, bool Native)? Provider, string? Problem)> KeyProviderAsync(string? original, CancellationToken cancellationToken)
    {
        if (Vim.Content.CryptoManager is not { } manager)
        {
            return (null, $"vCenter {Vim.Endpoint} offers no key management.");
        }

        VimObject? answer;
        try
        {
            answer = await Vim.InvokeAsync("ListKmsClusters", manager, cancellationToken).ConfigureAwait(false);
        }
        catch (VimFaultException ex)
        {
            return (null, $"vCenter {Vim.Endpoint} did not list its key providers ({ex.FaultMessage}).");
        }

        var providers = answer?.Element.Parent?.Elements(VimXml.Ns + "returnval").Select(e => new VimObject(e)).ToList() ?? [];
        var chosen = providers.FirstOrDefault(p => original is not null && p.Child("clusterId")?.Str("id") == original) ?? providers.FirstOrDefault(p => p.Bool("useAsDefault") == true);
        return chosen?.Child("clusterId")?.Str("id") is { Length: > 0 } id
            ? ((id, chosen.Str("managementType") == "nativeProvider"), null)
            : (null, $"vCenter {Vim.Endpoint} lists neither key provider {original ?? "(unnamed)"} nor a default key provider.");
    }

    /// <summary>A new key from a key provider that is not native (<c>CryptoManagerKmip.GenerateKey</c>).</summary>
    private async Task<XElement> GenerateKeyAsync(string provider, CancellationToken cancellationToken)
    {
        var result = await Vim.InvokeAsync("GenerateKey", Vim.Content.CryptoManager!, cancellationToken, VimXml.E("keyProvider", VimXml.E("id", provider))).ConfigureAwait(false);
        if (result?.Bool("success") != true || result.Child("keyId") is not { } keyId || keyId.Str("keyId") is not { Length: > 0 } key)
        {
            throw new InvalidDataException($"key provider {provider} generated no key ({result?.Str("reason") ?? "no answer"})");
        }

        return CryptoKeyId(key, keyId.Child("providerId")?.Str("id") ?? provider);
    }

    private static XElement CryptoKeyId(string keyId, string provider) =>
        VimXml.E("cryptoKeyId", VimXml.E("keyId", keyId), VimXml.E("providerId", VimXml.E("id", provider)));

    /// <summary>
    /// The privileges of <paramref name="wanted"/> the account lacks on <paramref name="entity"/>
    /// (<c>AuthorizationManager.HasPrivilegeOnEntities</c> for this session, as the managed proxies check theirs); none when
    /// vCenter cannot tell, so it decides itself.
    /// </summary>
    private async Task<IReadOnlyList<string>> MissingPrivilegesAsync(ManagedObjectReference entity, IReadOnlyList<string> wanted, CancellationToken cancellationToken)
    {
        if (Vim.Content.AuthorizationManager is not { } authorization)
        {
            return [];
        }

        try
        {
            var session = (await Vim.RetrievePropertiesAsync([Vim.Content.SessionManager], ["currentSession"], cancellationToken).ConfigureAwait(false))
                .FirstOrDefault()?["currentSession"]?.Str("key");
            if (session is null)
            {
                return [];
            }

            var answer = await Vim.InvokeAsync("HasPrivilegeOnEntities", authorization, cancellationToken,
                VimXml.Ref("entity", entity), VimXml.E("sessionId", session), wanted.Select(p => VimXml.E("privId", p))).ConfigureAwait(false);
            var granted = (answer?.Element.Parent?.Elements(VimXml.Ns + "returnval").Select(e => new VimObject(e)) ?? [])
                .Where(e => e.Ref("entity")?.Value == entity.Value)
                .SelectMany(e => e.Children("privAvailability"))
                .Where(p => p.Bool("isGranted") == true)
                .Select(p => p.Str("privId"))
                .ToHashSet(StringComparer.Ordinal);
            return [.. wanted.Where(p => !granted.Contains(p))];
        }
        catch (VimFaultException ex)
        {
            _log.Info($"vCenter {Vim.Endpoint} did not say whether the account has {string.Join(", ", wanted)} ({ex.FaultMessage}); the restore tries, and vCenter decides.");
            return [];
        }
    }

    private async Task UnregisterAsync(CancellationToken cancellationToken)
    {
        await Vim.InvokeAsync("UnregisterVM", _vm!, cancellationToken).ConfigureAwait(false);
        // Not registered: a failed restore from here on deletes the disk files, as before the VM existed.
        _vm = null;
    }

    /// <summary>Registers the VM's <c>.vmx</c> in the folder, pool and host it was created in, and records its new id.</summary>
    private async Task<ManagedObjectReference> RegisterAsync(ManagedObjectReference folder, ManagedObjectReference pool, VmFiles files, CancellationToken cancellationToken)
    {
        var task = await Vim.StartTaskAsync("RegisterVM_Task", folder, cancellationToken,
            VimXml.E("path", files.Vmx), VimXml.E("name", _plan.VmName), VimXml.E("asTemplate", "false"), VimXml.Ref("pool", pool), VimXml.Ref("host", files.Host)).ConfigureAwait(false);
        var vm = (await Vim.WaitForTaskAsync(task, cancellationToken).ConfigureAwait(false))?.AsRef()
                 ?? throw new InvalidDataException($"vCenter {Vim.Endpoint}: RegisterVM_Task for {files.Vmx} returned no VM.");
        _vm = vm;
        await _ledger.UpdateAsync(_vmArtifact!.Value, ArtifactState.Active, vm.Value, cancellationToken).ConfigureAwait(false);
        return vm;
    }

    /// <summary>
    /// vCenter asks whether a VM registered from files was moved or copied: "moved". The files are where CreateVM_Task put them,
    /// with the BIOS UUID and MAC addresses the restore chose (the original ones for a restore to the original location);
    /// "copied" would replace them with new ones.
    /// </summary>
    private async Task AnswerMovedAsync(ManagedObjectReference vm, VimObject? question, CancellationToken cancellationToken)
    {
        if (question?.Str("id") is not { } id)
        {
            return;
        }

        var text = question.Str("text") ?? string.Empty;
        var choices = question.Child("choice")?.Children("choiceInfo").ToList() ?? [];
        var moved = choices.FirstOrDefault(c => new[] { c.Str("key"), c.Str("label"), c.Str("summary") }.Any(t => t is not null && MovedChoice().IsMatch(t)));
        var uuidQuestion = question.Child("message")?.Str("id")?.StartsWith("msg.uuid.altered", StringComparison.Ordinal) == true
                           || text.Contains("moved or copied", StringComparison.OrdinalIgnoreCase) || text.Contains("msg.uuid.altered", StringComparison.Ordinal);
        if (!uuidQuestion || moved?.Str("key") is not { } key)
        {
            _log.Warning($"{_plan.VmName} waits on a question in vCenter: \"{text.Trim()}\" Answer it in vCenter before starting the VM.");
            return;
        }

        await Vim.InvokeAsync("AnswerVM", vm, cancellationToken, VimXml.E("questionId", id), VimXml.E("answerChoice", key)).ConfigureAwait(false);
        _log.Info($"vCenter asked whether {_plan.VmName} was moved or copied; answered \"{moved.Str("summary") ?? moved.Str("label") ?? key}\" (it keeps the BIOS UUID and MAC addresses the restore gave it).");
    }

    [GeneratedRegex("mov(e|ed)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MovedChoice();

    private async Task PutAsync(VmFiles files, string datastore, string path, byte[] content, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream(content, writable: false);
        await VSphereDatastoreHttp.PutAsync(_owner, files.Host, datastore, path, stream, content.LongLength, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes a file this restore wrote to the VM's folder (a file that is gone already is fine).</summary>
    private async Task DeleteDatastoreFileAsync(string name, CancellationToken cancellationToken)
    {
        var manager = Vim.Content.FileManager ?? throw new InvalidOperationException($"vCenter {Vim.Endpoint} has no FileManager.");
        var datacenter = _created.FirstOrDefault()?.Datacenter ?? throw new InvalidOperationException($"No datacenter is known for {name}.");
        try
        {
            await Vim.WaitForTaskAsync(await Vim.StartTaskAsync("DeleteDatastoreFile_Task", manager, cancellationToken, VimXml.E("name", name), VimXml.Ref("datacenter", datacenter))
                .ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        }
        catch (VimTaskException ex) when (ex.FaultType == "FileNotFound")
        {
        }
    }

    /// <summary>What a vSphere call or a datastore transfer throws when vCenter or the host refuses or cannot be reached.</summary>
    private static bool IsVsphereFailure(Exception ex) =>
        ex is IOException or VimFaultException or VimTaskException or InvalidDataException or InvalidOperationException or HttpRequestException
            or System.Security.Cryptography.CryptographicException;
}
