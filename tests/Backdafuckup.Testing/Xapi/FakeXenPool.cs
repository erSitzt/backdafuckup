using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;
using Backdafuckup.Core.Extents;
using Backdafuckup.Testing.Nbd;

namespace Backdafuckup.Testing.Xapi;

/// <summary>
/// A stateful in-memory XCP-ng pool for tests: XAPI JSON-RPC (the subset used by backdafuckup), VM snapshots,
/// changed block tracking with generations, real NBD exports (TLS, via <see cref="InProcessNbdServer"/>) and the
/// export_metadata / import_raw_vdi / import_metadata HTTP handlers. Bitmaps are encoded most-significant-bit first.
/// </summary>
public sealed class FakeXenPool : IAsyncDisposable
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Dictionary<string, JsonObject>> _tables = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _data = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(long Generation, DiskExtent Extent)>> _writes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, InProcessNbdServer> _nbd = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _sessions = new(StringComparer.Ordinal);
    private long _generation;
    private int _nextRef;

    public FakeXenPool()
    {
        foreach (var table in new[] { "pool", "host", "VM", "VBD", "VDI", "SR", "PBD", "network", "PIF", "VIF", "task", "VM_guest_metrics", "message" })
        {
            _tables[table] = new(StringComparer.Ordinal);
        }

        HostRef = Add("host", new JsonObject
        {
            ["name_label"] = "xcp-host-1",
            ["address"] = "xcp1",
            ["enabled"] = true,
            ["software_version"] = new JsonObject { ["product_brand"] = "XCP-ng", ["product_version"] = "8.3.0" },
        });
        var poolRef = Add("pool", new JsonObject { ["name_label"] = "lab-pool", ["master"] = HostRef });
        SrRef = AddSr("Local storage", shared: false);
        _tables["pool"][poolRef]["default_SR"] = SrRef;
        _tables["host"][HostRef]["suspend_image_sr"] = SrRef;
        SecondSrRef = AddSr("NFS storage", shared: true);
        NetworkRef = Add("network", new JsonObject { ["name_label"] = "Pool-wide network", ["bridge"] = "xenbr0", ["MTU"] = 1500, ["purpose"] = new JsonArray("nbd") });
        SecondNetworkRef = Add("network", new JsonObject { ["name_label"] = "Backup network", ["bridge"] = "xenbr1", ["MTU"] = 1500, ["purpose"] = new JsonArray() });
        Add("PIF", new JsonObject { ["host"] = HostRef, ["network"] = NetworkRef, ["device"] = "eth0", ["IP"] = "127.0.0.1", ["IPv6"] = new JsonArray() });
    }

    public string HostRef { get; }

    public string SrRef { get; }

    public string SecondSrRef { get; }

    public string NetworkRef { get; }

    public string SecondNetworkRef { get; }

    public string Username { get; set; } = "root";

    /// <summary>Certificate returned by host.get_server_certificate.</summary>
    public string HostCertificatePem { get; } = CreateHostCertificatePem();

    public string Password { get; set; } = "secret";

    /// <summary>When false, VDI.get_nbd_info returns an empty list (no NBD network).</summary>
    /// <summary>
    /// Bit order of the bitmaps from VDI.list_changed_blocks: XenServer's documented order by default; the other one
    /// stands for a platform that differs.
    /// </summary>
    public CbtBitOrder ChangedBlocksBitOrder { get; set; } = CbtBitOrder.MostSignificantBitFirst;

    /// <summary>Answers VDI.list_changed_blocks with this error (e.g. the storage manager's SR_BACKEND_FAILURE_460).</summary>
    public FakeXapiError? ChangedBlocksError { get; set; }

    public bool NbdEnabled { get; set; } = true;

    /// <summary>Extra endpoints returned by VDI.get_nbd_info before the working one, e.g. ports nobody listens on.</summary>
    public List<(string Address, int Port)> UnreachableNbdEndpoints { get; } = [];

    /// <summary>When false, VDI.get_nbd_info returns only <see cref="UnreachableNbdEndpoints"/>.</summary>
    public bool NbdReachable { get; set; } = true;

    /// <summary>How export_raw_vdi?format=vhd builds its stream.</summary>
    public VhdTestOptions VhdExport { get; set; } = new();

    /// <summary>Cuts the body of export_raw_vdi after this many bytes (simulates a broken transfer).</summary>
    public int? TruncateExportAfterBytes { get; set; }

    /// <summary>Formats requested from export_raw_vdi, in order.</summary>
    public List<string> ExportRequests { get; } = [];

    /// <summary>import_raw_vdi uploads: format and body size.</summary>
    public List<(string Format, long Bytes)> ImportRequests { get; } = [];

    /// <summary>VDI.data_destroy answers VDI_IN_USE this many times (int.MaxValue: until changed), like a disk XAPI has not detached yet.</summary>
    public int DataDestroyInUse { get; set; }

    public int ActiveNbdServers
    {
        get
        {
            lock (_lock)
            {
                return _nbd.Count;
            }
        }
    }

    /// <summary>Size of the RAM image a checkpoint writes (small in tests; XAPI writes the VM's memory).</summary>
    public long MemoryImageSize { get; set; } = 8L << 20;

    /// <summary>Like XAPI, VM.snapshot captures the disks one after another: each disk's snapshot_time is this much later.</summary>
    public TimeSpan DiskSnapshotInterval { get; set; } = TimeSpan.FromSeconds(3);

    private static string XapiTime(DateTimeOffset time) => time.UtcDateTime.ToString("yyyyMMdd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public string Uuid(string table, string reference)
    {
        lock (_lock)
        {
            return _tables[table][reference]["uuid"]!.GetValue<string>();
        }
    }

    /// <summary>The opaque reference of the record with the given UUID.</summary>
    public string Ref(string table, string uuid)
    {
        lock (_lock)
        {
            return RefByUuid(table, uuid);
        }
    }

    public IReadOnlyList<JsonObject> Records(string table)
    {
        lock (_lock)
        {
            return _tables[table].Values.Select(r => (JsonObject)r.DeepClone()).ToList();
        }
    }

    /// <summary>The references of all records of a table.</summary>
    public IReadOnlyList<string> Refs(string table)
    {
        lock (_lock)
        {
            return _tables[table].Keys.ToList();
        }
    }

    /// <summary>Changes a record in place: for fields no helper sets (the demo instance names and sizes its objects so).</summary>
    public void Update(string table, string reference, Action<JsonObject> change)
    {
        lock (_lock)
        {
            change(_tables[table][reference]);
        }
    }

    /// <summary>Adds a record as it is and returns its reference.</summary>
    public string AddRecord(string table, JsonObject record)
    {
        lock (_lock)
        {
            return Add(table, record);
        }
    }

    /// <summary>The UEFI variables (<c>VM.NVRAM["EFI-variables"]</c>, base64) every VM from <see cref="AddVm"/> carries.</summary>
    public static readonly string EfiVariables = Convert.ToBase64String(Encoding.ASCII.GetBytes("fake EFI variable store: Boot0000, db, dbx, KEK"));

    /// <summary>Adds a running VM with disks of the given sizes (random content with zero regions) and one NIC.</summary>
    public (string VmUuid, IReadOnlyList<string> DiskUuids) AddVm(string name, params long[] diskSizes)
    {
        lock (_lock)
        {
            var vmRef = Add("VM", new JsonObject
            {
                ["name_label"] = name,
                ["name_description"] = "test vm",
                ["is_a_template"] = false,
                ["is_control_domain"] = false,
                ["is_a_snapshot"] = false,
                ["snapshot_of"] = "OpaqueRef:NULL",
                ["power_state"] = "Running",
                ["VCPUs_max"] = 2,
                ["memory_static_max"] = 2L << 30,
                ["suspend_VDI"] = "OpaqueRef:NULL",
                ["suspend_SR"] = "OpaqueRef:NULL",
                ["resident_on"] = HostRef,
                ["VBDs"] = new JsonArray(),
                ["VIFs"] = new JsonArray(),
                ["other_config"] = new JsonObject(),
                ["HVM_boot_policy"] = "BIOS order",
                ["HVM_boot_params"] = new JsonObject { ["firmware"] = "uefi" },
                ["platform"] = new JsonObject { ["secureboot"] = "false" },
                ["NVRAM"] = new JsonObject { ["EFI-variables"] = EfiVariables },
                ["VTPMs"] = new JsonArray(),
                ["generation_id"] = FreshGenerationId(),
            });
            var disks = new List<string>();
            for (var i = 0; i < diskSizes.Length; i++)
            {
                var vdiRef = Add("VDI", new JsonObject
                {
                    ["name_label"] = $"{name} disk {i}",
                    ["virtual_size"] = diskSizes[i],
                    ["SR"] = SrRef,
                    ["cbt_enabled"] = false,
                    ["type"] = "user",
                    ["managed"] = true,
                    ["is_a_snapshot"] = false,
                    ["snapshot_of"] = "OpaqueRef:NULL",
                    ["other_config"] = new JsonObject(),
                });
                _data[vdiRef] = InMemoryDisk.Random(diskSizes[i], seed: _nextRef).Content;
                AddVbd(vmRef, vdiRef, i.ToString(CultureInfo.InvariantCulture), bootable: i == 0);
                disks.Add(_tables["VDI"][vdiRef]["uuid"]!.GetValue<string>());
            }

            var vifRef = Add("VIF", new JsonObject { ["device"] = "0", ["network"] = NetworkRef, ["VM"] = vmRef, ["MAC"] = "aa:bb:cc:00:00:01", ["MTU"] = 1500 });
            ((JsonArray)_tables["VM"][vmRef]["VIFs"]!).Add(vifRef);
            return (_tables["VM"][vmRef]["uuid"]!.GetValue<string>(), disks);
        }
    }

    /// <summary>Writes into a live disk; the range is tracked for changed block tracking.</summary>
    public void WriteDisk(string vdiUuid, long offset, byte[] data)
    {
        lock (_lock)
        {
            var vdiRef = RefByUuid("VDI", vdiUuid);
            data.CopyTo(_data[vdiRef], offset);
            if (!_writes.TryGetValue(vdiRef, out var list))
            {
                _writes[vdiRef] = list = [];
            }

            list.Add((_generation + 1, new DiskExtent(offset, data.Length)));
        }
    }

    public byte[] DiskContent(string vdiUuid)
    {
        lock (_lock)
        {
            return (byte[])_data[RefByUuid("VDI", vdiUuid)].Clone();
        }
    }

    /// <summary>Simulates CBT being reset (e.g. after a host crash).</summary>
    /// <summary>A message as XAPI records it (e.g. VM_MIGRATED for a VM), returned by <c>message.get</c>.</summary>
    public void AddMessage(string name, string cls, string objectUuid, string body, DateTimeOffset time)
    {
        lock (_lock)
        {
            Add("message", new JsonObject { ["name"] = name, ["priority"] = 5, ["cls"] = cls, ["obj_uuid"] = objectUuid, ["timestamp"] = XapiTime(time), ["body"] = body });
        }
    }

    /// <summary>Records a migration of the VM between two hosts like XAPI does (a VM_MIGRATED message).</summary>
    public void RecordMigration(string vmUuid, string fromHost, string toHost, DateTimeOffset time)
    {
        string name;
        lock (_lock)
        {
            name = Get("VM", RefByUuid("VM", vmUuid))["name_label"]!.GetValue<string>();
        }

        AddMessage("VM_MIGRATED", "VM", vmUuid,
            $"VM '{name}' (uuid: {vmUuid}) migrated from host '{fromHost}' (uuid: {Guid.NewGuid()}) to host '{toHost}' (uuid: {Guid.NewGuid()})", time);
    }

    /// <summary>The host's last boot (<c>other_config</c> <c>boot_time</c>, seconds since 1970 with a trailing dot as XAPI writes it).</summary>
    public void SetHostBootTime(string hostRef, DateTimeOffset time)
    {
        lock (_lock)
        {
            SetMap(Get("host", hostRef), "other_config", "boot_time", time.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) + ".");
        }
    }

    /// <summary>Adds a pool member (no PIFs, so it offers no NBD endpoint).</summary>
    public string AddHost(string name)
    {
        lock (_lock)
        {
            return Add("host", new JsonObject
            {
                ["name_label"] = name,
                ["address"] = name,
                ["enabled"] = true,
                ["other_config"] = new JsonObject(),
                ["software_version"] = new JsonObject { ["product_brand"] = "XCP-ng", ["product_version"] = "8.3.0" },
            });
        }
    }

    /// <summary>The previous backup's change tracking data: when its snapshot was taken.</summary>
    public DateTimeOffset SnapshotTime(string vdiUuid)
    {
        lock (_lock)
        {
            return DateTimeOffset.ParseExact(Get("VDI", RefByUuid("VDI", vdiUuid))["snapshot_time"]!.GetValue<string>(), "yyyyMMdd'T'HH:mm:ss'Z'",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        }
    }

    public void DisableCbt(string vdiUuid)
    {
        lock (_lock)
        {
            _tables["VDI"][RefByUuid("VDI", vdiUuid)]["cbt_enabled"] = false;
        }
    }

    public HttpMessageHandler CreateHandler() => new Handler(this);

    public async ValueTask DisposeAsync()
    {
        List<InProcessNbdServer> servers;
        lock (_lock)
        {
            servers = [.. _nbd.Values];
            _nbd.Clear();
        }

        foreach (var server in servers)
        {
            await server.DisposeAsync();
        }
    }

    private static string CreateHostCertificatePem()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=xcp1", key, HashAlgorithmName.SHA256);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        return certificate.ExportCertificatePem();
    }

    /// <summary>
    /// What an LVHD SR reports as a VDI's physical utilisation beyond its virtual size (inflated leaves and base copies);
    /// a snapshot leaf is deflated to this size alone.
    /// </summary>
    public const long LvhdOverhead = 8L * 1024 * 1024;

    /// <summary>Moves a disk to another SR (a VM whose disks lie on a LUN SR).</summary>
    public void MoveVdi(string vdiUuid, string srRef)
    {
        lock (_lock)
        {
            var vdi = _tables["VDI"].Values.Single(v => v["uuid"]!.GetValue<string>() == vdiUuid);
            vdi["SR"] = srRef;
            if (IsLvhd(srRef))
            {
                vdi["physical_utilisation"] = vdi["virtual_size"]!.GetValue<long>() + LvhdOverhead;
            }
        }
    }

    /// <summary>The data of a VDI as it is now (a snapshot's or base copy's content), by uuid.</summary>
    public byte[] VdiData(string vdiUuid)
    {
        lock (_lock)
        {
            var (vdiRef, _) = _tables["VDI"].Single(v => v.Value["uuid"]!.GetValue<string>() == vdiUuid);
            return (byte[])_data[vdiRef].Clone();
        }
    }

    private bool IsLvhd(string srRef) => _tables["SR"][srRef]["type"]?.GetValue<string>() is "lvmoiscsi" or "lvmohba";

    /// <summary>An LVM over iSCSI SR (lvmoiscsi) on the LUN with this SCSI id ("3" + WWN): its PBD names it in device_config.</summary>
    public (string Ref, string Uuid) AddLunSr(string name, string scsiId)
    {
        var srRef = AddSr(name, shared: true);
        var sr = _tables["SR"][srRef];
        sr["type"] = "lvmoiscsi";
        foreach (var pbd in ((JsonArray)sr["PBDs"]!).Select(p => p!.GetValue<string>()))
        {
            _tables["PBD"][pbd]["device_config"] = new JsonObject { ["SCSIid"] = scsiId, ["target"] = "10.26.101.10", ["targetIQN"] = "iqn.2000-05.com.3pardata:20210002ac000001" };
        }

        return (srRef, sr["uuid"]!.GetValue<string>());
    }

    private string AddSr(string name, bool shared)
    {
        var srRef = Add("SR", new JsonObject
        {
            ["name_label"] = name,
            ["type"] = shared ? "nfs" : "ext",
            ["content_type"] = "user",
            ["shared"] = shared,
            ["physical_size"] = 1L << 40,
            ["physical_utilisation"] = 1L << 30,
            ["PBDs"] = new JsonArray(),
        });
        var pbdRef = Add("PBD", new JsonObject { ["host"] = HostRef, ["SR"] = srRef, ["currently_attached"] = true });
        ((JsonArray)_tables["SR"][srRef]["PBDs"]!).Add(pbdRef);
        return srRef;
    }

    private string Add(string table, JsonObject record)
    {
        var reference = $"OpaqueRef:{Interlocked.Increment(ref _nextRef):x8}-0000-0000-0000-000000000000";
        record["uuid"] ??= Guid.NewGuid().ToString();
        _tables[table][reference] = record;
        return reference;
    }

    /// <summary>A default template of the pool (as XCP-ng ships them: no disks, a provisioning spec in other_config).</summary>
    public string AddTemplate(string name, int vcpus = 2, long memory = 2L << 30)
    {
        lock (_lock)
        {
            var reference = Add("VM", new JsonObject
            {
                ["name_label"] = name,
                ["name_description"] = "a template",
                ["is_a_template"] = true,
                ["is_control_domain"] = false,
                ["is_a_snapshot"] = false,
                ["snapshot_of"] = "OpaqueRef:NULL",
                ["power_state"] = "Halted",
                ["VCPUs_max"] = vcpus,
                ["VCPUs_at_startup"] = vcpus,
                ["memory_static_min"] = 1L << 30,
                ["memory_static_max"] = memory,
                ["memory_dynamic_min"] = memory,
                ["memory_dynamic_max"] = memory,
                ["suspend_VDI"] = "OpaqueRef:NULL",
                ["suspend_SR"] = "OpaqueRef:NULL",
                ["resident_on"] = "OpaqueRef:NULL",
                ["VBDs"] = new JsonArray(),
                ["VIFs"] = new JsonArray(),
                ["other_config"] = new JsonObject { ["default_template"] = "true", ["disks"] = "<provision><disk device=\"0\" size=\"34359738368\" sr=\"\" bootable=\"true\" type=\"system\"/></provision>" },
                ["HVM_boot_params"] = new JsonObject { ["order"] = "cdn", ["firmware"] = "bios" },
                ["platform"] = new JsonObject { ["viridian"] = "true", ["device_id"] = "0002", ["secureboot"] = "false" },
                ["VTPMs"] = new JsonArray(),
                ["generation_id"] = string.Empty,
            });
            return Get("VM", reference)["uuid"]!.GetValue<string>();
        }
    }

    /// <summary>A VM's Secure Boot flag (<c>platform:secureboot</c>) and UEFI variables (<c>NVRAM["EFI-variables"]</c>; null: none).</summary>
    public void SetVmFirmware(string vmUuid, bool secureBoot, string? efiVariables)
    {
        lock (_lock)
        {
            var vm = _tables["VM"].Values.Single(v => v["uuid"]!.GetValue<string>() == vmUuid);
            vm["platform"]!.AsObject()["secureboot"] = secureBoot ? "true" : "false";
            vm["NVRAM"] = efiVariables is null ? new JsonObject() : new JsonObject { ["EFI-variables"] = efiVariables };
        }
    }

    /// <summary>
    /// The base64 of a tar archive as <c>secureboot-certs install</c> leaves in the pool: <c>PK.auth</c>, <c>KEK.auth</c>,
    /// <c>db.auth</c> (holding <paramref name="dbCertificateNames"/> as text) and <c>dbx.auth</c>.
    /// </summary>
    public static string UefiCertificates(params string[] dbCertificateNames)
    {
        using var archive = new MemoryStream();
        using (var writer = new System.Formats.Tar.TarWriter(archive, System.Formats.Tar.TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var (name, content) in new[]
                     {
                         ("PK.auth", "test platform key"), ("KEK.auth", "Microsoft Corporation KEK CA 2011"),
                         ("db.auth", string.Join(", ", dbCertificateNames)), ("dbx.auth", "revoked hashes"),
                     })
            {
                writer.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, name)
                {
                    DataStream = new MemoryStream(Encoding.ASCII.GetBytes(content)),
                });
            }
        }

        return Convert.ToBase64String(archive.ToArray());
    }

    /// <summary>The pool's UEFI certificates (secureboot-certs install); empty: none.</summary>
    public void SetUefiCertificates(string value)
    {
        lock (_lock)
        {
            _tables["pool"].Values.First()["uefi_certificates"] = value;
        }
    }

    /// <summary>A VM record with its VBDs and VIFs, for assertions.</summary>
    public (JsonObject Vm, List<JsonObject> Vbds, List<JsonObject> Vifs) VmByName(string name)
    {
        lock (_lock)
        {
            var vm = _tables["VM"].Values.Single(v => v["name_label"]!.GetValue<string>() == name && v["is_a_template"]?.GetValue<bool>() != true);
            return ((JsonObject)vm.DeepClone(),
                [.. ((JsonArray)vm["VBDs"]!).Select(r => (JsonObject)Get("VBD", r!.GetValue<string>()).DeepClone())],
                [.. ((JsonArray)vm["VIFs"]!).Select(r => (JsonObject)Get("VIF", r!.GetValue<string>()).DeepClone())]);
        }
    }

    /// <summary>The content of the VDI a VBD of a VM points at.</summary>
    public byte[] VdiContentByRef(string vdiRef)
    {
        lock (_lock)
        {
            return (byte[])_data[vdiRef].Clone();
        }
    }

    private JsonNode CloneTemplate(string templateRef, string name)
    {
        var clone = (JsonObject)Get("VM", templateRef).DeepClone();
        clone.Remove("uuid");
        clone["name_label"] = name;
        clone["VBDs"] = new JsonArray();
        clone["VIFs"] = new JsonArray();
        clone["other_config"] = Get("VM", templateRef)["other_config"]!.DeepClone();
        clone["generation_id"] = FreshGenerationId();
        return Add("VM", clone);
    }

    private JsonNode? SetVcpus(string vmRef, string field, string value)
    {
        var vm = Get("VM", vmRef);
        var count = long.Parse(value, CultureInfo.InvariantCulture);
        var max = field == "VCPUs_max" ? count : long.Parse(vm["VCPUs_max"]!.ToJsonString().Trim('"'), CultureInfo.InvariantCulture);
        var startup = field == "VCPUs_at_startup" ? count : vm["VCPUs_at_startup"] is { } at ? long.Parse(at.ToJsonString().Trim('"'), CultureInfo.InvariantCulture) : max;
        if (startup > max)
        {
            throw new FakeXapiError("VALUE_NOT_SUPPORTED", field, value, "VCPUs_at_startup must be at most VCPUs_max");
        }

        vm[field] = count;
        return null;
    }

    private JsonNode? SetMemory(string vmRef, string staticMin, string staticMax, string dynamicMin, string dynamicMax)
    {
        var vm = Get("VM", vmRef);
        long L(string text) => long.Parse(text, CultureInfo.InvariantCulture);
        if (!(L(staticMin) <= L(dynamicMin) && L(dynamicMin) <= L(dynamicMax) && L(dynamicMax) <= L(staticMax)))
        {
            throw new FakeXapiError("MEMORY_CONSTRAINT_VIOLATION", "static_min <= dynamic_min <= dynamic_max <= static_max");
        }

        vm["memory_static_min"] = L(staticMin);
        vm["memory_static_max"] = L(staticMax);
        vm["memory_dynamic_min"] = L(dynamicMin);
        vm["memory_dynamic_max"] = L(dynamicMax);
        return null;
    }

    private JsonNode CreateVbd(JsonObject record)
    {
        foreach (var field in new[] { "VM", "VDI", "userdevice", "bootable", "mode", "type", "unpluggable", "empty", "other_config", "qos_algorithm_type", "qos_algorithm_params" })
        {
            if (record[field] is null)
            {
                throw new FakeXapiError("FIELD_MISSING", field);
            }
        }

        var vmRef = record["VM"]!.GetValue<string>();
        var vm = Get("VM", vmRef);
        if (((JsonArray)vm["VBDs"]!).Any(r => Get("VBD", r!.GetValue<string>())["userdevice"]!.GetValue<string>() == record["userdevice"]!.GetValue<string>()))
        {
            throw new FakeXapiError("DEVICE_ALREADY_EXISTS", record["userdevice"]!.GetValue<string>());
        }

        var vbdRef = Add("VBD", (JsonObject)record.DeepClone());
        ((JsonArray)vm["VBDs"]!).Add(vbdRef);
        return vbdRef;
    }

    private string AddVbd(string vmRef, string vdiRef, string device, bool bootable)
    {
        var vbdRef = Add("VBD", new JsonObject { ["VM"] = vmRef, ["VDI"] = vdiRef, ["type"] = "Disk", ["userdevice"] = device, ["bootable"] = bootable });
        ((JsonArray)_tables["VM"][vmRef]["VBDs"]!).Add(vbdRef);
        return vbdRef;
    }

    /// <summary>Moves the VM's disks onto a new, unshared NFS SR of this UUID and name, as an instant recovery's SR holds them.</summary>
    public void PutDisksOnNewSr(string vmUuid, string srUuid, string name)
    {
        lock (_lock)
        {
            var srRef = Add("SR", new JsonObject
            {
                ["uuid"] = srUuid, ["name_label"] = name, ["type"] = "nfs", ["content_type"] = "user", ["shared"] = false, ["physical_size"] = 0L,
                ["physical_utilisation"] = 0L, ["PBDs"] = new JsonArray(), ["other_config"] = new JsonObject(), ["sm_config"] = new JsonObject(),
            });
            foreach (var vbdRef in ((JsonArray)Get("VM", RefByUuid("VM", vmUuid))["VBDs"]!).Select(n => n!.GetValue<string>()))
            {
                var vbd = Get("VBD", vbdRef);
                if (vbd["type"]?.GetValue<string>() == "Disk" && vbd["VDI"]?.GetValue<string>() is { } vdiRef && _tables["VDI"].ContainsKey(vdiRef))
                {
                    Get("VDI", vdiRef)["SR"] = srRef;
                }
            }
        }
    }

    /// <summary>The reference of a record by its UUID.</summary>
    public string RefOf(string table, string uuid)
    {
        lock (_lock)
        {
            return RefByUuid(table, uuid);
        }
    }

    private string RefByUuid(string table, string uuid) =>
        _tables[table].FirstOrDefault(kv => kv.Value["uuid"]!.GetValue<string>() == uuid).Key ?? throw new FakeXapiError("UUID_INVALID", table, uuid);

    private JsonObject Get(string table, string reference) =>
        _tables[table].TryGetValue(reference, out var record) ? record : throw new FakeXapiError("HANDLE_INVALID", table, reference);

    private string CompletedTask(string result)
    {
        return Add("task", new JsonObject { ["name_label"] = "task", ["status"] = "success", ["progress"] = 1.0, ["result"] = $"<value>{result}</value>" });
    }

    private JsonNode? Invoke(string method, JsonArray p)
    {
        string S(int i) => p[i]!.GetValue<string>();

        if (method == "session.login_with_password")
        {
            if (S(0) != Username || S(1) != Password)
            {
                throw new FakeXapiError("SESSION_AUTHENTICATION_FAILED", S(0), "Authentication failure");
            }

            var session = $"OpaqueRef:session-{Guid.NewGuid():N}";
            _sessions[session] = S(0);
            return session;
        }

        if (!_sessions.ContainsKey(S(0)))
        {
            throw new FakeXapiError("SESSION_INVALID", S(0));
        }

        var dot = method.IndexOf('.', StringComparison.Ordinal);
        var isAsync = method.StartsWith("Async.", StringComparison.Ordinal);
        var name = isAsync ? method[6..] : method;
        dot = name.IndexOf('.', StringComparison.Ordinal);
        var table = name[..dot];
        var call = name[(dot + 1)..];

        JsonNode? result = (table, call) switch
        {
            ("session", "logout") => Logout(S(0)),
            (_, "get_all_records") => new JsonObject(_tables[table].Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value.DeepClone()))),
            ("VDI", "get_record") => VdiRecord(S(1)),
            ("SR", "get_record") => SrRecord(S(1)),
            ("SR", "introduce") => IntroduceSr(S(1), S(2), S(3), S(4), S(5), p[6]!.GetValue<bool>()),
            ("SR", "scan") => ScanSr(S(1)),
            ("SR", "forget") => ForgetSr(S(1)),
            ("PBD", "create") => CreatePbd((JsonObject)p[1]!),
            ("PBD", "plug") => PlugPbd(S(1), plug: true),
            ("PBD", "unplug") => PlugPbd(S(1), plug: false),
            ("PBD", "destroy") => DestroyPbd(S(1)),
            ("VDI", "set_name_label") => Set(Get("VDI", S(1)), "name_label", S(2)),
            ("VDI", "set_name_description") => Set(Get("VDI", S(1)), "name_description", S(2)),
            ("VDI", "pool_migrate") => PoolMigrate(S(1), S(2)),
            (_, "get_record") => Get(table, S(1)).DeepClone(),
            (_, "get_by_uuid") => RefByUuid(table, S(1)),
            (_, "add_to_other_config") => SetMap(Get(table, S(1)), "other_config", S(2), S(3)),
            (_, "remove_from_other_config") => SetMap(Get(table, S(1)), "other_config", S(2), null),
            ("host", "get_server_certificate") => HostCertificatePem,
            ("VM", "snapshot") => Snapshot(S(1), S(2), p.Count > 3 ? (JsonArray)p[3]! : null),
            ("VM", "checkpoint") => Checkpoint(S(1), S(2)),
            ("VM", "destroy") => DestroyVm(S(1)),
            ("VM", "power_state_reset") => PowerStateReset(S(1)),
            ("VM", "set_name_label") => Set(Get("VM", S(1)), "name_label", S(2)),
            ("VM", "set_affinity") => Set(Get("VM", S(1)), "affinity", S(2)),
            ("VM", "set_ha_restart_priority") => Set(Get("VM", S(1)), "ha_restart_priority", S(2)),
            ("VM", "start" or "start_on") => Start(S(1), call == "start_on" ? S(2) : HostRef),
            ("VM", "clean_shutdown" or "hard_shutdown") => Shutdown(S(1)),
            ("VM", "resume" or "resume_on") => Resume(S(1)),
            ("VM", "set_is_a_template") => Set(Get("VM", S(1)), "is_a_template", p[2]!.GetValue<bool>()),
            ("VDI", "enable_cbt") => Set(Get("VDI", S(1)), "cbt_enabled", true),
            ("VDI", "list_changed_blocks") => ListChangedBlocks(S(1), S(2)),
            ("message", "get") => Messages(S(1), S(2), S(3)),
            ("VDI", "data_destroy") => DataDestroy(S(1)),
            ("VBD", "destroy") => DestroyVbd(S(1)),
            ("VDI", "destroy") => DestroyVdi(S(1)),
            ("VDI", "get_nbd_info") => NbdInfo(S(1)),
            ("VDI", "create") => CreateVdi((JsonObject)p[1]!),
            ("VIF", "destroy") => DestroyVif(S(1)),
            ("VIF", "create") => CreateVif((JsonObject)p[1]!),
            ("VM", "clone") => CloneTemplate(S(1), S(2)),
            ("VM", "set_name_description") => Set(Get("VM", S(1)), "name_description", S(2)),
            ("VM", "set_VCPUs_max") => SetVcpus(S(1), "VCPUs_max", S(2)),
            ("VM", "set_VCPUs_at_startup") => SetVcpus(S(1), "VCPUs_at_startup", S(2)),
            ("VM", "set_memory_limits") => SetMemory(S(1), S(2), S(3), S(4), S(5)),
            ("VM", "set_HVM_boot_params") => Set(Get("VM", S(1)), "HVM_boot_params", p[2]!.DeepClone()),
            ("VM", "add_to_platform") => SetMap(Get("VM", S(1)), "platform", S(2), S(3)),
            ("VM", "remove_from_platform") => SetMap(Get("VM", S(1)), "platform", S(2), null),
            ("VBD", "create") => CreateVbd((JsonObject)p[1]!),
            ("task", "create") => Add("task", new JsonObject { ["name_label"] = S(1), ["status"] = "pending", ["progress"] = 0.0, ["result"] = string.Empty }),
            ("task", "destroy") => Remove("task", S(1)),
            ("task", "cancel") => Set(Get("task", S(1)), "status", "cancelled"),
            _ => throw new FakeXapiError("MESSAGE_METHOD_UNKNOWN", method),
        };

        return isAsync ? CompletedTask(result?.ToString() ?? string.Empty) : result;
    }

    /// <summary>message.get(cls, obj_uuid, since): the object's messages from <c>since</c> on, as a map ref → record.</summary>
    private JsonObject Messages(string cls, string objectUuid, string since)
    {
        var from = DateTimeOffset.ParseExact(since, "yyyyMMdd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        var result = new JsonObject();
        foreach (var (reference, message) in _tables["message"])
        {
            var at = DateTimeOffset.ParseExact(message["timestamp"]!.GetValue<string>(), "yyyyMMdd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
            if (message["cls"]!.GetValue<string>() == cls && message["obj_uuid"]!.GetValue<string>() == objectUuid && at >= from)
            {
                result[reference] = message.DeepClone();
            }
        }

        return result;
    }

    private JsonNode? Logout(string session)
    {
        _sessions.Remove(session);
        return null;
    }

    private static JsonNode? Set(JsonObject record, string field, JsonNode? value)
    {
        record[field] = value;
        return null;
    }

    private static JsonNode? SetMap(JsonObject record, string field, string key, string? value)
    {
        var map = record[field] as JsonObject ?? [];
        if (value is null)
        {
            map.Remove(key);
        }
        else
        {
            map[key] = value;
        }

        record[field] = map;
        return null;
    }

    private JsonNode? Remove(string table, string reference)
    {
        _tables[table].Remove(reference);
        return null;
    }

    /// <summary>What the guest tools report: the guest's IP addresses (VM_guest_metrics.networks).</summary>
    public void SetGuestAddresses(string vmUuid, params string[] addresses)
    {
        lock (_lock)
        {
            var networks = new JsonObject();
            for (var i = 0; i < addresses.Length; i++)
            {
                networks[addresses[i].Contains(':', StringComparison.Ordinal) ? $"{i}/ipv6/0" : $"{i}/ip"] = addresses[i];
            }

            var metrics = Add("VM_guest_metrics", new JsonObject { ["networks"] = networks });
            Get("VM", RefByUuid("VM", vmUuid)!)["guest_metrics"] = metrics;
        }
    }

    /// <summary>
    /// A VM created from a template without a VM generation id: <c>generation_id</c> is empty (read-only in XAPI), and
    /// its snapshots and imported copies get none either.
    /// </summary>
    public void RemoveGenerationId(string vmUuid)
    {
        lock (_lock)
        {
            Get("VM", RefByUuid("VM", vmUuid)!)["generation_id"] = string.Empty;
        }
    }

    /// <summary>Called when VM.snapshot runs (e.g. to check that the guest is frozen at that moment).</summary>
    public Action<string>? OnSnapshot { get; set; }

    /// <summary>Simulates XAPI before XCP-ng 8.3: VM.snapshot has no list of disks to leave out (ignore_vdis).</summary>
    public bool SnapshotWithoutIgnoreVdis { get; set; }

    /// <summary>Renames a disk (e.g. to mark it [NOBAK]).</summary>
    public void RenameDisk(string vdiUuid, string name)
    {
        lock (_lock)
        {
            Get("VDI", RefByUuid("VDI", vdiUuid))["name_label"] = name;
        }
    }

    /// <summary>
    /// Sets the bootable flag of the VBDs of a disk (Xen Orchestra, for one, sets it on a data disk added when it creates the
    /// VM), and with <paramref name="pv"/> makes its VM a PV guest, which boots from the disk so marked.
    /// </summary>
    public void SetBootable(string vdiUuid, bool bootable, bool pv = false)
    {
        lock (_lock)
        {
            var vdiRef = RefByUuid("VDI", vdiUuid);
            foreach (var vbd in _tables["VBD"].Values.Select(v => v.AsObject()).Where(v => v["VDI"]?.GetValue<string>() == vdiRef))
            {
                vbd["bootable"] = bootable;
                if (pv)
                {
                    Get("VM", vbd["VM"]!.GetValue<string>())["HVM_boot_policy"] = string.Empty;
                }
            }
        }
    }

    /// <summary>Sets the used space of the default storage (SrRef).</summary>
    /// <summary>Sets the power state of a VM (e.g. Halted, to check what a backup does with a VM that is off).</summary>
    public void SetPowerState(string vmUuid, string state)
    {
        lock (_lock)
        {
            _tables["VM"][RefByUuid("VM", vmUuid)]["power_state"] = state;
        }
    }

    public void SetStorageUsage(long physicalUtilisation)
    {
        lock (_lock)
        {
            Get("SR", SrRef)["physical_utilisation"] = physicalUtilisation;
        }
    }

    /// <summary>
    /// Like XAPI VM.checkpoint: only a running VM; all disks (no list of disks to leave out); the snapshot is Suspended and
    /// marked as a template, and holds the RAM image as its suspend VDI.
    /// </summary>
    private JsonNode? Checkpoint(string vmRef, string name)
    {
        var vm = Get("VM", vmRef);
        if (vm["power_state"]!.GetValue<string>() != "Running")
        {
            throw new FakeXapiError("VM_BAD_POWER_STATE", vmRef, "Running", vm["power_state"]!.GetValue<string>());
        }

        var snapRef = Snapshot(vmRef, name, null)!.GetValue<string>();
        var snapshot = Get("VM", snapRef);
        var suspendRef = Add("VDI", new JsonObject
        {
            ["name_label"] = $"Suspend image of {vm["name_label"]}",
            ["virtual_size"] = MemoryImageSize,
            ["SR"] = SrRef,
            ["cbt_enabled"] = false,
            ["type"] = "suspend",
            ["managed"] = true,
            ["is_a_snapshot"] = false,
            ["snapshot_of"] = "OpaqueRef:NULL",
            ["other_config"] = new JsonObject(),
        });
        _data[suspendRef] = InMemoryDisk.Random(MemoryImageSize, seed: _nextRef).Content;
        snapshot["power_state"] = "Suspended";
        snapshot["is_a_template"] = true;
        snapshot["suspend_VDI"] = suspendRef;
        Checkpoints++;
        return snapRef;
    }

    /// <summary>VM.checkpoint calls so far.</summary>
    public int Checkpoints { get; private set; }

    /// <summary>Like XAPI VM.resume: only a suspended VM; it runs again and its suspend image is gone.</summary>
    private JsonNode? Resume(string vmRef)
    {
        var vm = Get("VM", vmRef);
        if (vm["power_state"]!.GetValue<string>() != "Suspended")
        {
            throw new FakeXapiError("VM_BAD_POWER_STATE", vmRef, "Suspended", vm["power_state"]!.GetValue<string>());
        }

        ResumedImages.Add(_data[vm["suspend_VDI"]!.GetValue<string>()]);
        DropSuspendImage(vm);
        vm["power_state"] = "Running";
        return null;
    }

    /// <summary>Simulates a metadata import that creates a suspended VM halted (its memory image is not attached).</summary>
    public bool ImportIgnoresSuspendImage { get; set; }

    /// <summary>Simulates a pool that refuses to remove or add NICs of a suspended VM.</summary>
    public bool RefuseNicChangesWhenSuspended { get; set; }

    /// <summary>The memory images VMs resumed from (copies, in order).</summary>
    public List<byte[]> ResumedImages { get; } = [];

    /// <summary>A shutdown of a suspended VM throws its memory away (the suspend image is destroyed).</summary>
    private JsonNode? Shutdown(string vmRef)
    {
        var vm = Get("VM", vmRef);
        if (vm["power_state"]?.GetValue<string>() == "Suspended")
        {
            DropSuspendImage(vm);
        }

        vm["power_state"] = "Halted";
        vm["resident_on"] = "OpaqueRef:NULL";
        return null;
    }

    private JsonNode? Start(string vmRef, string hostRef)
    {
        var vm = Get("VM", vmRef);
        vm["power_state"] = "Running";
        vm["resident_on"] = hostRef;
        return null;
    }

    /// <summary>
    /// SR.scan of an NFS SR: the VHD files where its PBD points (uuid, virtual size), e.g. read through the backup server's
    /// NFS export. Each becomes a VDI unless it is one already.
    /// </summary>
    public Func<string, IReadOnlyDictionary<string, string>, IReadOnlyList<(string Uuid, long VirtualSize)>>? ScanNfsSr { get; set; }

    /// <summary>PBD.plug of an NFS SR fails with this storage manager message (as when the host cannot mount the export).</summary>
    public string? NfsAttachFails { get; set; }

    /// <summary>What happened to SRs (introduce, plug, scan, unplug, forget) and disks (pool_migrate), in order.</summary>
    public List<string> StorageEvents { get; } = [];

    private JsonNode SrRecord(string srRef)
    {
        var record = Get("SR", srRef).DeepClone().AsObject();
        record["VDIs"] = new JsonArray(_tables["VDI"].Where(v => v.Value["SR"]?.GetValue<string>() == srRef).Select(v => (JsonNode?)v.Key).ToArray());
        record["other_config"] ??= new JsonObject();
        return record;
    }

    private JsonNode IntroduceSr(string uuid, string name, string description, string type, string contentType, bool shared)
    {
        if (_tables["SR"].Values.Any(s => s["uuid"]?.GetValue<string>() == uuid))
        {
            throw new FakeXapiError("SR_UUID_EXISTS", uuid);
        }

        var srRef = Add("SR", new JsonObject
        {
            ["uuid"] = uuid,
            ["name_label"] = name,
            ["name_description"] = description,
            ["type"] = type,
            ["content_type"] = contentType,
            ["shared"] = shared,
            ["physical_size"] = 0L,
            ["physical_utilisation"] = 0L,
            ["PBDs"] = new JsonArray(),
            ["other_config"] = new JsonObject(),
            ["sm_config"] = new JsonObject(),
        });
        StorageEvents.Add($"introduce {name} ({uuid})");
        return srRef;
    }

    private JsonNode CreatePbd(JsonObject record)
    {
        var srRef = record["SR"]!.GetValue<string>();
        var pbdRef = Add("PBD", new JsonObject
        {
            ["host"] = record["host"]!.DeepClone(),
            ["SR"] = srRef,
            ["device_config"] = record["device_config"]?.DeepClone() ?? new JsonObject(),
            ["other_config"] = record["other_config"]?.DeepClone() ?? new JsonObject(),
            ["currently_attached"] = false,
        });
        ((JsonArray)Get("SR", srRef)["PBDs"]!).Add(pbdRef);
        return pbdRef;
    }

    private JsonNode? PlugPbd(string pbdRef, bool plug)
    {
        var pbd = Get("PBD", pbdRef);
        var sr = Get("SR", pbd["SR"]!.GetValue<string>());
        var config = pbd["device_config"] as JsonObject ?? [];
        if (plug && sr["type"]!.GetValue<string>() == "nfs" && NfsAttachFails is { } failure)
        {
            throw new FakeXapiError("SR_BACKEND_FAILURE_73", string.Empty, $"NFS mount error [opterr={failure}]", string.Empty);
        }

        pbd["currently_attached"] = plug;
        StorageEvents.Add(plug ? $"plug {config["server"]}:{config["serverpath"]}" : $"unplug {sr["name_label"]}");
        return null;
    }

    private JsonNode? DestroyPbd(string pbdRef)
    {
        var pbd = Get("PBD", pbdRef);
        if (pbd["currently_attached"]!.GetValue<bool>())
        {
            throw new FakeXapiError("OPERATION_NOT_ALLOWED", "PBD is currently attached");
        }

        var list = (JsonArray)Get("SR", pbd["SR"]!.GetValue<string>())["PBDs"]!;
        list.Remove(list.First(n => n!.GetValue<string>() == pbdRef));
        _tables["PBD"].Remove(pbdRef);
        return null;
    }

    private JsonNode? ScanSr(string srRef)
    {
        var sr = Get("SR", srRef);
        var pbd = ((JsonArray)sr["PBDs"]!).Select(n => Get("PBD", n!.GetValue<string>())).FirstOrDefault(b => b["currently_attached"]!.GetValue<bool>())
            ?? throw new FakeXapiError("SR_HAS_NO_PBDS", srRef);
        var config = (pbd["device_config"] as JsonObject ?? []).ToDictionary(kv => kv.Key, kv => kv.Value?.ToString() ?? string.Empty, StringComparer.Ordinal);
        var files = sr["type"]!.GetValue<string>() == "nfs" ? ScanNfsSr?.Invoke(sr["uuid"]!.GetValue<string>(), config) ?? [] : [];
        foreach (var (uuid, size) in files.Where(f => !_tables["VDI"].Values.Any(v => v["uuid"]?.GetValue<string>() == f.Uuid)))
        {
            Add("VDI", new JsonObject
            {
                ["uuid"] = uuid,
                ["name_label"] = string.Empty,
                ["virtual_size"] = size,
                ["SR"] = srRef,
                ["cbt_enabled"] = false,
                ["type"] = "user",
                ["managed"] = true,
                ["is_a_snapshot"] = false,
                ["snapshot_of"] = "OpaqueRef:NULL",
                ["other_config"] = new JsonObject(),
            });
        }

        StorageEvents.Add($"scan {sr["name_label"]}: {files.Count} disk(s)");
        return null;
    }

    private JsonNode? ForgetSr(string srRef)
    {
        var sr = Get("SR", srRef);
        if (((JsonArray)sr["PBDs"]!).Count > 0)
        {
            throw new FakeXapiError("SR_HAS_PBD", srRef);
        }

        foreach (var vdi in _tables["VDI"].Where(v => v.Value["SR"]?.GetValue<string>() == srRef).Select(v => v.Key).ToList())
        {
            _tables["VDI"].Remove(vdi);
            _data.Remove(vdi);
        }

        _tables["SR"].Remove(srRef);
        StorageEvents.Add($"forget {sr["name_label"]}");
        return null;
    }

    /// <summary>Live storage migration of a running VM's disk: a new VDI on the target SR takes over the VBDs; the old one goes.</summary>
    private JsonNode PoolMigrate(string vdiRef, string srRef)
    {
        var vdi = Get("VDI", vdiRef);
        var target = Get("SR", srRef);
        var vbds = _tables["VBD"].Where(v => v.Value["VDI"]?.GetValue<string>() == vdiRef).ToList();
        if (vbds.Any(v => Get("VM", v.Value["VM"]!.GetValue<string>())["power_state"]!.GetValue<string>() != "Running"))
        {
            throw new FakeXapiError("VM_BAD_POWER_STATE", "the VM is not running");
        }

        var size = vdi["virtual_size"]!.GetValue<long>();
        var copyRef = Add("VDI", new JsonObject
        {
            ["name_label"] = vdi["name_label"]!.DeepClone(),
            ["virtual_size"] = size,
            ["SR"] = srRef,
            ["cbt_enabled"] = false,
            ["type"] = "user",
            ["managed"] = true,
            ["is_a_snapshot"] = false,
            ["snapshot_of"] = "OpaqueRef:NULL",
            ["other_config"] = vdi["other_config"]?.DeepClone() ?? new JsonObject(),
        });
        _data[copyRef] = _data.TryGetValue(vdiRef, out var data) ? data : new byte[size];
        foreach (var (_, vbd) in vbds)
        {
            vbd["VDI"] = copyRef;
        }

        _tables["VDI"].Remove(vdiRef);
        _data.Remove(vdiRef);
        StorageEvents.Add($"pool_migrate {vdi["uuid"]} to {target["name_label"]}");
        return copyRef;
    }

    private void DropSuspendImage(JsonObject vm)
    {
        if (vm["suspend_VDI"]?.GetValue<string>() is { } suspendRef && _tables["VDI"].ContainsKey(suspendRef))
        {
            _tables["VDI"].Remove(suspendRef);
            _data.Remove(suspendRef);
        }

        vm["suspend_VDI"] = "OpaqueRef:NULL";
    }

    private JsonNode? Snapshot(string vmRef, string name, JsonArray? ignoredVdis)
    {
        if (ignoredVdis is not null && SnapshotWithoutIgnoreVdis)
        {
            throw new FakeXapiError("MESSAGE_PARAMETER_COUNT_MISMATCH", "VM.snapshot", "3", "4");
        }

        var ignored = ignoredVdis?.Select(n => n!.GetValue<string>()).ToHashSet(StringComparer.Ordinal) ?? [];
        OnSnapshot?.Invoke(name);
        var vm = Get("VM", vmRef);
        _generation++;
        var snapRef = Add("VM", new JsonObject
        {
            ["name_label"] = name,
            ["name_description"] = string.Empty,
            ["is_a_template"] = false,
            ["is_control_domain"] = false,
            ["is_a_snapshot"] = true,
            ["snapshot_of"] = vmRef,
            ["power_state"] = "Halted",
            ["VCPUs_max"] = vm["VCPUs_max"]!.DeepClone(),
            ["memory_static_max"] = vm["memory_static_max"]!.DeepClone(),
            ["VBDs"] = new JsonArray(),
            ["VIFs"] = new JsonArray(),
            ["other_config"] = new JsonObject(),
            ["snapshot_time"] = XapiTime(DateTimeOffset.UtcNow),
        });
        var captured = DateTimeOffset.UtcNow;
        foreach (var vbdRef in ((JsonArray)vm["VBDs"]!).Select(n => n!.GetValue<string>()))
        {
            var vbd = Get("VBD", vbdRef);
            var sourceRef = vbd["VDI"]!.GetValue<string>();
            if (ignored.Contains(sourceRef))
            {
                continue;
            }

            var source = Get("VDI", sourceRef);
            var snapVdi = Add("VDI", new JsonObject
            {
                ["name_label"] = source["name_label"]!.DeepClone(),
                ["virtual_size"] = source["virtual_size"]!.DeepClone(),
                ["SR"] = source["SR"]!.DeepClone(),
                ["cbt_enabled"] = source["cbt_enabled"]!.DeepClone(),
                ["type"] = "user",
                ["managed"] = true,
                ["is_a_snapshot"] = true,
                ["snapshot_of"] = sourceRef,
                ["other_config"] = new JsonObject(),
                ["cbt_generation"] = _generation,
                ["snapshot_time"] = XapiTime(captured),
            });
            captured += DiskSnapshotInterval;
            _data[snapVdi] = (byte[])_data[sourceRef].Clone();
            if (IsLvhd(source["SR"]!.GetValue<string>()))
            {
                // Like the LVHD storage manager: the disk's data becomes a hidden base copy, the VM's disk and the snapshot
                // become differencing leaves on it (the snapshot one deflated).
                var baseRef = Add("VDI", new JsonObject
                {
                    ["name_label"] = "base copy",
                    ["virtual_size"] = source["virtual_size"]!.DeepClone(),
                    ["SR"] = source["SR"]!.DeepClone(),
                    ["type"] = "user",
                    ["managed"] = false,
                    ["is_a_snapshot"] = false,
                    ["snapshot_of"] = "OpaqueRef:NULL",
                    ["other_config"] = new JsonObject(),
                    ["physical_utilisation"] = source["virtual_size"]!.GetValue<long>() + LvhdOverhead,
                    ["sm_config"] = source["sm_config"]?.DeepClone() ?? new JsonObject(),
                });
                _data[baseRef] = (byte[])_data[sourceRef].Clone();
                var baseUuid = _tables["VDI"][baseRef]["uuid"]!.GetValue<string>();
                source["sm_config"] = new JsonObject { ["vhd-parent"] = baseUuid };
                var snapshot = _tables["VDI"][snapVdi];
                snapshot["sm_config"] = new JsonObject { ["vhd-parent"] = baseUuid };
                snapshot["physical_utilisation"] = LvhdOverhead;
            }
            AddVbd(snapRef, snapVdi, vbd["userdevice"]!.GetValue<string>(), vbd["bootable"]!.GetValue<bool>());
        }

        // Like XAPI: the snapshot has copies of the VM's NICs (same network and MAC).
        foreach (var vif in ((JsonArray?)vm["VIFs"] ?? []).Select(n => Get("VIF", n!.GetValue<string>())))
        {
            var copy = Add("VIF", new JsonObject
            {
                ["device"] = vif["device"]!.DeepClone(), ["network"] = vif["network"]!.DeepClone(), ["VM"] = snapRef,
                ["MAC"] = vif["MAC"]!.DeepClone(), ["MTU"] = vif["MTU"]!.DeepClone(),
            });
            ((JsonArray)Get("VM", snapRef)["VIFs"]!).Add(copy);
        }

        return snapRef;
    }

    private JsonNode? ListChangedBlocks(string fromRef, string toRef)
    {
        if (ChangedBlocksError is { } error)
        {
            throw error;
        }

        var from = Get("VDI", fromRef);
        var to = Get("VDI", toRef);
        var source = to["snapshot_of"]!.GetValue<string>();
        if (from["snapshot_of"]!.GetValue<string>() != source || from["cbt_generation"] is null)
        {
            throw new FakeXapiError("VDI_NOT_IN_SAME_CHAIN", fromRef, toRef);
        }

        if (!Get("VDI", source)["cbt_enabled"]!.GetValue<bool>())
        {
            throw new FakeXapiError("VDI_NO_CBT_METADATA", source);
        }

        var g1 = from["cbt_generation"]!.GetValue<long>();
        var g2 = to["cbt_generation"]!.GetValue<long>();
        var changed = _writes.GetValueOrDefault(source, []).Where(w => w.Generation > g1 && w.Generation <= g2).Select(w => w.Extent);
        return Convert.ToBase64String(CbtBitmap.Encode(changed, to["virtual_size"]!.GetValue<long>(), ChangedBlocksBitOrder));
    }

    /// <summary>VDI records list their VBDs like XAPI does (derived from the VBD table).</summary>
    private JsonNode VdiRecord(string vdiRef)
    {
        var record = Get("VDI", vdiRef).DeepClone().AsObject();
        record["VBDs"] = new JsonArray(_tables["VBD"].Where(v => v.Value["VDI"]?.GetValue<string>() == vdiRef).Select(v => (JsonNode?)v.Key).ToArray());
        return record;
    }

    private JsonNode? DataDestroy(string vdiRef)
    {
        var vdi = Get("VDI", vdiRef);
        if (!vdi["cbt_enabled"]!.GetValue<bool>())
        {
            throw new FakeXapiError("VDI_NO_CBT_METADATA", vdiRef);
        }

        // Like XAPI: the VDI must not have any VBD left, attached or not (e.g. the VBD of its snapshot VM).
        if (_tables["VBD"].Any(v => v.Value["VDI"]?.GetValue<string>() == vdiRef))
        {
            throw new FakeXapiError("VDI_IN_USE", vdiRef, "data_destroy");
        }

        if (DataDestroyInUse > 0)
        {
            if (DataDestroyInUse != int.MaxValue)
            {
                DataDestroyInUse--;
            }

            throw new FakeXapiError("VDI_IN_USE", vdiRef, "data_destroy");
        }

        if (_nbd.TryGetValue(vdiRef, out var server))
        {
            if (server.ActiveConnections > 0)
            {
                throw new FakeXapiError("VDI_IN_USE", vdiRef, "data_destroy");
            }

            _nbd.Remove(vdiRef);
            _ = server.DisposeAsync().AsTask();
        }

        vdi["type"] = "cbt_metadata";
        _data.Remove(vdiRef);
        return null;
    }

    private JsonNode? DestroyVdi(string vdiRef)
    {
        Get("VDI", vdiRef);
        _tables["VDI"].Remove(vdiRef);
        _data.Remove(vdiRef);
        if (_nbd.Remove(vdiRef, out var server))
        {
            _ = server.DisposeAsync().AsTask();
        }

        return null;
    }

    private JsonNode? DestroyVbd(string vbdRef)
    {
        var vbd = Get("VBD", vbdRef);
        if (vbd["currently_attached"]?.GetValue<bool>() == true)
        {
            throw new FakeXapiError("OPERATION_NOT_ALLOWED", "VBD is currently attached");
        }

        if (Get("VM", vbd["VM"]!.GetValue<string>())["VBDs"] is JsonArray vmVbds)
        {
            foreach (var item in vmVbds.Where(n => n!.GetValue<string>() == vbdRef).ToList())
            {
                vmVbds.Remove(item);
            }
        }

        _tables["VBD"].Remove(vbdRef);
        return null;
    }

    /// <summary>The UUIDs of the VMs whose power state was reset (VM.power_state_reset), in call order.</summary>
    public List<string> PowerStateResets { get; } = [];

    /// <summary>
    /// Like XAPI: sets the VM halted and its devices detached, in the database only. XAPI refuses it for a VM whose domain
    /// runs; the fake for a VM that is Running or Paused.
    /// </summary>
    private JsonNode? PowerStateReset(string vmRef)
    {
        var vm = Get("VM", vmRef);
        if (vm["power_state"]?.GetValue<string>() is "Running" or "Paused")
        {
            throw new FakeXapiError("OPERATION_NOT_ALLOWED", "the VM is running");
        }

        vm["power_state"] = "Halted";
        foreach (var vbdRef in ((JsonArray)vm["VBDs"]!).Select(n => n!.GetValue<string>()))
        {
            Get("VBD", vbdRef)["currently_attached"] = false;
            Get("VBD", vbdRef)["reserved"] = false;
        }

        PowerStateResets.Add(vm["uuid"]!.GetValue<string>());
        return null;
    }

    private JsonNode? DestroyVm(string vmRef)
    {
        var vm = Get("VM", vmRef);
        if (vm["power_state"]?.GetValue<string>() == "Suspended" && vm["is_a_snapshot"]?.GetValue<bool>() != true)
        {
            throw new FakeXapiError("VM_BAD_POWER_STATE", vmRef, "Halted", "Suspended");
        }

        foreach (var vbd in ((JsonArray)vm["VBDs"]!).Select(n => n!.GetValue<string>()))
        {
            _tables["VBD"].Remove(vbd);
        }

        foreach (var vif in ((JsonArray?)vm["VIFs"] ?? []).Select(n => n!.GetValue<string>()))
        {
            _tables["VIF"].Remove(vif);
        }

        _tables["VM"].Remove(vmRef);
        return null;
    }

    private JsonNode NbdInfo(string vdiRef)
    {
        var vdi = Get("VDI", vdiRef);
        if (vdi["type"]!.GetValue<string>() == "cbt_metadata")
        {
            throw new FakeXapiError("VDI_INCOMPATIBLE_TYPE", vdiRef, "cbt_metadata");
        }

        if (!NbdEnabled)
        {
            return new JsonArray();
        }

        if (!_nbd.TryGetValue(vdiRef, out var server))
        {
            server = new InProcessNbdServer(_data[vdiRef], new NbdTestServerOptions { RequireTls = true, ExportName = $"token-{vdiRef}" });
            _nbd[vdiRef] = server;
        }

        var cert = server.Certificate.ExportCertificatePem();
        var endpoints = new JsonArray();
        foreach (var (address, port) in UnreachableNbdEndpoints)
        {
            endpoints.Add(new JsonObject { ["address"] = address, ["port"] = port, ["cert"] = cert, ["exportname"] = $"token-{vdiRef}", ["subject"] = "localhost" });
        }

        if (NbdReachable)
        {
            endpoints.Add(new JsonObject
            {
                ["address"] = "127.0.0.1",
                ["port"] = server.Port,
                ["cert"] = cert,
                ["exportname"] = $"token-{vdiRef}",
                ["subject"] = "localhost",
            });
        }

        return endpoints;
    }

    private JsonNode CreateVdi(JsonObject record)
    {
        var size = long.Parse(record["virtual_size"]!.ToString(), CultureInfo.InvariantCulture);
        var vdiRef = Add("VDI", new JsonObject
        {
            ["name_label"] = record["name_label"]!.DeepClone(),
            ["virtual_size"] = size,
            ["SR"] = record["SR"]!.DeepClone(),
            ["cbt_enabled"] = false,
            ["type"] = record["type"]?.DeepClone() ?? "user",
            ["managed"] = true,
            ["is_a_snapshot"] = false,
            ["snapshot_of"] = "OpaqueRef:NULL",
            ["other_config"] = record["other_config"]?.DeepClone() ?? new JsonObject(),
        });
        _data[vdiRef] = new byte[size];
        return vdiRef;
    }

    private JsonNode? DestroyVif(string vifRef)
    {
        var vif = Get("VIF", vifRef);
        var vm = Get("VM", vif["VM"]!.GetValue<string>());
        if (RefuseNicChangesWhenSuspended && vm["power_state"]?.GetValue<string>() == "Suspended")
        {
            throw new FakeXapiError("VM_BAD_POWER_STATE", vif["VM"]!.GetValue<string>(), "Halted", "Suspended");
        }

        var list = (JsonArray)vm["VIFs"]!;
        var item = list.First(n => n!.GetValue<string>() == vifRef);
        list.Remove(item);
        _tables["VIF"].Remove(vifRef);
        return null;
    }

    private JsonNode CreateVif(JsonObject record)
    {
        var mac = record["MAC"]!.GetValue<string>();
        if (string.IsNullOrEmpty(mac))
        {
            mac = string.Join(':', RandomNumberGenerator.GetBytes(6).Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
        }

        var vifRef = Add("VIF", new JsonObject
        {
            ["device"] = record["device"]!.DeepClone(),
            ["network"] = record["network"]!.DeepClone(),
            ["VM"] = record["VM"]!.DeepClone(),
            ["MAC"] = mac,
            ["MTU"] = long.Parse(record["MTU"]!.ToString(), CultureInfo.InvariantCulture),
            ["locking_mode"] = record["locking_mode"]?.DeepClone() ?? "network_default",
        });
        ((JsonArray)Get("VM", record["VM"]!.GetValue<string>())["VIFs"]!).Add(vifRef);
        return vifRef;
    }

    private byte[] ExportMetadata(string vmUuid)
    {
        var vmRef = RefByUuid("VM", vmUuid);
        var vm = Get("VM", vmRef);
        var export = new JsonObject
        {
            ["vm"] = vm.DeepClone(),
            ["vbds"] = new JsonArray(((JsonArray)vm["VBDs"]!).Select(n => Get("VBD", n!.GetValue<string>())).Select(vbd => (JsonNode?)new JsonObject
            {
                ["userdevice"] = vbd["userdevice"]!.DeepClone(),
                ["bootable"] = vbd["bootable"]!.DeepClone(),
                ["vdi_uuid"] = Get("VDI", vbd["VDI"]!.GetValue<string>())["uuid"]!.DeepClone(),
            }).ToArray()),
            ["vifs"] = new JsonArray(((JsonArray)vm["VIFs"]!).Select(n => Get("VIF", n!.GetValue<string>())).Select(vif => (JsonNode?)new JsonObject
            {
                ["device"] = vif["device"]!.DeepClone(),
                ["network_uuid"] = Get("network", vif["network"]!.GetValue<string>())["uuid"]!.DeepClone(),
                ["MAC"] = vif["MAC"]!.DeepClone(),
                ["MTU"] = vif["MTU"]!.DeepClone(),
            }).ToArray()),
        };
        if (vm["power_state"]?.GetValue<string>() == "Suspended" && vm["suspend_VDI"]?.GetValue<string>() is { } suspendRef && _tables["VDI"].ContainsKey(suspendRef))
        {
            export["suspend_vdi_uuid"] = Get("VDI", suspendRef)["uuid"]!.DeepClone();
        }

        return Encoding.UTF8.GetBytes(export.ToJsonString());
    }

    /// <summary>Simulates a pool whose metadata import keeps the VM generation id (the restore must warn).</summary>
    public bool ImportKeepsGenerationId { get; set; }

    private static string FreshGenerationId() =>
        $"{BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8)) >> 1}:{BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8)) >> 1}";

    private string ImportMetadata(byte[] body, bool restore, IReadOnlyDictionary<string, string> vdiMap)
    {
        var export = JsonNode.Parse(body)!.AsObject();
        var vm = (JsonObject)export["vm"]!.DeepClone();
        var uuid = vm["uuid"]!.GetValue<string>();
        if (restore && _tables["VM"].Values.Any(v => v["uuid"]!.GetValue<string>() == uuid))
        {
            throw new FakeXapiError("DUPLICATE_VM", uuid);
        }

        vm["uuid"] = restore ? uuid : Guid.NewGuid().ToString();
        vm["power_state"] = "Halted";
        vm["suspend_VDI"] = "OpaqueRef:NULL";
        vm["is_a_snapshot"] = false;
        vm["snapshot_of"] = "OpaqueRef:NULL";
        if (export["suspend_vdi_uuid"]?.GetValue<string>() is { } suspendUuid && !ImportIgnoresSuspendImage)
        {
            var mappedSuspend = vdiMap.TryGetValue(suspendUuid, out var newSuspend) ? newSuspend : throw new FakeXapiError("VDI_MISSING", suspendUuid);
            vm["power_state"] = "Suspended";
            vm["suspend_VDI"] = RefByUuid("VDI", mappedSuspend);
        }

        // Like XAPI: a metadata import (not a live migration) gets a fresh VM generation id, unless it is disabled ("0:0").
        if (!ImportKeepsGenerationId && vm["generation_id"]?.GetValue<string>() is { Length: > 0 } generation && generation != "0:0")
        {
            vm["generation_id"] = FreshGenerationId();
        }

        vm["VBDs"] = new JsonArray();
        vm["VIFs"] = new JsonArray();
        vm["other_config"] = new JsonObject();
        var vmRef = Add("VM", vm);
        foreach (var vbd in ((JsonArray)export["vbds"]!).OfType<JsonObject>())
        {
            var oldUuid = vbd["vdi_uuid"]!.GetValue<string>();
            var newUuid = vdiMap.TryGetValue(oldUuid, out var mapped) ? mapped : throw new FakeXapiError("VDI_MISSING", oldUuid);
            var vbdRef = AddVbd(vmRef, RefByUuid("VDI", newUuid), vbd["userdevice"]!.GetValue<string>(), vbd["bootable"]!.GetValue<bool>());

            // Like XAPI (XCP-ng 8.3, metadata of a VM that ran at the backup): the new, halted VM's disks come "attached", so
            // XAPI refuses VBD.destroy until VM.power_state_reset.
            Get("VBD", vbdRef)["currently_attached"] = true;
        }

        foreach (var vif in ((JsonArray)export["vifs"]!).OfType<JsonObject>())
        {
            // Like XAPI: an import that is not a restore gives a generated MAC a new value.
            var vifRef = Add("VIF", new JsonObject
            {
                ["device"] = vif["device"]!.DeepClone(),
                ["network"] = RefByUuid("network", vif["network_uuid"]!.GetValue<string>()),
                ["VM"] = vmRef,
                ["MAC"] = restore ? vif["MAC"]!.DeepClone() : string.Join(':', RandomNumberGenerator.GetBytes(6).Select(b => b.ToString("x2", CultureInfo.InvariantCulture))),
                ["MTU"] = vif["MTU"]!.DeepClone(),
            });
            ((JsonArray)vm["VIFs"]!).Add(vifRef);
        }

        return vmRef;
    }

    private sealed class Handler(FakeXenPool pool) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
            if (path == "jsonrpc")
            {
                return await JsonRpcAsync(request, cancellationToken);
            }

            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            lock (pool._lock)
            {
                if (query["session_id"] is not { } session || !pool._sessions.ContainsKey(session))
                {
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);
                }

                switch (path)
                {
                    case "export_metadata":
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(pool.ExportMetadata(query["uuid"]!)) };

                    case "export_raw_vdi" when request.Method == HttpMethod.Get:
                        var format = query["format"] ?? "raw";
                        pool.ExportRequests.Add(format);
                        var source = pool._data[query["vdi"]!];
                        var exported = format switch
                        {
                            "raw" => (byte[])source.Clone(),
                            "vhd" => VhdTestImage.Create(source, pool.VhdExport),
                            _ => null,
                        };
                        if (exported is null)
                        {
                            return new HttpResponseMessage(HttpStatusCode.BadRequest);
                        }

                        if (pool.TruncateExportAfterBytes is { } cut && cut < exported.Length)
                        {
                            exported = exported[..cut];
                        }
                        else if (query["task_id"] is { } exportTask)
                        {
                            Complete(exportTask, string.Empty);
                        }

                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(exported) };

                    case "import_raw_vdi":
                        var vdi = pool.Get("VDI", query["vdi"]!);
                        var importFormat = query["format"] ?? "raw";
                        pool.ImportRequests.Add((importFormat, body.LongLength));
                        byte[] imported;
                        try
                        {
                            imported = importFormat switch
                            {
                                "raw" => body,
                                "vhd" => VhdTestImage.Read(body),
                                _ => throw new InvalidDataException($"Unknown format {importFormat}."),
                            };
                        }
                        catch (InvalidDataException)
                        {
                            return new HttpResponseMessage(HttpStatusCode.BadRequest);
                        }

                        if (imported.LongLength != vdi["virtual_size"]!.GetValue<long>())
                        {
                            return new HttpResponseMessage(HttpStatusCode.BadRequest);
                        }

                        pool._data[query["vdi"]!] = imported;
                        Complete(query["task_id"]!, string.Empty);
                        return new HttpResponseMessage(HttpStatusCode.OK);

                    case "import_metadata":
                        var map = query.AllKeys.Where(k => k is not null && k.StartsWith("vdi:", StringComparison.Ordinal))
                            .ToDictionary(k => k![4..], k => query[k]!);
                        try
                        {
                            var vmRef = pool.ImportMetadata(body, query["restore"] == "true", map);
                            Complete(query["task_id"]!, $"<array><data><value>{vmRef}</value></data></array>");
                        }
                        catch (FakeXapiError error)
                        {
                            var task = pool.Get("task", query["task_id"]!);
                            task["status"] = "failure";
                            task["error_info"] = new JsonArray(error.Code);
                        }

                        return new HttpResponseMessage(HttpStatusCode.OK);
                }
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private void Complete(string taskRef, string result)
        {
            var task = pool.Get("task", taskRef);
            task["status"] = "success";
            task["progress"] = 1.0;
            task["result"] = $"<value>{result}</value>";
        }

        private async Task<HttpResponseMessage> JsonRpcAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
            var response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = body["id"]!.DeepClone() };
            try
            {
                lock (pool._lock)
                {
                    response["result"] = pool.Invoke(body["method"]!.GetValue<string>(), body["params"]!.AsArray())?.DeepClone();
                }
            }
            catch (FakeXapiError error)
            {
                response["error"] = new JsonObject
                {
                    ["code"] = 1,
                    ["message"] = error.Code,
                    ["data"] = new JsonArray(error.Parameters.Select(p => (JsonNode?)p).ToArray()),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response.ToJsonString(), Encoding.UTF8, "application/json") };
        }
    }
}
