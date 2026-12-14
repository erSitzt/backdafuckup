using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;
using Backdafuckup.Core.Repository;
using Backdafuckup.Xen.Xapi;

namespace Backdafuckup.Xen;

internal sealed partial class XenHypervisorSession : IInstantRecoveryPlatform
{
    private XenInstantRecovery? _instant;

    private XenInstantRecovery Instant => _instant ??= new XenInstantRecovery(this);

    public string ManagerName => "the XCP-ng pool";

    public string HostKind => "XCP-ng host";

    public bool XenGuests => true;

    public Task<InstantRecoveryHost> GetHostAsync(string hostId, CancellationToken cancellationToken) => Instant.GetHostAsync(hostId, cancellationToken);

    public InstantRecoveryVmLayout PlanVm(
        RestorePointManifest manifest, VmMetadataBlob metadata, bool keepDiskIdentity, MachineVmSpec? machine = null, string? datastoreName = null, bool leaveOutExcludedDisks = false) =>
        XenInstantRecovery.PlanVm(manifest, metadata, keepDiskIdentity, machine, datastoreName, leaveOutExcludedDisks);

    public Task<string> MountDatastoreAsync(string hostId, InstantRecoveryDatastore datastore, IArtifactLedger ledger, IOperationLog log, CancellationToken cancellationToken) =>
        Instant.MountDatastoreAsync(hostId, datastore, ledger, log, cancellationToken);

    public Task<InstantRecoveryVm> CreateVmAsync(InstantRecoveryVmSpec spec, IArtifactLedger ledger, IOperationLog log, CancellationToken cancellationToken) =>
        Instant.CreateVmAsync(spec, ledger, log, cancellationToken);

    public Task PowerOnAsync(string vmId, CancellationToken cancellationToken) => Instant.PowerOnAsync(vmId, cancellationToken);

    public Task<InstantRecoveryVmState> GetVmStateAsync(string vmId, string datastoreName, CancellationToken cancellationToken) =>
        Instant.GetVmStateAsync(vmId, datastoreName, cancellationToken);

    public Task<string> StartMigrationAsync(string vmId, InstantRecoveryMigration target, IOperationLog log, CancellationToken cancellationToken) =>
        Instant.StartMigrationAsync(vmId, target, log, cancellationToken);

    public Task<InstantRecoveryTask> GetTaskAsync(string taskId, CancellationToken cancellationToken) => Instant.GetTaskAsync(taskId, cancellationToken);

    public Task RemoveVmAsync(string vmId, string datastoreName, IOperationLog log, CancellationToken cancellationToken) =>
        Instant.RemoveVmAsync(vmId, datastoreName, log, cancellationToken);

    public Task UnmountDatastoreAsync(string datastoreId, InstantRecoveryDatastore datastore, IOperationLog log, CancellationToken cancellationToken) =>
        Instant.UnmountDatastoreAsync(datastoreId, datastore, log, cancellationToken);
}

/// <summary>Names of an instant recovery's objects on XCP-ng.</summary>
public static class XenInstantRecoveryNames
{
    /// <summary>
    /// The identity of the SR of an instant recovery's datastore, derived from its name: the start plans the files in the
    /// SR's directory before the SR exists, and a resumed session finds the same SR again.
    /// </summary>
    public static string SrUuid(string datastoreName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("backdafuckup instant recovery SR\n" + datastoreName));
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true).ToString("D");
    }
}

/// <summary>
/// Instant VM recovery on XCP-ng: the backup server's NFS export becomes an NFS SR on one host (<c>SR.introduce</c> with an
/// identity of our own, a PBD for that host only, <c>PBD.plug</c>): the storage manager mounts <c>&lt;export&gt;/&lt;SR uuid&gt;</c>,
/// where each disk is a dynamic VHD over the restore point's disk (every block allocated, the data in place) named after its
/// VDI, found by <c>SR.scan</c> (whose fast VHD scan reads the footer copy at the start, so a fixed VHD would not do).
/// The VM is created around those VDIs (from the backed-up XAPI metadata, or a computer's facts), moved to production
/// storage disk by disk (<c>VDI.pool_migrate</c>, live), and at the end destroyed (its VDIs stay on the SR) and the SR
/// unplugged and forgotten: only our own SR, only when no VM uses a disk on it. Nothing on other storage is deleted.
/// </summary>
internal sealed class XenInstantRecovery(XenHypervisorSession owner)
{
    /// <summary>The storage manager's record of hard link support in the SR's directory: none (our NFS server has no LINK).</summary>
    internal const string HardlinkConf = "sm-hardlink.conf";

    private XapiSession Xapi => owner.Xapi;

    private TimeSpan TaskTimeout => owner.Provider.Options.TaskTimeout;

    internal static string SrUuid(string datastoreName) => XenInstantRecoveryNames.SrUuid(datastoreName);

    public async Task<InstantRecoveryHost> GetHostAsync(string hostId, CancellationToken cancellationToken)
    {
        var hostRef = await Xapi.TryGetByUuidAsync("host", hostId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"XCP-ng host {hostId} does not exist in the pool {owner.Platform.PlatformName}.");
        var host = await Xapi.GetRecordAsync("host", hostRef, cancellationToken).ConfigureAwait(false);
        var name = host.Str("name_label");
        var pifs = await Xapi.GetAllRecordsAsync("PIF", cancellationToken).ConfigureAwait(false);
        var addresses = pifs.Values
            .Where(p => p.Str("host") == hostRef && IPAddress.TryParse(p.Str("IP"), out var ip) && ip.AddressFamily == AddressFamily.InterNetwork && !ip.Equals(IPAddress.Any))
            .Select(p => p.Str("IP")).Distinct(StringComparer.Ordinal).ToList();

        var srs = await Xapi.GetAllRecordsAsync("SR", cancellationToken).ConfigureAwait(false);
        var pbds = await Xapi.GetAllRecordsAsync("PBD", cancellationToken).ConfigureAwait(false);
        var mounts = pbds.Values.Count(p => p.Str("host") == hostRef && p.Bool("currently_attached") && srs.TryGetValue(p.Str("SR"), out var sr) && sr.Str("type") == "nfs");

        var problems = new List<string>();
        if (!host.Bool("enabled"))
        {
            problems.Add($"XCP-ng host {name} is disabled (maintenance mode).");
        }

        if (addresses.Count == 0)
        {
            problems.Add($"XCP-ng host {name} has no network interface with an IPv4 address to mount NFS from.");
        }

        return new InstantRecoveryHost(hostId, name, null, null, addresses, mounts, null, problems);
    }

    public static InstantRecoveryVmLayout PlanVm(
        RestorePointManifest manifest, VmMetadataBlob metadata, bool keepDiskIdentity, MachineVmSpec? machine, string? datastoreName, bool leaveOutExcludedDisks = false)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentException.ThrowIfNullOrEmpty(datastoreName);
        var problems = new List<string>();
        var warnings = new List<string>();
        if (machine is null && metadata.Format != XenTags.MetadataFormat)
        {
            problems.Add($"The restore point of {manifest.Vm.Name} holds a VM configuration in format {metadata.Format}; an instant recovery on XCP-ng runs XCP-ng VMs " +
                         $"({XenTags.MetadataFormat}) and computers.");
            return new InstantRecoveryVmLayout([], problems, warnings);
        }

        if (keepDiskIdentity)
        {
            warnings.Add($"On XCP-ng the disks of {manifest.Vm.Name} get new identities (VDI UUIDs) in the instant recovery.");
        }

        var disks = new List<InstantRecoveryDiskLayout>();
        var all = manifest.Disks.Select(d => (d.Key, d.SourceDiskId, d.Name, d.CapacityBytes, Empty: false))
            .Concat(manifest.ExcludedDisks.Select(d => (d.Key, d.SourceDiskId, d.Name, d.CapacityBytes, Empty: true)));
        foreach (var (key, sourceDiskId, name, capacity, empty) in all)
        {
            if (capacity <= 0 || capacity % 512 != 0)
            {
                problems.Add($"Disk {name} of {manifest.Vm.Name} has {capacity} bytes, not a multiple of 512: it cannot be a VHD.");
                continue;
            }

            if (capacity > Backdafuckup.Core.Vhd.VhdFormat.MaxBytes)
            {
                problems.Add($"Disk {name} of {manifest.Vm.Name} has {XenFormat.Bytes(capacity)}; a VHD on XCP-ng holds at most {XenFormat.Bytes(Backdafuckup.Core.Vhd.VhdFormat.MaxBytes)}, " +
                             "so it cannot run from an instant recovery. Restore the VM instead.");
                continue;
            }

            var uuid = Guid.NewGuid();

            // A disk to leave out is still an (empty, sparse) VHD: XCP-ng's import needs every disk of the VM. It is detached after.
            disks.Add(new InstantRecoveryDiskLayout(key, sourceDiskId, name, capacity, string.Empty, $"{uuid:D}.vhd", [], empty, VhdId: uuid, Detach: empty && leaveOutExcludedDisks));
            if (empty && !leaveOutExcludedDisks)
            {
                warnings.Add($"Disk {name} was left out of the backup; in the instant recovery it starts empty.");
            }
        }

        if (manifest.Vm.HasVtpm)
        {
            warnings.Add($"{manifest.Vm.Name} had a virtual TPM; its contents are not in the backup. BitLocker or measured boot may ask for recovery keys.");
        }

        if (disks.Count == 0 && problems.Count == 0)
        {
            problems.Add($"The restore point of {manifest.Vm.Name} has no disk to run the VM from.");
        }

        return new InstantRecoveryVmLayout(disks, problems, warnings, 0, SrUuid(datastoreName), new Dictionary<string, byte[]>(StringComparer.Ordinal) { [HardlinkConf] = "0"u8.ToArray() });
    }

    public async Task<string> MountDatastoreAsync(string hostId, InstantRecoveryDatastore datastore, IArtifactLedger ledger, IOperationLog log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(datastore);
        var hostRef = await Xapi.TryGetByUuidAsync("host", hostId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"XCP-ng host {hostId} does not exist in the pool {owner.Platform.PlatformName}.");
        var hostName = (await Xapi.GetRecordAsync("host", hostRef, cancellationToken).ConfigureAwait(false)).Str("name_label");
        var srUuid = SrUuid(datastore.Name);
        if (await Xapi.TryGetByUuidAsync("SR", srUuid, cancellationToken).ConfigureAwait(false) is not null)
        {
            throw new InvalidOperationException($"An SR {srUuid} for datastore {datastore.Name} exists already in the pool {owner.Platform.PlatformName}.");
        }

        var artifact = await ledger.RecordAsync(XenArtifactKinds.InstantRecoverySr, srUuid, hostId, JsonSerializer.Serialize(datastore), cancellationToken).ConfigureAwait(false);
        string srRef;
        try
        {
            srRef = await Xapi.CallStringAsync("SR.introduce", cancellationToken, srUuid, datastore.Name,
                $"Instant recovery datastore that the backup server serves ({datastore.RemoteHost}:{datastore.RemotePath}). Migrate its VMs or stop it in the backup console.",
                "nfs", "user", false, new JsonObject()).ConfigureAwait(false);
        }
        catch (XapiException ex)
        {
            // Nothing was made.
            await ledger.UpdateAsync(artifact, ArtifactState.Done, null, CancellationToken.None).ConfigureAwait(false);
            throw new InvalidOperationException($"The pool {owner.Platform.PlatformName} refused SR {datastore.Name} ({srUuid}): {ex.Message}", ex);
        }

        await Xapi.CallAsync("SR.add_to_other_config", cancellationToken, srRef, XenTags.InstantRecovery, datastore.Name).ConfigureAwait(false);
        var pbdRef = await Xapi.CallStringAsync("PBD.create", cancellationToken, new JsonObject
        {
            ["host"] = hostRef,
            ["SR"] = srRef,
            ["device_config"] = new JsonObject { ["server"] = datastore.RemoteHost, ["serverpath"] = datastore.RemotePath, ["nfsversion"] = "3" },
            ["other_config"] = new JsonObject(),
        }).ConfigureAwait(false);
        try
        {
            await Xapi.RunTaskAsync("PBD.plug", null, TaskTimeout, cancellationToken, pbdRef).ConfigureAwait(false);
        }
        catch (XapiException ex)
        {
            // The SR is not attached: its records go now, the ledger row with them.
            await ForgetAsync(srRef, CancellationToken.None).ConfigureAwait(false);
            await ledger.UpdateAsync(artifact, ArtifactState.Done, null, CancellationToken.None).ConfigureAwait(false);
            throw new InvalidOperationException(
                $"XCP-ng host {hostName} could not attach {datastore.RemoteHost}:{datastore.RemotePath} as NFS 3 SR {datastore.Name}: {Describe(ex)}", ex);
        }

        await ledger.UpdateAsync(artifact, ArtifactState.Active, srUuid, cancellationToken).ConfigureAwait(false);
        log.Info($"XCP-ng host {hostName} attached {datastore.RemoteHost}:{datastore.RemotePath} as NFS 3 SR {datastore.Name} ({srUuid}).");
        return srUuid;
    }

    public async Task<InstantRecoveryVm> CreateVmAsync(InstantRecoveryVmSpec spec, IArtifactLedger ledger, IOperationLog log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var srRef = await Xapi.TryGetByUuidAsync("SR", spec.DatastoreId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"SR {spec.DatastoreName} ({spec.DatastoreId}) is gone from the pool {owner.Platform.PlatformName}.");
        var hostRef = await Xapi.TryGetByUuidAsync("host", spec.HostId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"XCP-ng host {spec.HostId} does not exist in the pool {owner.Platform.PlatformName}.");

        // The storage manager finds the disk files (one VDI per <uuid>.vhd).
        await Xapi.RunTaskAsync("SR.scan", null, TaskTimeout, cancellationToken, srRef).ConfigureAwait(false);
        var sourceToVdi = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var disk in spec.Disks)
        {
            var uuid = Path.GetFileNameWithoutExtension(disk.FlatFile);
            var vdiRef = await Xapi.TryGetByUuidAsync("VDI", uuid, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"SR {spec.DatastoreName} shows no disk {uuid} after its scan: XCP-ng did not take {disk.FlatFile} as a VHD.");
            await Xapi.CallAsync("VDI.set_name_label", cancellationToken, vdiRef, $"{disk.Name} (instant recovery)").ConfigureAwait(false);
            await Xapi.CallAsync("VDI.set_name_description", cancellationToken, vdiRef,
                $"Disk {disk.Name} of {spec.Manifest.Vm.Name} from its restore point of {spec.Manifest.CreatedUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC").ConfigureAwait(false);
            sourceToVdi[disk.SourceDiskId] = uuid;
        }

        var artifact = await ledger.RecordAsync(XenArtifactKinds.InstantRecoveryVm, string.Empty, null, null, cancellationToken).ConfigureAwait(false);
        string vmRef;
        try
        {
            if (spec.Machine is { } machine)
            {
                var plan = new VmRestorePlan
                {
                    Mode = RestoreMode.AlternateLocation,
                    Manifest = spec.Manifest,
                    Metadata = spec.Metadata,
                    VmName = spec.Name,
                    DiskStorage = new Dictionary<string, string>(),
                    NetworkMap = spec.NetworkMap,
                    ConnectNics = spec.ConnectNics,
                    BootManager = spec.BootManager,
                };
                vmRef = await XenMachineVm.CreateAsync(Xapi, plan, machine, sourceToVdi, log,
                    async (created, uuid) =>
                    {
                        await Xapi.CallAsync("VM.add_to_other_config", cancellationToken, created, XenTags.InstantRecovery, spec.DatastoreName).ConfigureAwait(false);
                        await ledger.UpdateAsync(artifact, ArtifactState.Active, uuid, cancellationToken).ConfigureAwait(false);
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                vmRef = await ImportAsync(spec, sourceToVdi, ledger, artifact, log, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (XapiException ex)
        {
            throw new InvalidOperationException($"The pool {owner.Platform.PlatformName} could not create VM {spec.Name} from SR {spec.DatastoreName}: {ex.Message}", ex);
        }

        // Disks the VM is not to have were attached for the import only (it needs every disk): detached, their VHDs stay on the SR.
        foreach (var disk in spec.Disks.Where(d => d.Detach))
        {
            var vdiUuid = Path.GetFileNameWithoutExtension(disk.FlatFile);
            foreach (var vbdRef in (await Xapi.GetRecordAsync("VM", vmRef, cancellationToken).ConfigureAwait(false)).Set("VBDs"))
            {
                var vbd = await Xapi.GetRecordAsync("VBD", vbdRef, cancellationToken).ConfigureAwait(false);
                if (!XapiRecord.IsNullRef(vbd.Str("VDI")) && (await Xapi.GetRecordAsync("VDI", vbd.Str("VDI"), cancellationToken).ConfigureAwait(false)).Str("uuid") == vdiUuid)
                {
                    await XenImportedVm.DestroyVbdAsync(Xapi, vmRef, vbdRef, cancellationToken).ConfigureAwait(false);
                }
            }

            log.Info($"{spec.Name}: disk {disk.Name} is not in the restore point and is left out of the VM.");
        }

        // Its disks are on an SR of one host: HA could not restart it elsewhere (the original's priority may come with the metadata).
        if ((await Xapi.GetRecordAsync("VM", vmRef, cancellationToken).ConfigureAwait(false)).Str("ha_restart_priority") is { Length: > 0 } priority)
        {
            await Xapi.CallAsync("VM.set_ha_restart_priority", cancellationToken, vmRef, string.Empty).ConfigureAwait(false);
            log.Info($"VM {spec.Name} is not protected by HA (the original's restart priority was '{priority}'): its disks are on an SR of one host.");
        }

        await Xapi.CallAsync("VM.set_affinity", cancellationToken, vmRef, hostRef).ConfigureAwait(false);
        await Xapi.CallAsync("VM.set_name_description", cancellationToken, vmRef,
            $"Instant recovery of {spec.Manifest.Vm.Name} from its restore point of {spec.Manifest.CreatedUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC, " +
            $"running from SR {spec.DatastoreName} that the backup server serves. Migrate it to production storage or stop it in the backup console.").ConfigureAwait(false);
        var vm = await Xapi.GetRecordAsync("VM", vmRef, cancellationToken).ConfigureAwait(false);
        return new InstantRecoveryVm(vm.Str("uuid"), vm.Str("uuid"), spec.Name);
    }

    /// <summary>An XCP-ng VM: its backed-up metadata imported onto the SR's VDIs, its NICs on the chosen networks with new MACs.</summary>
    private async Task<string> ImportAsync(InstantRecoveryVmSpec spec, Dictionary<string, string> sourceToVdi, IArtifactLedger ledger, Guid artifact, IOperationLog log, CancellationToken cancellationToken)
    {
        string vmRef;
        var taskRef = await Xapi.CreateTaskAsync("backdafuckup instant recovery: import VM metadata", cancellationToken).ConfigureAwait(false);
        try
        {
            var query = new List<string>
            {
                $"session_id={Uri.EscapeDataString(Xapi.SessionRef)}",
                $"task_id={Uri.EscapeDataString(taskRef)}",
                "restore=false",
                $"force={(owner.Provider.Options.ForceMetadataImport ? "true" : "false")}",
            };
            query.AddRange(sourceToVdi.Select(kv => $"vdi:{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
            using var content = new ByteArrayContent(spec.Metadata.Content);
            using var response = await Xapi.Transport.SendHandlerAsync(HttpMethod.Put, "import_metadata?" + string.Join('&', query), content, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"import_metadata failed: HTTP {(int)response.StatusCode}", null, response.StatusCode);
            }

            var result = await Xapi.WaitForTaskAsync(taskRef, TaskTimeout, null, cancellationToken).ConfigureAwait(false);
            var task = await Xapi.GetRecordAsync("task", taskRef, cancellationToken).ConfigureAwait(false);
            var refs = XapiSession.DecodeTaskResultRefs(task.Str("result"));
            vmRef = refs.Count > 0 ? refs[0] : result;
            if (!vmRef.StartsWith("OpaqueRef:", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("import_metadata did not return the new VM.");
            }
        }
        finally
        {
            await Xapi.TryDestroyTaskAsync(taskRef).ConfigureAwait(false);
        }

        var vm = await Xapi.GetRecordAsync("VM", vmRef, cancellationToken).ConfigureAwait(false);
        await Xapi.CallAsync("VM.add_to_other_config", cancellationToken, vmRef, XenTags.InstantRecovery, spec.DatastoreName).ConfigureAwait(false);
        await ledger.UpdateAsync(artifact, ArtifactState.Active, vm.Str("uuid"), cancellationToken).ConfigureAwait(false);
        await Xapi.CallAsync("VM.set_name_label", cancellationToken, vmRef, spec.Name).ConfigureAwait(false);

        // New MACs on the chosen networks; without traffic until switched on (the original may still run).
        foreach (var vifRef in vm.Set("VIFs"))
        {
            var vif = await Xapi.GetRecordAsync("VIF", vifRef, cancellationToken).ConfigureAwait(false);
            var device = vif.Str("device");
            var networkRef = vif.Str("network");
            if (spec.NetworkMap.TryGetValue(device, out var networkUuid))
            {
                networkRef = await Xapi.TryGetByUuidAsync("network", networkUuid, cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException($"Network {networkUuid} does not exist.");
            }

            await Xapi.CallAsync("VIF.destroy", cancellationToken, vifRef).ConfigureAwait(false);
            await Xapi.CallStringAsync("VIF.create", cancellationToken, new JsonObject
            {
                ["device"] = device,
                ["network"] = networkRef,
                ["VM"] = vmRef,
                ["MAC"] = string.Empty,
                ["MTU"] = vif.Long("MTU").ToString(CultureInfo.InvariantCulture),
                ["other_config"] = new JsonObject(),
                ["qos_algorithm_type"] = string.Empty,
                ["qos_algorithm_params"] = new JsonObject(),
                ["locking_mode"] = spec.ConnectNics ? "network_default" : "disabled",
                ["ipv4_allowed"] = new JsonArray(),
                ["ipv6_allowed"] = new JsonArray(),
            }).ConfigureAwait(false);
        }

        log.Info($"Created VM {spec.Name} ({vm.Str("uuid")}) from the backed-up configuration of {spec.Manifest.Vm.Name}: {spec.Disks.Count} disk(s) on SR {spec.DatastoreName}; " +
                 (spec.ConnectNics ? "NICs pass traffic, with new MAC addresses." : "NICs with new MAC addresses pass no traffic (locking mode 'disabled') until switched on in Xen Orchestra."));
        await XenSecureBoot.ApplyAsync(Xapi, vmRef, vm, spec.Name, spec.BootManager, log, cancellationToken).ConfigureAwait(false);
        return vmRef;
    }

    public async Task PowerOnAsync(string vmId, CancellationToken cancellationToken)
    {
        var vmRef = await Xapi.TryGetByUuidAsync("VM", vmId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"VM {vmId} does not exist in the pool {owner.Platform.PlatformName}.");
        var affinity = (await Xapi.GetRecordAsync("VM", vmRef, cancellationToken).ConfigureAwait(false)).Str("affinity");
        if (XapiRecord.IsNullRef(affinity))
        {
            await Xapi.RunTaskAsync("VM.start", null, TaskTimeout, cancellationToken, vmRef, false, false).ConfigureAwait(false);
        }
        else
        {
            await Xapi.RunTaskAsync("VM.start_on", null, TaskTimeout, cancellationToken, vmRef, affinity, false, false).ConfigureAwait(false);
        }
    }

    public async Task<InstantRecoveryVmState> GetVmStateAsync(string vmId, string datastoreName, CancellationToken cancellationToken)
    {
        var vmRef = await Xapi.TryGetByUuidAsync("VM", vmId, cancellationToken).ConfigureAwait(false);
        if (vmRef is null)
        {
            return InstantRecoveryVmState.Gone;
        }

        JsonObject vm;
        try
        {
            vm = await Xapi.GetRecordAsync("VM", vmRef, cancellationToken).ConfigureAwait(false);
        }
        catch (XapiException ex) when (ex.Code == "HANDLE_INVALID")
        {
            return InstantRecoveryVmState.Gone;
        }

        var ours = SrUuid(datastoreName);
        var on = new List<string>();
        var elsewhere = new List<string>();
        foreach (var (vdi, sr) in await DisksAsync(vm, cancellationToken).ConfigureAwait(false))
        {
            var file = $"[{sr.Str("name_label")}] {vdi.Str("name_label")} ({vdi.Str("uuid")})";
            (sr.Str("uuid") == ours ? on : elsewhere).Add(file);
        }

        var residentOn = vm.Str("resident_on");
        var hostId = XapiRecord.IsNullRef(residentOn) ? null : (await Xapi.GetRecordAsync("host", residentOn, cancellationToken).ConfigureAwait(false)).Str("uuid");
        return new InstantRecoveryVmState(true, vm.Str("name_label"), vm.Str("power_state"), hostId, on, elsewhere);
    }

    /// <summary>
    /// Moves the first of the VM's disks still on the instant recovery's SR to the target SR, live (<c>VDI.pool_migrate</c>);
    /// the session starts the next once this one is done.
    /// </summary>
    public async Task<string> StartMigrationAsync(string vmId, InstantRecoveryMigration target, IOperationLog log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        var vmRef = await Xapi.TryGetByUuidAsync("VM", vmId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"VM {vmId} does not exist in the pool {owner.Platform.PlatformName}.");
        var vm = await Xapi.GetRecordAsync("VM", vmRef, cancellationToken).ConfigureAwait(false);
        var name = vm.Str("name_label");
        var srRef = await Xapi.TryGetByUuidAsync("SR", target.DatastoreId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"SR {target.DatastoreId} does not exist in the pool {owner.Platform.PlatformName}.");
        var sr = await Xapi.GetRecordAsync("SR", srRef, cancellationToken).ConfigureAwait(false);
        var srName = sr.Str("name_label");
        if (sr.Str("content_type") == "iso" || sr.Str("type") is "iso" or "udev" || sr.Map("other_config").ContainsKey(XenTags.InstantRecovery))
        {
            throw new InvalidOperationException($"SR {srName} cannot take VM disks; choose production storage.");
        }

        if (vm.Str("power_state") != "Running")
        {
            throw new InvalidOperationException($"VM {name} is {vm.Str("power_state")}: XCP-ng moves its disks while it runs. Start it, then migrate again.");
        }

        var hostRef = vm.Str("resident_on");
        var attached = false;
        foreach (var pbdRef in sr.Set("PBDs"))
        {
            var pbd = await Xapi.GetRecordAsync("PBD", pbdRef, cancellationToken).ConfigureAwait(false);
            attached |= pbd.Str("host") == hostRef && pbd.Bool("currently_attached");
        }

        if (!attached)
        {
            var hostName = XapiRecord.IsNullRef(hostRef) ? "its host" : (await Xapi.GetRecordAsync("host", hostRef, cancellationToken).ConfigureAwait(false)).Str("name_label");
            throw new InvalidOperationException($"XCP-ng host {hostName}, where VM {name} runs, has SR {srName} not attached; choose a shared SR or one of that host.");
        }

        var (vdi, _) = (await DisksAsync(vm, cancellationToken).ConfigureAwait(false)).FirstOrDefault(d => d.Sr.Map("other_config").ContainsKey(XenTags.InstantRecovery));
        if (vdi is null)
        {
            throw new InvalidOperationException($"VM {name} has no disk left on the instant recovery's SR.");
        }

        var vdiRef = await Xapi.TryGetByUuidAsync("VDI", vdi.Str("uuid"), cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Disk {vdi.Str("uuid")} of VM {name} is gone.");
        var task = await Xapi.CallStringAsync("Async.VDI.pool_migrate", cancellationToken, vdiRef, srRef, new JsonObject()).ConfigureAwait(false);
        log.Info($"Moving disk {vdi.Str("name_label")} ({XenFormat.Bytes(vdi.Long("virtual_size"))}) of VM {name} to SR {srName} by live storage migration: XAPI task {task}.");
        return task;
    }

    public async Task<InstantRecoveryTask> GetTaskAsync(string taskId, CancellationToken cancellationToken)
    {
        JsonObject task;
        try
        {
            task = await Xapi.GetRecordAsync("task", taskId, cancellationToken).ConfigureAwait(false);
        }
        catch (XapiException ex) when (ex.Code == "HANDLE_INVALID")
        {
            throw new InvalidOperationException($"The pool {owner.Platform.PlatformName} no longer knows task {taskId}.", ex);
        }

        var state = task.Str("status") switch
        {
            "success" => "success",
            "failure" or "cancelled" => "error",
            _ => "running",
        };
        var error = state == "error"
            ? task.Str("status") == "cancelled" ? "the task was cancelled" : string.Join(" ", (task["error_info"] as JsonArray ?? []).Select(i => i?.ToString()).Where(i => !string.IsNullOrEmpty(i)))
            : null;
        if (state != "running")
        {
            await Xapi.TryDestroyTaskAsync(taskId).ConfigureAwait(false);
        }

        return new InstantRecoveryTask(state, (int)Math.Round(task.Double("progress") * 100), error);
    }

    public async Task RemoveVmAsync(string vmId, string datastoreName, IOperationLog log, CancellationToken cancellationToken)
    {
        var vmRef = await Xapi.TryGetByUuidAsync("VM", vmId, cancellationToken).ConfigureAwait(false);
        if (vmRef is null)
        {
            log.Info($"VM {vmId} is gone from the pool {owner.Platform.PlatformName} already.");
            return;
        }

        var vm = await Xapi.GetRecordAsync("VM", vmRef, cancellationToken).ConfigureAwait(false);
        var name = vm.Str("name_label");
        if (!vm.Map("other_config").ContainsKey(XenTags.InstantRecovery))
        {
            throw new InstantRecoveryRefusedException($"VM {name} ({vmId}) is not an instant recovery VM of the backup server; it is not removed.");
        }

        var state = await GetVmStateAsync(vmId, datastoreName, cancellationToken).ConfigureAwait(false);
        if (state.FilesElsewhere.Count > 0)
        {
            throw new InstantRecoveryRefusedException(
                $"VM {name} has disks on other SRs ({string.Join(", ", state.FilesElsewhere)}): it was migrated in part, or a disk was added by hand. Migrate it completely, " +
                "or detach those disks first; stopping removes the VM.");
        }

        if (vm.Str("power_state") != "Halted")
        {
            await Xapi.RunTaskAsync("VM.hard_shutdown", null, TaskTimeout, cancellationToken, vmRef).ConfigureAwait(false);
        }

        await Xapi.CallAsync("VM.destroy", cancellationToken, vmRef).ConfigureAwait(false);
        log.Info($"VM {name} powered off and removed from the pool {owner.Platform.PlatformName}; its disks were only on SR {datastoreName}.");
    }

    public async Task UnmountDatastoreAsync(string datastoreId, InstantRecoveryDatastore datastore, IOperationLog log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(datastore);
        var srRef = await Xapi.TryGetByUuidAsync("SR", datastoreId, cancellationToken).ConfigureAwait(false);
        if (srRef is null)
        {
            return;
        }

        var sr = await Xapi.GetRecordAsync("SR", srRef, cancellationToken).ConfigureAwait(false);
        if (sr.Map("other_config").GetValueOrDefault(XenTags.InstantRecovery) != datastore.Name || sr.Str("type") != "nfs")
        {
            throw new InstantRecoveryRefusedException($"SR {sr.Str("name_label")} ({datastoreId}) is not the instant recovery's SR {datastore.Name}; it is left alone.");
        }

        var pbds = new List<(string Ref, JsonObject Record)>();
        foreach (var pbdRef in sr.Set("PBDs"))
        {
            var pbd = await Xapi.GetRecordAsync("PBD", pbdRef, cancellationToken).ConfigureAwait(false);
            var config = pbd.Map("device_config");
            if (config.GetValueOrDefault("serverpath") != datastore.RemotePath
                || (datastore.RemoteHost.Length > 0 && config.GetValueOrDefault("server") != datastore.RemoteHost))
            {
                throw new InstantRecoveryRefusedException(
                    $"SR {datastore.Name} mounts {config.GetValueOrDefault("server")}:{config.GetValueOrDefault("serverpath")}, not {datastore.RemoteHost}:{datastore.RemotePath}; it is left alone.");
            }

            pbds.Add((pbdRef, pbd));
        }

        foreach (var vdiRef in sr.Set("VDIs"))
        {
            JsonObject vdi;
            try
            {
                vdi = await Xapi.GetRecordAsync("VDI", vdiRef, cancellationToken).ConfigureAwait(false);
            }
            catch (XapiException ex) when (ex.Code == "HANDLE_INVALID")
            {
                continue;
            }

            foreach (var vbdRef in vdi.Set("VBDs"))
            {
                var vbd = await Xapi.GetRecordAsync("VBD", vbdRef, cancellationToken).ConfigureAwait(false);
                var user = await Xapi.GetRecordAsync("VM", vbd.Str("VM"), cancellationToken).ConfigureAwait(false);
                throw new InstantRecoveryRefusedException($"VM {user.Str("name_label")} still uses disk {vdi.Str("name_label")} on SR {datastore.Name}; the SR stays.");
            }
        }

        await ForgetAsync(srRef, cancellationToken, pbds).ConfigureAwait(false);
        log.Info($"SR {datastore.Name} ({datastoreId}) detached from the pool {owner.Platform.PlatformName} and forgotten; nothing on other storage was touched.");
    }

    /// <summary>Removes an artifact of an instant recovery that did not finish: its VM (only ours), or its SR (only ours, unused).</summary>
    public async Task CleanupAsync(ProviderArtifact artifact, IOperationLog log, CancellationToken cancellationToken)
    {
        switch (artifact.Kind)
        {
            case XenArtifactKinds.InstantRecoveryVm when artifact.NativeId.Length > 0:
                var vmRef = await Xapi.TryGetByUuidAsync("VM", artifact.NativeId, cancellationToken).ConfigureAwait(false);
                if (vmRef is not null)
                {
                    var name = (await Xapi.GetRecordAsync("VM", vmRef, cancellationToken).ConfigureAwait(false)).Map("other_config").GetValueOrDefault(XenTags.InstantRecovery);
                    await RemoveVmAsync(artifact.NativeId, name ?? string.Empty, log, cancellationToken).ConfigureAwait(false);
                }

                break;
            case XenArtifactKinds.InstantRecoverySr:
                var datastore = artifact.Data is { Length: > 0 } data ? JsonSerializer.Deserialize<InstantRecoveryDatastore>(data) : null;
                if (datastore is not null)
                {
                    await UnmountDatastoreAsync(artifact.NativeId, datastore, log, cancellationToken).ConfigureAwait(false);
                }

                break;
        }
    }

    /// <summary>The VM's disks (VBDs of type Disk with a VDI) with their SRs.</summary>
    private async Task<List<(JsonObject Vdi, JsonObject Sr)>> DisksAsync(JsonObject vm, CancellationToken cancellationToken)
    {
        var disks = new List<(JsonObject, JsonObject)>();
        var srs = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var vbdRef in vm.Set("VBDs"))
        {
            var vbd = await Xapi.GetRecordAsync("VBD", vbdRef, cancellationToken).ConfigureAwait(false);
            if (vbd.Str("type") != "Disk" || XapiRecord.IsNullRef(vbd.Str("VDI")))
            {
                continue;
            }

            var vdi = await Xapi.GetRecordAsync("VDI", vbd.Str("VDI"), cancellationToken).ConfigureAwait(false);
            var srRef = vdi.Str("SR");
            if (!srs.TryGetValue(srRef, out var sr))
            {
                srs[srRef] = sr = await Xapi.GetRecordAsync("SR", srRef, cancellationToken).ConfigureAwait(false);
            }

            disks.Add((vdi, sr));
        }

        return disks;
    }

    /// <summary>Unplugs and destroys the SR's PBDs, then forgets the SR (its VDI records go with it; no file is deleted).</summary>
    private async Task ForgetAsync(string srRef, CancellationToken cancellationToken, List<(string Ref, JsonObject Record)>? pbds = null)
    {
        if (pbds is null)
        {
            pbds = [];
            foreach (var pbdRef in (await Xapi.GetRecordAsync("SR", srRef, cancellationToken).ConfigureAwait(false)).Set("PBDs"))
            {
                pbds.Add((pbdRef, await Xapi.GetRecordAsync("PBD", pbdRef, cancellationToken).ConfigureAwait(false)));
            }
        }

        foreach (var (pbdRef, pbd) in pbds)
        {
            if (pbd.Bool("currently_attached"))
            {
                await Xapi.RunTaskAsync("PBD.unplug", null, TaskTimeout, cancellationToken, pbdRef).ConfigureAwait(false);
            }

            await Xapi.CallAsync("PBD.destroy", cancellationToken, pbdRef).ConfigureAwait(false);
        }

        await Xapi.CallAsync("SR.forget", cancellationToken, srRef).ConfigureAwait(false);
    }

    /// <summary>An SR backend failure says most in its message (e.g. "NFS mount error …").</summary>
    private static string Describe(XapiException ex) =>
        ex.Code.StartsWith("SR_BACKEND_FAILURE", StringComparison.Ordinal) && ex.Parameters.Count > 1
            ? $"{string.Join(" ", ex.Parameters.Where(p => p.Length > 0))} ({ex.Code})"
            : ex.Message;
}
