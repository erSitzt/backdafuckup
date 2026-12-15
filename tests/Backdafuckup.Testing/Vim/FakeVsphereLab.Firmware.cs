using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Backdafuckup.Testing.Vim;

/// <summary>
/// VM files and encryption in the fake lab, as spikes V1, V2 and V2b saw them on vCenter 7.0.3 (spec 2026-12-14-1553):
/// every VM has a <c>.vmx</c> and an <c>.nvram</c> in <see cref="DatastoreFiles"/>, readable and writable through the
/// host's <c>/folder</c>; <c>extraConfig["nvram"]</c> names the NVRAM file. Key providers (a native one by default),
/// encrypted VM homes (<c>config.keyId</c>, the <c>.vmx</c> lines <c>encryption.*</c> and <c>vtpm.*</c>, an <c>.nvram</c> that
/// reads as ciphertext), <c>RegisterVM_Task</c> that reads the <c>.vmx</c> (locked when the key is unavailable),
/// <c>CryptoSpecEncrypt</c> with a vTPM on <c>ReconfigVM_Task</c>, <c>GenerateKey</c> and <c>ListKmsClusters</c>; the
/// Cryptographer privileges follow <see cref="MissingPrivileges"/>.
/// </summary>
public sealed partial class FakeVsphereLab
{
    /// <summary>The first bytes of an encrypted VM's <c>.nvram</c> as the datastore serves it.</summary>
    public static readonly byte[] EncryptedHeader = "ENCOBJBE"u8.ToArray();

    private readonly Dictionary<string, (IReadOnlyList<(string Path, XElement Value)> Properties, List<XElement> Devices)> _unregistered = new(StringComparer.Ordinal);
    private int _nextKeyId = 100;

    /// <summary>The key providers vCenter lists: id, whether it is a native key provider, whether it is the default.</summary>
    public List<(string Id, bool Native, bool Default)> KeyProviders { get; } = [("native-key-provider", true, true)];

    /// <summary>The key providers cannot serve the keys of VMs registered from now on: they register locked.</summary>
    public bool KeysUnavailable { get; set; }

    /// <summary>The host answers HTTP 500 to a GET of any <c>.nvram</c> file.</summary>
    public bool NvramReadFails { get; set; }

    /// <summary>A VM registered from its files waits on "moved or copied?" (as when its <c>.vmx</c> names another location).</summary>
    public bool AskMovedOrCopied { get; set; }

    /// <summary>
    /// A new VM's <c>.nvram</c> is named after its <c>.vmx</c> whatever its configuration's nvram option says (vCenter 7, runbook Q6).
    /// </summary>
    public bool NvramNamedAfterVm { get; set; }

    /// <summary>Files read through a host's <c>/folder</c>, in order ("[datastore] path").</summary>
    public List<string> DatastoreReads { get; } = [];

    /// <summary>Keys <c>GenerateKey</c> made, as "provider/key".</summary>
    public List<string> GeneratedKeys { get; } = [];

    /// <summary>The VM's <c>.vmx</c> as text.</summary>
    public string Vmx((string Type, string Value) vm)
    {
        lock (_lock)
        {
            return Encoding.UTF8.GetString(DatastoreFiles[VmxPath(vm)]);
        }
    }

    /// <summary>The VM's <c>.nvram</c> (the file its <c>extraConfig["nvram"]</c> names), or null when it has none yet.</summary>
    public byte[]? Nvram((string Type, string Value) vm)
    {
        lock (_lock)
        {
            return DatastoreFiles.GetValueOrDefault(NvramPath(vm));
        }
    }

    /// <summary>The datastore path of the VM's NVRAM file.</summary>
    public string NvramPath((string Type, string Value) vm)
    {
        var vmx = VmxPath(vm);
        var name = (Vcenter.Get(vm, "config.extraConfig")?.Elements() ?? []).FirstOrDefault(o => o.Element(FakeVcenter.Ns + "key")?.Value == "nvram")?.Element(FakeVcenter.Ns + "value")?.Value
                   ?? Path.GetFileNameWithoutExtension(vmx[(vmx.LastIndexOf('/') + 1)..]) + ".nvram";
        return vmx[..(vmx.LastIndexOf('/') + 1)] + name;
    }

    /// <summary>
    /// Encrypts the VM's home with a key of <paramref name="provider"/> (default: the default provider), as a vTPM needs:
    /// <c>config.keyId</c>, the <c>.vmx</c> lines, an <c>.nvram</c> that reads as ciphertext, and a <c>VirtualTPM</c> device.
    /// </summary>
    public void EncryptVm((string Type, string Value) vm, string? provider = null, bool vtpm = true)
    {
        provider ??= KeyProviders.First(p => p.Default).Id;
        var key = NewKeyId();
        var nvram = new byte[24 * 1024];
        Random.Shared.NextBytes(nvram);
        EncryptedHeader.CopyTo(nvram, 0);
        Encrypt(vm, provider, key, vtpm);
        lock (_lock)
        {
            DatastoreFiles[NvramPath(vm)] = nvram;
        }
    }

    private void AddFirmwareSupport()
    {
        Vcenter.OnHttpResponse(HttpMethod.Get, "/folder/", FolderGet);
        Vcenter.Add("CryptoManagerKmip", "CryptoManager");
        Vcenter.On("ListKmsClusters", _ => new XElement(FakeVcenter.Ns + "returnvals", KeyProviders.Select(p => Val.Obj("returnval", "KmipClusterInfo",
            Val.F("clusterId", Val.F("id", p.Id)), Val.F("useAsDefault", p.Default ? "true" : "false"), Val.F("managementType", p.Native ? "nativeProvider" : "vCenter")))));
        Vcenter.On("GenerateKey", request =>
        {
            var id = request.Element(FakeVcenter.Ns + "keyProvider")?.Element(FakeVcenter.Ns + "id")?.Value;
            var provider = KeyProviders.FirstOrDefault(p => p.Id == id);
            if (provider.Id is null)
            {
                throw new VimFault("InvalidArgument", $"A specified parameter was not correct: keyProvider {id}");
            }

            if (provider.Native)
            {
                // Spike V2: a native key provider makes its keys itself.
                throw new VimFault("InvalidArgument", "A specified parameter was not correct: keyProvider (a native key provider does not generate keys on request)");
            }

            var key = NewKeyId();
            lock (_lock)
            {
                GeneratedKeys.Add($"{id}/{key}");
            }

            return Val.Obj("returnval", "CryptoKeyResult", Val.F("keyId", new[] { Val.F("keyId", key), Val.F("providerId", Val.F("id", id)) }), Val.F("success", "true"));
        });
        Vcenter.On("RegisterVM_Task", request =>
        {
            var folder = FakeVcenter.Ref(request.Element(FakeVcenter.Ns + "_this")!);
            var path = request.Element(FakeVcenter.Ns + "path")!.Value;
            var name = request.Element(FakeVcenter.Ns + "name")?.Value;
            var pool = request.Element(FakeVcenter.Ns + "pool") is { } p ? FakeVcenter.Ref(p) : ResourcePool;
            var host = request.Element(FakeVcenter.Ns + "host") is { } h ? FakeVcenter.Ref(h) : Host;
            if (request.Element(FakeVcenter.Ns + "asTemplate")?.Value != "false")
            {
                throw new VimFault("InvalidArgument", "A specified parameter was not correct: asTemplate");
            }

            if (Lacks(folder, "VirtualMachine.Inventory.Register"))
            {
                throw new VimFault("NoPermission", "Permission to perform this operation was denied: VirtualMachine.Inventory.Register");
            }

            if (Lacks(folder, "Cryptographer.RegisterVM") && VmxOptions(path).ContainsKey("encryption.keySafe"))
            {
                throw new VimFault("NoPermission", "Permission to perform this operation was denied: Cryptographer.RegisterVM");
            }

            return Vcenter.StartTask(folder, "Folder.registerVm", () => Register(folder, path, name, pool, host));
        });
    }

    private HttpResponseMessage FolderGet(HttpRequestMessage request)
    {
        var uri = request.RequestUri!;
        var cookie = request.Headers.TryGetValues("Cookie", out var cookies) ? string.Join(';', cookies) : string.Empty;
        var ticket = cookie.Split(';').Select(c => c.Trim()).FirstOrDefault(c => c.StartsWith("vmware_cgi_ticket=", StringComparison.Ordinal))?["vmware_cgi_ticket=".Length..];
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        lock (_lock)
        {
            // A ticket serves one request, for the URL and method it was asked for (spike S1).
            if (ticket is null || !_tickets.Remove(ticket, out var granted) || granted.Method != "httpGet" || granted.Url != uri.AbsoluteUri)
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            if (query["dcPath"] != "ha-datacenter" || query["dsName"] is not { } datastore)
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            var name = $"[{datastore}] {Uri.UnescapeDataString(uri.AbsolutePath["/folder/".Length..])}";
            DatastoreReads.Add(name);
            if (NvramReadFails && name.EndsWith(".nvram", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("Internal Server Error") };
            }

            return DatastoreFiles.TryGetValue(name, out var content)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    /// <summary>A new VM's files: the <c>.vmx</c> (from its configuration) and <c>extraConfig["nvram"]</c>; no <c>.nvram</c> until it runs (spike V1).</summary>
    private XElement WithNvramOption(XElement extraConfig, string vmx)
    {
        var name = Path.GetFileNameWithoutExtension(vmx[(vmx.LastIndexOf('/') + 1)..]) + ".nvram";
        return extraConfig.Elements().Any(o => o.Element(FakeVcenter.Ns + "key")?.Value == "nvram") && !NvramNamedAfterVm
            ? extraConfig
            : MergeExtraConfig(extraConfig, [new XElement(FakeVcenter.Ns + "option", Val.F("key", "nvram"), Val.F("value", name))]);
    }

    /// <summary>Writes the VM's <c>.vmx</c> from its properties, keeping the encryption and vTPM lines it has.</summary>
    private void WriteVmx((string Type, string Value) vm, IEnumerable<(string Key, string Value)>? secure = null)
    {
        var vmx = VmxPath(vm);
        var nvram = NvramPath(vm);
        var lines = new List<(string Key, string Value)>
        {
            (".encoding", "UTF-8"), ("config.version", "8"), ("virtualHW.version", "19"), ("displayName", Vcenter.Name(vm) ?? vm.Value),
            ("guestOS", Vcenter.Get(vm, "config.guestId")?.Value ?? "other"), ("firmware", Vcenter.Get(vm, "config.firmware")?.Value ?? "bios"),
            ("nvram", nvram[(nvram.LastIndexOf('/') + 1)..]), ("uuid.bios", Vcenter.Get(vm, "config.uuid")?.Value ?? string.Empty),
            ("vc.uuid", Vcenter.Get(vm, "config.instanceUuid")?.Value ?? string.Empty),
        };
        lock (_lock)
        {
            lines.AddRange(secure ?? (DatastoreFiles.TryGetValue(vmx, out var old) ? VmxOptionsOf(Encoding.UTF8.GetString(old))
                .Where(o => o.Key.StartsWith("encryption.", StringComparison.Ordinal) || o.Key.StartsWith("vtpm.", StringComparison.Ordinal)).Select(o => (o.Key, o.Value)) : []));
            DatastoreFiles[vmx] = Encoding.UTF8.GetBytes(string.Concat(lines.Select(l => $"{l.Key} = \"{l.Value}\"\n")));
        }
    }

    /// <summary>The VM home encrypted with <paramref name="key"/> of <paramref name="provider"/>: <c>config.keyId</c>, the <c>.vmx</c> lines, a vTPM if asked.</summary>
    private void Encrypt((string Type, string Value) vm, string provider, string key, bool vtpm)
    {
        Vcenter.Set(vm, "config.keyId", Val.Obj("val", "CryptoKeyId", Val.F("keyId", key), Val.F("providerId", Val.F("id", provider))));
        Vcenter.Set(vm, "runtime.cryptoState", Val.Str("unlocked"));
        var secure = new List<(string Key, string Value)>
        {
            ("encryption.keySafe", $"vmware:key/list/(pair/(fqid/<VMWARE-NULL>/{provider}/{key},HMAC-SHA-256,{Convert.ToBase64String(Guid.NewGuid().ToByteArray())}))"),
            ("encryption.data", Convert.ToBase64String(Guid.NewGuid().ToByteArray())),
        };
        if (vtpm)
        {
            secure.Add(("vtpm.present", "TRUE"));
            secure.Add(("vtpm.ekCSR", "MIICijCCAXICAQAwADANBgkqhkiG9w0BAQEFAAOCAQ8A" + key));
            secure.Add(("vtpm.ekCRT", "MIIDnzCCAoegAwIBAgIUQ2VydGlmaWNhdGUgb2Yg" + key));
            AddVtpmDevice(vm);
        }

        WriteVmx(vm, secure);
    }

    private void AddVtpmDevice((string Type, string Value) vm)
    {
        lock (_lock)
        {
            if (_devices[vm.Value].All(d => d.Attribute(FakeVcenter.Xsi + "type")?.Value != "VirtualTPM"))
            {
                _devices[vm.Value].Add(Val.Obj("VirtualDevice", "VirtualTPM", Val.F("key", 11000), Val.F("deviceInfo", new XElement(FakeVcenter.Ns + "label", "Virtual TPM")),
                    Val.F("controllerKey", 100), Val.F("unitNumber", 11)));
            }

            PublishDevicesLocked(vm);
        }
    }

    /// <summary>
    /// ReconfigVM_Task's <c>crypto</c>: <c>CryptoSpecEncrypt</c> encrypts the VM home (a native key provider wants an
    /// empty key id and makes the key; another one a key from GenerateKey), which moves the NVRAM to <c>&lt;name&gt;_1.nvram</c>.
    /// </summary>
    private void ApplyCrypto((string Type, string Value) vm, XElement spec, bool addsVtpm)
    {
        if (spec.Element(FakeVcenter.Ns + "crypto") is not { } crypto)
        {
            if (addsVtpm && Vcenter.Get(vm, "config.keyId") is null)
            {
                throw new VimFault("InvalidDeviceSpec", "A virtual TPM needs the VM home encrypted.");
            }

            return;
        }

        if (crypto.Attribute(FakeVcenter.Xsi + "type")?.Value != "CryptoSpecEncrypt")
        {
            throw new VimFault("NotSupported", $"The fake vSphere encrypts only ({crypto.Attribute(FakeVcenter.Xsi + "type")?.Value}).");
        }

        if (Lacks(vm, "Cryptographer.Encrypt"))
        {
            throw new VimFault("NoPermission", "Permission to perform this operation was denied: Cryptographer.Encrypt");
        }

        var keyId = crypto.Element(FakeVcenter.Ns + "cryptoKeyId")!;
        var id = keyId.Element(FakeVcenter.Ns + "providerId")?.Element(FakeVcenter.Ns + "id")?.Value;
        var key = keyId.Element(FakeVcenter.Ns + "keyId")?.Value ?? string.Empty;
        var provider = KeyProviders.FirstOrDefault(p => p.Id == id);
        if (provider.Id is null)
        {
            throw new VimFault("InvalidArgument", $"A specified parameter was not correct: key provider {id}");
        }

        if (provider.Native != (key.Length == 0))
        {
            throw new VimFault("InvalidArgument", provider.Native ? "A native key provider takes no key id." : "A key id is required (GenerateKey).");
        }

        var name = Vcenter.Name(vm)!;
        var extra = MergeExtraConfig(Vcenter.Get(vm, "config.extraConfig"), [new XElement(FakeVcenter.Ns + "option", Val.F("key", "nvram"), Val.F("value", $"{name}_1.nvram"))]);
        Vcenter.Set(vm, "config.extraConfig", extra);
        Encrypt(vm, id!, key.Length == 0 ? NewKeyId() : key, addsVtpm);
        lock (_lock)
        {
            Events.Add($"encrypt {name} with {id}{(addsVtpm ? " and a new vTPM" : string.Empty)}");
        }
    }

    /// <summary>RegisterVM_Task: a VM from its <c>.vmx</c> (its devices as they were when it was unregistered), with a new id.</summary>
    private XElement Register((string Type, string Value) folder, string path, string? name, (string Type, string Value) pool, (string Type, string Value) host)
    {
        (IReadOnlyList<(string Path, XElement Value)> Properties, List<XElement> Devices) stashed;
        Dictionary<string, string> options;
        lock (_lock)
        {
            if (!DatastoreFiles.ContainsKey(path))
            {
                throw new VimFault("NotFound", $"The object or item referred to could not be found: {path}");
            }

            if (!_unregistered.Remove(path, out stashed))
            {
                throw new VimFault("NotSupported", $"The fake vSphere registers only VMs it unregistered ({path}).");
            }

            options = VmxOptions(path);
        }

        var vm = Vcenter.Add("VirtualMachine", Vcenter.NewId("vm"), [.. stashed.Properties.Where(p => p.Path is not ("runtime.question" or "config.keyId" or "runtime.cryptoState"))]);
        Vcenter.Set(vm, "name", Val.Str(name ?? options.GetValueOrDefault("displayName") ?? Path.GetFileNameWithoutExtension(path)));
        Vcenter.Set(vm, "parent", Val.Mor(folder.Type, folder.Value));
        Vcenter.Set(vm, "resourcePool", Val.Mor(pool.Type, pool.Value));
        Vcenter.Set(vm, "runtime.host", Val.Mor(host.Type, host.Value));
        Vcenter.Set(vm, "runtime.powerState", Val.Str("poweredOff"));
        Vcenter.Set(vm, "config.extraConfig", MergeExtraConfig(Vcenter.Get(vm, "config.extraConfig"),
            [new XElement(FakeVcenter.Ns + "option", Val.F("key", "nvram"), Val.F("value", options.GetValueOrDefault("nvram") ?? string.Empty))]));
        var devices = stashed.Devices.Where(d => d.Attribute(FakeVcenter.Xsi + "type")?.Value != "VirtualTPM").ToList();
        var locked = false;
        if (options.TryGetValue("encryption.keySafe", out var keySafe))
        {
            var match = Regex.Match(keySafe, @"fqid/[^/]*/([^/]+)/([^,]*),");
            var provider = match.Groups[1].Value;
            Vcenter.Set(vm, "config.keyId", Val.Obj("val", "CryptoKeyId", Val.F("keyId", match.Groups[2].Value), Val.F("providerId", Val.F("id", provider))));
            locked = KeysUnavailable || KeyProviders.All(p => p.Id != provider);
            Vcenter.Set(vm, "runtime.cryptoState", Val.Str(locked ? "locked" : "unlocked"));
        }

        if (options.GetValueOrDefault("vtpm.present")?.Equals("TRUE", StringComparison.OrdinalIgnoreCase) == true)
        {
            devices.Add(Val.Obj("VirtualDevice", "VirtualTPM", Val.F("key", 11000), Val.F("deviceInfo", new XElement(FakeVcenter.Ns + "label", "Virtual TPM")),
                Val.F("controllerKey", 100), Val.F("unitNumber", 11)));
        }

        if (AskMovedOrCopied)
        {
            const string Text = "msg.uuid.altered:This virtual machine might have been moved or copied. In order to configure certain management and networking features, " +
                                "VMware ESX needs to know if this virtual machine was moved or copied. If you don't know, answer \"I Copied It\".";
            Vcenter.Set(vm, "runtime.question", Val.Obj("val", "VirtualMachineQuestionInfo",
                Val.F("id", "_vmx1"),
                Val.F("text", Text),
                Val.Obj("choice", "ChoiceOption", Choice("0", "button.uuid.cancel", "Cancel"), Choice("1", "button.uuid.moveTheVM", "I Moved It"),
                    Choice("2", "button.uuid.copyTheVM", "I Copied It"), Val.F("defaultIndex", "2")),
                Val.Obj("message", "VirtualMachineMessage", Val.F("id", "msg.uuid.altered"), Val.F("text", Text))));
        }

        lock (_lock)
        {
            _devices[vm.Value] = devices;
            Events.Add($"register {Vcenter.Name(vm)}{(options.ContainsKey("encryption.keySafe") ? locked ? " locked" : " encrypted" : string.Empty)}");
        }

        SetFiles(vm, path);
        PublishDevices(vm);
        UpdateLayout(vm);
        RefreshDatastoreVms();
        return Val.Mor("returnval", vm);

        static XElement Choice(string key, string label, string summary) =>
            Val.Obj("choiceInfo", "ElementDescription", Val.F("label", label), Val.F("summary", summary), Val.F("key", key));
    }

    /// <summary>UnregisterVM keeps what the <c>.vmx</c> holds, so a RegisterVM_Task of it brings the VM back.</summary>
    private void KeepUnregistered((string Type, string Value) vm)
    {
        if (Vcenter.Get(vm, "config.files.vmPathName")?.Value is not { } vmx)
        {
            return;
        }

        lock (_lock)
        {
            _unregistered[vmx] = (Vcenter.Properties(vm), [.. _devices[vm.Value].Select(d => new XElement(d))]);
        }
    }

    /// <summary>Destroy_Task deletes the VM's <c>.vmx</c> and <c>.nvram</c> with it, and its folder when nothing else is left there.</summary>
    private void DeleteVmFiles((string Type, string Value) vm)
    {
        if (Vcenter.Get(vm, "config.files.vmPathName") is null)
        {
            return;
        }

        var vmx = VmxPath(vm);
        var nvram = NvramPath(vm);
        var folder = vmx[..vmx.LastIndexOf('/')];
        lock (_lock)
        {
            DatastoreFiles.Remove(vmx);
            DatastoreFiles.Remove(nvram);
            if (!DatastoreFiles.Keys.Any(f => f.StartsWith(folder + "/", StringComparison.Ordinal))
                && !_disks.Values.Any(d => d.FileName.StartsWith(folder + "/", StringComparison.Ordinal)))
            {
                DatastoreFolders.Remove(folder);
            }
        }
    }

    /// <summary>The account lacks the privilege on the entity or on one it is in (<see cref="MissingPrivileges"/>).</summary>
    private bool Lacks((string Type, string Value) entity, string privilege)
    {
        for (var (current, depth) = (entity, 0); current.Value is not null && depth < 32; depth++)
        {
            if (MissingPrivileges.Contains($"{current.Value}:{privilege}"))
            {
                return true;
            }

            current = Vcenter.Get(current, "parent") is { } parent ? FakeVcenter.Ref(parent) : default;
        }

        return false;
    }

    private string VmxPath((string Type, string Value) vm) =>
        Vcenter.Get(vm, "config.files.vmPathName")?.Value ?? throw new InvalidOperationException($"VM {vm.Value} has no files in the fake lab.");

    private Dictionary<string, string> VmxOptions(string path) =>
        DatastoreFiles.TryGetValue(path, out var content)
            ? VmxOptionsOf(Encoding.UTF8.GetString(content)).GroupBy(o => o.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Last().Value, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<KeyValuePair<string, string>> VmxOptionsOf(string vmx) =>
        vmx.Split('\n').Select(l => l.Trim()).Where(l => l.Contains('=', StringComparison.Ordinal))
            .Select(l => new KeyValuePair<string, string>(l[..l.IndexOf('=', StringComparison.Ordinal)].Trim(), l[(l.IndexOf('=', StringComparison.Ordinal) + 1)..].Trim().Trim('"')));

    private string NewKeyId() => $"{Guid.NewGuid():D}-{Interlocked.Increment(ref _nextKeyId).ToString(CultureInfo.InvariantCulture)}";
}
