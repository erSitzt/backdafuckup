using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Backdafuckup.Testing.Vim;

/// <summary>
/// Managed proxy VMs in the fake lab: generic service tickets, the ESXi host's datastore HTTP PUT (<c>/folder</c>), templates,
/// clones, datastore file deletion and the privilege check, as spike S2 saw them on vCenter 7.0.3.
/// </summary>
public sealed partial class FakeVsphereLab
{
    private readonly Dictionary<string, (string Method, string Url)> _tickets = new(StringComparer.Ordinal);
    private readonly HashSet<string> _uploadedDisks = new(StringComparer.Ordinal);
    private int _nextDevice2 = 3000;

    /// <summary>
    /// The datastores' files ("[datastore] path" → content): those PUT to a host's <c>/folder</c>, and the <c>.vmx</c> and
    /// <c>.nvram</c> of the lab's VMs. A flat disk's content lives in its disk instead.
    /// </summary>
    public Dictionary<string, byte[]> DatastoreFiles { get; } = new(StringComparer.Ordinal);

    /// <summary>Datastore files removed with DeleteDatastoreFile_Task.</summary>
    public List<string> DeletedDatastoreFiles { get; } = [];

    /// <summary>Privileges the account lacks, as "entity id:privilege"; what an entity lacks, the entities in it lack too (permissions propagate).</summary>
    public HashSet<string> MissingPrivileges { get; } = new(StringComparer.Ordinal);

    /// <summary>Runs when a VM is powered on, outside the lab's lock (a managed proxy VM's agent starts then).</summary>
    public Action<(string Type, string Value)>? OnPoweredOn { get; set; }

    /// <summary>CloneVM_Task fails (no space).</summary>
    public bool CloneFails { get; set; }

    /// <summary>
    /// The guest locked its CD-ROM door (udev does while a medium is in): disconnecting the CD of a running VM raises the
    /// question and the reconfiguration waits for the answer.
    /// </summary>
    public bool CdromDoorLocked { get; set; }

    /// <summary>Editing a CD-ROM fails (GenericVmConfigFault, as when vCenter gave up waiting for the answer).</summary>
    public bool CdromEditFails { get; set; }

    /// <summary>Uploading a template's flat disk fails (the host answers 500), so its making stops half-way.</summary>
    public bool FlatUploadFails { get; set; }

    /// <summary>The host answers HTTP 500 to a PUT of any <c>.nvram</c> file.</summary>
    public bool NvramUploadFails { get; set; }

    /// <summary>vCenter's question when a locked CD-ROM is disconnected: Yes overrides the lock, No keeps the CD.</summary>
    private void AskCdromLocked((string Type, string Value) vm)
    {
        const string Text = "The guest operating system has locked the CD-ROM door and is probably using the CD-ROM, which can prevent the guest from recognizing " +
                            "media changes. If possible, eject the CD-ROM from inside the guest before disconnecting.\nDisconnect anyway and override the lock?";
        Vcenter.Set(vm, "runtime.question", Val.Obj("val", "VirtualMachineQuestionInfo",
            Val.F("id", "_vmx2"),
            Val.F("text", Text),
            Val.Obj("choice", "ChoiceOption", Choice("0", "button.yes", "Yes"), Choice("1", "button.no", "No"), Val.F("defaultIndex", "0")),
            Val.Obj("message", "VirtualMachineMessage", Val.F("id", "msg.cdromdisconnect.locked"), Val.F("text", Text))));
        Events.Add($"cdrom-locked {Vcenter.Name(vm)}");

        static XElement Choice(string key, string label, string summary) =>
            Val.Obj("choiceInfo", "ElementDescription", Val.F("label", label), Val.F("summary", summary), Val.F("key", key));
    }

    /// <summary>Uploads to the hosts' <c>/folder</c> answered so far.</summary>
    public int FolderPuts { get; private set; }

    /// <summary>The ISO a VM's CD-ROM holds, or null.</summary>
    public byte[]? CdromImage((string Type, string Value) vm)
    {
        lock (_lock)
        {
            var file = _devices.GetValueOrDefault(vm.Value)?.Where(d => d.Attribute(FakeVcenter.Xsi + "type")?.Value == "VirtualCdrom")
                .Select(d => d.Element(FakeVcenter.Ns + "backing")?.Element(FakeVcenter.Ns + "fileName")?.Value).FirstOrDefault(f => f is not null);
            return file is not null && DatastoreFiles.TryGetValue(file, out var data) ? data : null;
        }
    }

    /// <summary>The disk files of a VM: file name and size.</summary>
    public IReadOnlyList<(string FileName, long Capacity)> VmDiskSizes((string Type, string Value) vm)
    {
        lock (_lock)
        {
            return [.. DisksOf(vm).Select(d => (d.FileName, d.Capacity))];
        }
    }

    /// <summary>The content of a disk file of a VM.</summary>
    public byte[] DiskContent((string Type, string Value) vm, int index)
    {
        lock (_lock)
        {
            return File.ReadAllBytes(DisksOf(vm)[index].File);
        }
    }

    private void AddManagedProxySupport()
    {
        Vcenter.Set(Cluster, "host", Val.Array("ArrayOfManagedObjectReference", [Val.Mor("ManagedObjectReference", Host)]));
        Vcenter.Set(Cluster, "datastore", Val.Array("ArrayOfManagedObjectReference", [Val.Mor("ManagedObjectReference", Datastore)]));
        Vcenter.Set(Cluster, "network", Val.Array("ArrayOfManagedObjectReference", [Val.Mor("ManagedObjectReference", Network)]));
        var sessionManager = ("SessionManager", "SessionManager");
        if (!Vcenter.Exists(sessionManager))
        {
            Vcenter.Add(sessionManager.Item1, sessionManager.Item2);
        }

        Vcenter.Set(sessionManager, "currentSession", Val.Obj("val", "UserSession", Val.F("key", "52b1e0f4-session"), Val.F("userName", Vcenter.UserName)));

        Vcenter.On("AcquireGenericServiceTicket", request =>
        {
            var spec = request.Element(FakeVcenter.Ns + "spec")!;
            var id = $"cst-{Guid.NewGuid():N}";
            lock (_lock)
            {
                _tickets[id] = (spec.Element(FakeVcenter.Ns + "method")!.Value, spec.Element(FakeVcenter.Ns + "url")!.Value);
            }

            return Val.Obj("returnval", "SessionManagerGenericServiceTicket", Val.F("id", id), Val.F("hostName", new Uri(spec.Element(FakeVcenter.Ns + "url")!.Value).Host));
        });
        Vcenter.OnHttpPrefix(HttpMethod.Put, "/folder/", FolderPut);
        Vcenter.On("MarkAsTemplate", request =>
        {
            var vm = FakeVcenter.Ref(request.Element(FakeVcenter.Ns + "_this")!);
            if (Vcenter.Get(vm, "runtime.powerState")?.Value != "poweredOff")
            {
                throw new VimFault("InvalidPowerState", "The attempted operation cannot be performed in the current state (Powered on).");
            }

            Vcenter.Set(vm, "config.template", Val.Bool(true));
            lock (_lock)
            {
                Events.Add($"template {Vcenter.Name(vm)}");
            }

            return null;
        });
        Vcenter.On("CloneVM_Task", request =>
        {
            var source = FakeVcenter.Ref(request.Element(FakeVcenter.Ns + "_this")!);
            var folder = FakeVcenter.Ref(request.Element(FakeVcenter.Ns + "folder")!);
            var name = request.Element(FakeVcenter.Ns + "name")!.Value;
            var spec = request.Element(FakeVcenter.Ns + "spec")!;
            return Vcenter.StartTask(source, "VirtualMachine.clone", () => CloneVm(source, folder, name, spec));
        });
        Vcenter.On("DeleteDatastoreFile_Task", request =>
        {
            var name = request.Element(FakeVcenter.Ns + "name")!.Value;
            if (request.Element(FakeVcenter.Ns + "datacenter") is null)
            {
                throw new VimFault("InvalidArgument", "A datastore path needs the datacenter.");
            }

            return Vcenter.StartTask(("FileManager", "FileManager"), "FileManager.deleteFile", () =>
            {
                lock (_lock)
                {
                    if (_devices.Values.Any(devices => devices.Any(d => d.Element(FakeVcenter.Ns + "backing")?.Element(FakeVcenter.Ns + "fileName")?.Value == name)))
                    {
                        throw new VimFault("FileLocked", $"Unable to access file {name} since it is locked");
                    }

                    if (!DatastoreFiles.Remove(name) && !DatastoreFolders.Remove(name))
                    {
                        throw new VimFault("FileNotFound", $"File {name} was not found");
                    }

                    // A folder goes with everything in it.
                    foreach (var inside in DatastoreFiles.Keys.Where(f => f.StartsWith(name + "/", StringComparison.Ordinal)).ToList())
                    {
                        DatastoreFiles.Remove(inside);
                    }

                    DeletedDatastoreFiles.Add(name);
                    Events.Add($"delete {name}");
                }

                return null;
            });
        });
        Vcenter.On("HasPrivilegeOnEntities", request =>
        {
            var privileges = request.Elements(FakeVcenter.Ns + "privId").Select(p => p.Value).ToList();
            var answer = new XElement(FakeVcenter.Ns + "returnvals");
            foreach (var entity in request.Elements(FakeVcenter.Ns + "entity"))
            {
                answer.Add(Val.Obj("returnval", "EntityPrivilege", Val.Mor("entity", FakeVcenter.Ref(entity)),
                    privileges.Select(p => Val.Obj("privAvailability", "PrivilegeAvailability", Val.F("privId", p),
                        Val.F("isGranted", Lacks(FakeVcenter.Ref(entity), p) ? "false" : "true")))));
            }

            return answer;
        });
    }

    private HttpStatusCode FolderPut(HttpRequestMessage request, byte[] data)
    {
        var uri = request.RequestUri!;
        var cookie = request.Headers.TryGetValues("Cookie", out var cookies) ? string.Join(';', cookies) : string.Empty;
        var ticket = cookie.Split(';').Select(c => c.Trim()).FirstOrDefault(c => c.StartsWith("vmware_cgi_ticket=", StringComparison.Ordinal))?["vmware_cgi_ticket=".Length..];
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        lock (_lock)
        {
            // A ticket serves one request, for the URL and method it was asked for (spike S1).
            if (ticket is null || !_tickets.Remove(ticket, out var granted) || granted.Method != "httpPut" || granted.Url != uri.AbsoluteUri)
            {
                return HttpStatusCode.Unauthorized;
            }

            if (query["dcPath"] != "ha-datacenter" || query["dsName"] is not { } datastore)
            {
                return HttpStatusCode.NotFound;
            }

            var path = Uri.UnescapeDataString(uri.AbsolutePath["/folder/".Length..]);
            var name = $"[{datastore}] {path}";
            if (!DatastoreFolders.Contains(name[..name.LastIndexOf('/')]))
            {
                return HttpStatusCode.NotFound;
            }

            FolderPuts++;
            Events.Add($"put {name} ({data.Length} bytes)");
            if (NvramUploadFails && path.EndsWith(".nvram", StringComparison.Ordinal))
            {
                return HttpStatusCode.InternalServerError;
            }

            if (path.EndsWith("-flat.vmdk", StringComparison.Ordinal))
            {
                if (FlatUploadFails)
                {
                    return HttpStatusCode.InternalServerError;
                }

                // The flat file of a descriptor uploaded before it: a disk the template can attach.
                var flat = path[(path.LastIndexOf('/') + 1)..];
                var descriptor = DatastoreFiles.FirstOrDefault(f => f.Key.EndsWith(".vmdk", StringComparison.Ordinal) && System.Text.Encoding.ASCII.GetString(f.Value).Contains($"\"{flat}\"", StringComparison.Ordinal));
                if (descriptor.Key is null)
                {
                    return HttpStatusCode.Conflict;
                }

                var sectors = long.Parse(Regex.Match(System.Text.Encoding.ASCII.GetString(descriptor.Value), @"RW (\d+) VMFS").Groups[1].Value, CultureInfo.InvariantCulture);
                if (sectors * 512 != data.Length)
                {
                    return HttpStatusCode.BadRequest;
                }

                var uuid = $"6000C29c-{Guid.NewGuid().ToString()[9..]}";
                var file = Path.Combine(_root, $"uploaded-{_nextKey++}.img");
                File.WriteAllBytes(file, data);
                _disks[uuid] = new DiskState(uuid, descriptor.Key, file, data.Length);
                _uploadedDisks.Add(descriptor.Key);
                return HttpStatusCode.Created;
            }

            DatastoreFiles[name] = data;
            return HttpStatusCode.Created;
        }
    }

    /// <summary>ReconfigVM: attaching an uploaded disk to the VM that will become the template.</summary>
    private bool AttachUploaded((string Type, string Value) vm, XElement device)
    {
        var fileName = device.Element(FakeVcenter.Ns + "backing")?.Element(FakeVcenter.Ns + "fileName")?.Value;
        lock (_lock)
        {
            if (fileName is null || !_uploadedDisks.Contains(fileName))
            {
                return false;
            }

            var disk = _disks.Values.First(d => d.FileName == fileName);
            _devices[vm.Value].Add(Disk(_nextKey++, int.Parse(device.Element(FakeVcenter.Ns + "controllerKey")!.Value, CultureInfo.InvariantCulture),
                int.Parse(device.Element(FakeVcenter.Ns + "unitNumber")!.Value, CultureInfo.InvariantCulture), fileName, disk.Capacity, disk.Uuid, null));
            Events.Add($"attach {fileName} to {Vcenter.Name(vm)}");
            PublishDevicesLocked(vm);
            return true;
        }
    }

    /// <summary>ReconfigVM edit: a disk grows (never shrinks), a CD-ROM gets another backing.</summary>
    private void EditDevice((string Type, string Value) vm, XElement device)
    {
        var key = device.Element(FakeVcenter.Ns + "key")!.Value;
        lock (_lock)
        {
            var devices = _devices[vm.Value];
            var index = devices.FindIndex(d => d.Element(FakeVcenter.Ns + "key")!.Value == key);
            if (index < 0)
            {
                throw new VimFault("InvalidDeviceSpec", $"Device {key} does not exist.");
            }

            var current = devices[index];
            switch (current.Attribute(FakeVcenter.Xsi + "type")!.Value)
            {
                case "VirtualDisk":
                    var uuid = current.Element(FakeVcenter.Ns + "backing")!.Element(FakeVcenter.Ns + "uuid")!.Value;
                    var disk = _disks[uuid];
                    var capacity = long.Parse(device.Element(FakeVcenter.Ns + "capacityInKB")!.Value, CultureInfo.InvariantCulture) * 1024;
                    if (capacity < disk.Capacity)
                    {
                        throw new VimFault("InvalidDeviceSpec", "Disks cannot shrink.");
                    }

                    // Only the capacity grows, not the file behind it: on NTFS, SetLength would allocate the whole size (no
                    // sparse file), and the clone's disk of a managed proxy is gigabytes. Nothing reads past its data.
                    _disks[uuid] = new DiskState(uuid, disk.FileName, disk.File, capacity);
                    devices[index] = Disk(int.Parse(key, CultureInfo.InvariantCulture), int.Parse(current.Element(FakeVcenter.Ns + "controllerKey")!.Value, CultureInfo.InvariantCulture),
                        int.Parse(current.Element(FakeVcenter.Ns + "unitNumber")!.Value, CultureInfo.InvariantCulture), disk.FileName, capacity, uuid, null);
                    Events.Add($"extend {disk.FileName} to {capacity}");
                    break;
                case "VirtualCdrom":
                    if (CdromEditFails)
                    {
                        throw new VimFault("GenericVmConfigFault", "Connection control operation failed for disk 'ide0:0'.");
                    }

                    if (CdromDoorLocked && Vcenter.Get(vm, "runtime.powerState")?.Value == "poweredOn"
                        && device.Element(FakeVcenter.Ns + "connectable")?.Element(FakeVcenter.Ns + "connected")?.Value == "false")
                    {
                        AskCdromLocked(vm);
                        FakeVcenter.HoldTaskOnQuestion(vm);
                    }

                    devices[index] = Val.Obj("VirtualDevice", "VirtualCdrom", Val.F("key", key), new XElement(device.Element(FakeVcenter.Ns + "backing")!),
                        new XElement(device.Element(FakeVcenter.Ns + "connectable")!), Val.F("controllerKey", current.Element(FakeVcenter.Ns + "controllerKey")!.Value),
                        Val.F("unitNumber", current.Element(FakeVcenter.Ns + "unitNumber")!.Value));
                    Events.Add($"cdrom {Vcenter.Name(vm)} {device.Element(FakeVcenter.Ns + "backing")!.Attribute(FakeVcenter.Xsi + "type")!.Value}");
                    break;
                default:
                    throw new VimFault("InvalidDeviceSpec", $"The fake vSphere does not edit {current.Attribute(FakeVcenter.Xsi + "type")!.Value}.");
            }

            PublishDevicesLocked(vm);
        }
    }

    private XElement CloneVm((string Type, string Value) source, (string Type, string Value) folder, string name, XElement spec)
    {
        if (CloneFails)
        {
            throw new VimFault("InsufficientResourcesFault", "Insufficient disk space on datastore.");
        }

        var location = spec.Element(FakeVcenter.Ns + "location")!;
        var datastore = FakeVcenter.Ref(location.Element(FakeVcenter.Ns + "datastore")!);
        var pool = FakeVcenter.Ref(location.Element(FakeVcenter.Ns + "pool")!);
        var host = location.Element(FakeVcenter.Ns + "host") is { } h ? FakeVcenter.Ref(h) : Host;
        var config = spec.Element(FakeVcenter.Ns + "config");
        var datastoreName = Vcenter.Get(datastore, "summary.name")!.Value;
        var directory = $"[{datastoreName}] {name}";
        var devices = new List<XElement>();
        lock (_lock)
        {
            if (Vcenter.Objects("VirtualMachine").Any(v => Vcenter.Name(v) == name))
            {
                throw new VimFault("DuplicateName", $"The name '{name}' already exists.");
            }

            DatastoreFolders.Add(directory);
            var thin = location.Element(FakeVcenter.Ns + "disk")?.Element(FakeVcenter.Ns + "diskBackingInfo")?.Element(FakeVcenter.Ns + "thinProvisioned")?.Value == "true";
            foreach (var device in _devices[source.Value])
            {
                if (device.Attribute(FakeVcenter.Xsi + "type")?.Value == "VirtualDisk")
                {
                    var disk = _disks[device.Element(FakeVcenter.Ns + "backing")!.Element(FakeVcenter.Ns + "uuid")!.Value];
                    var uuid = $"6000C29d-{Guid.NewGuid().ToString()[9..]}";
                    var file = Path.Combine(_root, $"clone-{_nextKey}.img");
                    File.Copy(disk.File, file);
                    var fileName = $"{directory}/{name}.vmdk";
                    _disks[uuid] = new DiskState(uuid, fileName, file, disk.Capacity);
                    devices.Add(Disk(_nextKey++, int.Parse(device.Element(FakeVcenter.Ns + "controllerKey")!.Value, CultureInfo.InvariantCulture),
                        int.Parse(device.Element(FakeVcenter.Ns + "unitNumber")!.Value, CultureInfo.InvariantCulture), fileName, disk.Capacity, uuid, null));
                    Events.Add($"clone disk {disk.FileName} to {fileName}{(thin ? " thin" : string.Empty)}");
                }
                else
                {
                    var copy = new XElement(device);
                    copy.Element(FakeVcenter.Ns + "macAddress")?.SetValue($"00:50:56:{Random.Shared.Next(0x80):x2}:{Random.Shared.Next(256):x2}:{Random.Shared.Next(256):x2}");
                    devices.Add(copy);
                }
            }

            foreach (var change in config?.Elements(FakeVcenter.Ns + "deviceChange") ?? [])
            {
                var device = change.Element(FakeVcenter.Ns + "device")!;
                if (change.Element(FakeVcenter.Ns + "operation")!.Value != "add" || device.Attribute(FakeVcenter.Xsi + "type")!.Value != "VirtualCdrom")
                {
                    throw new VimFault("InvalidDeviceSpec", "The fake vSphere clones only with an added CD-ROM.");
                }

                var iso = device.Element(FakeVcenter.Ns + "backing")!.Element(FakeVcenter.Ns + "fileName")!.Value;
                if (!DatastoreFiles.ContainsKey(iso))
                {
                    throw new VimFault("FileNotFound", $"File {iso} was not found");
                }

                devices.Add(Val.Obj("VirtualDevice", "VirtualCdrom", Val.F("key", _nextDevice2++), new XElement(device.Element(FakeVcenter.Ns + "backing")!),
                    new XElement(device.Element(FakeVcenter.Ns + "connectable")!), Val.F("controllerKey", device.Element(FakeVcenter.Ns + "controllerKey")!.Value),
                    Val.F("unitNumber", device.Element(FakeVcenter.Ns + "unitNumber")!.Value)));
            }
        }

        string? Text(string field) => config?.Element(FakeVcenter.Ns + field)?.Value;
        var extra = MergeExtraConfig(Vcenter.Get(source, "config.extraConfig"), config?.Elements(FakeVcenter.Ns + "extraConfig") ?? []);
        var vm = Vcenter.Add(
            "VirtualMachine", Vcenter.NewId("vm"),
            ("name", Val.Str(name)), ("config.instanceUuid", Val.Str(Guid.NewGuid().ToString())), ("config.uuid", Val.Str(Guid.NewGuid().ToString())),
            ("config.template", Val.Bool(spec.Element(FakeVcenter.Ns + "template")?.Value == "true")), ("runtime.powerState", Val.Str("poweredOff")),
            ("runtime.host", Val.Mor(host.Type, host.Value)),
            ("config.hardware.numCPU", Val.Int(int.Parse(Text("numCPUs") ?? Vcenter.Get(source, "config.hardware.numCPU")!.Value, CultureInfo.InvariantCulture))),
            ("config.hardware.memoryMB", Val.Int(int.Parse(Text("memoryMB") ?? Vcenter.Get(source, "config.hardware.memoryMB")!.Value, CultureInfo.InvariantCulture))),
            ("config.changeTrackingEnabled", Val.Bool(false)), ("config.guestId", Val.Str(Vcenter.Get(source, "config.guestId")?.Value ?? "otherGuest64")),
            ("config.firmware", Val.Str(Vcenter.Get(source, "config.firmware")?.Value ?? "bios")), ("parent", Val.Mor(folder.Type, folder.Value)),
            ("resourcePool", Val.Mor(pool.Type, pool.Value)), ("config.extraConfig", extra),
            ("config.annotation", Val.Str(Text("annotation") ?? Vcenter.Get(source, "config.annotation")?.Value ?? string.Empty)));
        Vcenter.Set(vm, "datastore", Val.Array("ArrayOfManagedObjectReference", [Val.Mor("ManagedObjectReference", datastore)]));
        lock (_lock)
        {
            _devices[vm.Value] = devices;
            Events.Add($"clone {Vcenter.Name(source)} to {name}");
        }

        SetFiles(vm, $"{directory}/{name}.vmx");
        PublishDevices(vm);
        return Val.Mor("returnval", vm);
    }

    /// <summary>extraConfig after a change: a key with an empty value is removed, as vSphere does.</summary>
    private static XElement MergeExtraConfig(XElement? current, IEnumerable<XElement> changes)
    {
        var options = new List<(string Key, string Value)>();
        foreach (var option in current?.Elements() ?? [])
        {
            options.Add((option.Element(FakeVcenter.Ns + "key")!.Value, option.Element(FakeVcenter.Ns + "value")?.Value ?? string.Empty));
        }

        foreach (var change in changes)
        {
            var key = change.Element(FakeVcenter.Ns + "key")!.Value;
            var value = change.Element(FakeVcenter.Ns + "value")?.Value ?? string.Empty;
            options.RemoveAll(o => o.Key == key);
            if (value.Length > 0)
            {
                options.Add((key, value));
            }
        }

        return Val.Array("ArrayOfOptionValue", options.Select(o => Val.Obj("OptionValue", "OptionValue", Val.F("key", o.Key), Val.F("value", o.Value))));
    }
}
