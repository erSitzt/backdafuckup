using System.Collections.Concurrent;
using System.Globalization;
using System.Xml.Linq;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;
using Backdafuckup.VSphere.Vim;

namespace Backdafuckup.VSphere;

/// <summary>
/// Managed proxy VMs in vCenter (spec 2026-12-10-1653): a template per placement made from the cloud image's raw disk
/// (created with CreateVM_Task, its disk uploaded over the host's datastore HTTP interface, never powered on), thin clones
/// of it with a cloud-init NoCloud seed as CD-ROM, and their removal. Each VM carries its proxy's id in
/// <c>extraConfig</c>; nothing without that mark is changed or removed.
/// </summary>
internal sealed class VSphereManagedProxies(VSphereHypervisorSession session)
{
    /// <summary>extraConfig key of a proxy VM: the proxy's id ("N" format).</summary>
    internal const string ProxyKey = "backdafuckup.managedProxy";

    /// <summary>extraConfig key of a template: the image version it was made from.</summary>
    internal const string TemplateKey = "backdafuckup.managedProxyTemplate";

    internal const string AnnotationStart = "backdafuckup ";

    /// <summary>What the service account needs, by the object it is checked on.</summary>
    internal static readonly IReadOnlyList<string> FolderPrivileges =
    [
        "VirtualMachine.Inventory.Create", "VirtualMachine.Inventory.CreateFromExisting", "VirtualMachine.Inventory.Delete", "VirtualMachine.Provisioning.Clone", "VirtualMachine.Provisioning.DeployTemplate",
        "VirtualMachine.Provisioning.MarkAsTemplate", "VirtualMachine.Config.AddExistingDisk", "VirtualMachine.Config.AddRemoveDevice", "VirtualMachine.Config.EditDevice",
        "VirtualMachine.Config.DiskExtend", "VirtualMachine.Config.AdvancedConfig", "VirtualMachine.Config.CPUCount", "VirtualMachine.Config.Memory",
        "VirtualMachine.Config.Annotation", "VirtualMachine.Interact.PowerOn", "VirtualMachine.Interact.PowerOff", "VirtualMachine.Interact.SetCDMedia",
    ];

    internal static readonly IReadOnlyList<string> PoolPrivileges = ["Resource.AssignVMToPool"];

    internal static readonly IReadOnlyList<string> DatastorePrivileges = ["Datastore.AllocateSpace", "Datastore.Browse", "Datastore.FileManagement"];

    internal static readonly IReadOnlyList<string> NetworkPrivileges = ["Network.Assign"];

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> TemplateLocks = new(StringComparer.Ordinal);
    private static readonly long GiB = 1L << 30;

    private VimSession Vim => session.Vim;

    public async Task<IReadOnlyList<string>> CheckAsync(ManagedProxyConfig config, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(config);
        var problems = new List<string>(config.Problems());
        string? sessionKey = null;
        foreach (var placement in config.Placements)
        {
            Target target;
            try
            {
                target = await ResolveAsync(placement, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                problems.Add(ex.Message);
                continue;
            }

            if (Vim.Content.AuthorizationManager is not { } authorization)
            {
                continue;
            }

            sessionKey ??= (await Vim.RetrievePropertiesAsync([Vim.Content.SessionManager], ["currentSession"], cancellationToken).ConfigureAwait(false))
                .FirstOrDefault()?["currentSession"]?.Str("key");
            if (sessionKey is null)
            {
                continue;
            }

            var checks = new (ManagedObjectReference Entity, string What, IReadOnlyList<string> Privileges)[]
            {
                (target.Folder, $"VM folder {target.FolderName}", FolderPrivileges),
                (target.Pool, $"resource pool {target.PoolName}", PoolPrivileges),
                (target.Datastore, $"datastore {target.DatastoreName}", DatastorePrivileges),
                (target.Network, $"network {target.NetworkName}", NetworkPrivileges),
            };
            var all = checks.SelectMany(c => c.Privileges).Distinct(StringComparer.Ordinal).ToList();
            var answer = await Vim.InvokeAsync("HasPrivilegeOnEntities", authorization, cancellationToken,
                checks.Select(c => VimXml.Ref("entity", c.Entity)), VimXml.E("sessionId", sessionKey), all.Select(p => VimXml.E("privId", p))).ConfigureAwait(false);
            var granted = new HashSet<(string Entity, string Privilege)>();
            foreach (var entity in answer?.Element.Parent?.Elements(VimXml.Ns + "returnval").Select(e => new VimObject(e)) ?? [])
            {
                var id = entity.Ref("entity")?.Value ?? string.Empty;
                foreach (var privilege in entity.Children("privAvailability").Where(p => p.Bool("isGranted") == true))
                {
                    granted.Add((id, privilege.Str("privId") ?? string.Empty));
                }
            }

            foreach (var (entity, what, privileges) in checks)
            {
                var missing = privileges.Where(p => !granted.Contains((entity.Value, p))).ToList();
                if (missing.Count > 0)
                {
                    problems.Add($"Cluster {target.ComputeName}: the account lacks {string.Join(", ", missing)} on {what}.");
                }
            }
        }

        return problems;
    }

    public async Task<ManagedProxyVm> DeployAsync(ManagedProxyDeployment deployment, IManagedProxyImage image, IOperationLog log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(deployment);
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(log);
        var target = await ResolveAsync(deployment.Placement, cancellationToken).ConfigureAwait(false);
        var template = await TemplateAsync(target, image, deployment.VmName, log, cancellationToken).ConfigureAwait(false);

        // The seed goes next to the template; it holds the install token and is deleted once the proxy enrolled.
        var seedName = SeedName(deployment.ProxyId);
        var seedFile = $"[{target.DatastoreName}] {template.Directory}/{seedName}";
        using (var seed = new MemoryStream(deployment.SeedIso, writable: false))
        {
            await VSphereDatastoreHttp.PutAsync(session, target.Host, target.DatastoreName, $"{template.Directory}/{seedName}", seed, deployment.SeedIso.Length, cancellationToken)
                .ConfigureAwait(false);
        }

        var spec = VimXml.E(
            "spec",
            VimXml.E(
                "location",
                VimXml.Ref("datastore", target.Datastore),
                VimXml.Ref("pool", target.Pool),
                VimXml.Ref("host", target.Host),
                VimXml.E(
                    "disk",
                    VimXml.E("diskId", template.DiskKey),
                    VimXml.Ref("datastore", target.Datastore),
                    VimXml.Typed("diskBackingInfo", "VirtualDiskFlatVer2BackingInfo", VimXml.E("fileName", string.Empty), VimXml.E("diskMode", "persistent"), VimXml.E("thinProvisioned", "true")))),
            VimXml.E("template", "false"),
            VimXml.E(
                "config",
                VimXml.E("annotation", ProxyAnnotation(deployment.ProxyId)),
                VimXml.E("numCPUs", deployment.Cpus),
                VimXml.E("memoryMB", deployment.MemoryMb),
                VimXml.E(
                    "deviceChange",
                    VimXml.E("operation", "add"),
                    VimXml.Typed(
                        "device", "VirtualCdrom",
                        VimXml.E("key", -301),
                        VimXml.Typed("backing", "VirtualCdromIsoBackingInfo", VimXml.E("fileName", seedFile)),
                        VimXml.E("connectable", VimXml.E("startConnected", "true"), VimXml.E("allowGuestControl", "false"), VimXml.E("connected", "false")),
                        VimXml.E("controllerKey", template.IdeControllerKey),
                        VimXml.E("unitNumber", 0))),
                Option(TemplateKey, string.Empty),
                Option(ProxyKey, deployment.ProxyId.ToString("N"))),
            VimXml.E("powerOn", "false"));
        ManagedObjectReference vm;
        try
        {
            var task = await Vim.StartTaskAsync("CloneVM_Task", template.Vm, cancellationToken, VimXml.Ref("folder", target.Folder), VimXml.E("name", deployment.VmName), spec)
                .ConfigureAwait(false);
            vm = (await Vim.WaitForTaskAsync(task, cancellationToken).ConfigureAwait(false))?.AsRef()
                 ?? throw new InvalidDataException($"vCenter {Vim.Endpoint}: CloneVM_Task for {deployment.VmName} returned no VM.");
        }
        catch (Exception ex) when (ex is VimFaultException or VimTaskException)
        {
            await DeleteFileAsync(seedFile, target.Datacenter, CancellationToken.None).ConfigureAwait(false);
            throw new InvalidOperationException(
                $"vCenter {Vim.Endpoint} could not clone proxy VM {deployment.VmName} from template {template.Name} into cluster {target.ComputeName} on datastore {target.DatastoreName}: {ex.Message}", ex);
        }

        var diskBytes = deployment.DiskGb * GiB;
        var disk = (await DevicesAsync(vm, cancellationToken).ConfigureAwait(false)).FirstOrDefault(d => d.Type == "VirtualDisk")
                   ?? throw new InvalidDataException($"vCenter {Vim.Endpoint}: the new proxy VM {deployment.VmName} has no disk.");
        if ((disk.Long("capacityInKB") ?? 0) * 1024 < diskBytes)
        {
            var task = await Vim.StartTaskAsync("ReconfigVM_Task", vm, cancellationToken, VimXml.E(
                "spec",
                VimXml.E(
                    "deviceChange",
                    VimXml.E("operation", "edit"),
                    VimXml.Typed(
                        "device", "VirtualDisk",
                        VimXml.E("key", disk.Int("key")),
                        VimXml.Typed("backing", "VirtualDiskFlatVer2BackingInfo", VimXml.E("fileName", disk.Child("backing")?.Str("fileName")), VimXml.E("diskMode", "persistent")),
                        VimXml.E("controllerKey", disk.Int("controllerKey")),
                        VimXml.E("unitNumber", disk.Int("unitNumber")),
                        VimXml.E("capacityInKB", diskBytes / 1024))))).ConfigureAwait(false);
            await Vim.WaitForTaskAsync(task, cancellationToken).ConfigureAwait(false);
        }

        await Vim.WaitForTaskAsync(await Vim.StartTaskAsync("PowerOnVM_Task", vm, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        log.Info($"Deployed proxy VM {deployment.VmName} ({vm.Value}) from template {template.Name} in cluster {target.ComputeName}: datastore {target.DatastoreName}, " +
                 $"network {target.NetworkName}, {deployment.Cpus} vCPU, {deployment.MemoryMb} MB, {deployment.DiskGb} GB; it is starting.");
        return new ManagedProxyVm(vm.Value, deployment.VmName, seedFile, target.Datacenter.Value);
    }

    public async Task FinishAsync(ManagedProxyVm proxyVm, IOperationLog log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(proxyVm);
        if (proxyVm.SeedFile is not { } seed)
        {
            return;
        }

        var vm = new ManagedObjectReference("VirtualMachine", proxyVm.VmId);
        var cdrom = (await DevicesAsync(vm, cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(d => d.Type == "VirtualCdrom" && string.Equals(d.Child("backing")?.Str("fileName"), seed, StringComparison.Ordinal));
        if (cdrom is not null)
        {
            // Away from the ISO: a client device that is not connected, so the VM no longer refers to the file.
            var task = await Vim.StartTaskAsync("ReconfigVM_Task", vm, cancellationToken, VimXml.E(
                "spec",
                VimXml.E(
                    "deviceChange",
                    VimXml.E("operation", "edit"),
                    VimXml.Typed(
                        "device", "VirtualCdrom",
                        VimXml.E("key", cdrom.Int("key")),
                        VimXml.Typed("backing", "VirtualCdromRemotePassthroughBackingInfo", VimXml.E("deviceName", string.Empty), VimXml.E("exclusive", "false")),
                        VimXml.E("connectable", VimXml.E("startConnected", "false"), VimXml.E("allowGuestControl", "false"), VimXml.E("connected", "false")),
                        VimXml.E("controllerKey", cdrom.Int("controllerKey")),
                        VimXml.E("unitNumber", cdrom.Int("unitNumber")))))).ConfigureAwait(false);
            using var watch = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var answering = AnswerCdromLockAsync(vm, proxyVm.Name, log, watch.Token);
            try
            {
                await Vim.WaitForTaskAsync(task, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await watch.CancelAsync().ConfigureAwait(false);
                try
                {
                    await answering.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }
        }

        if (proxyVm.DatacenterId is { } datacenter)
        {
            await DeleteFileAsync(seed, new ManagedObjectReference("Datacenter", datacenter), cancellationToken).ConfigureAwait(false);
        }

        log.Info($"Removed the setup CD of proxy VM {proxyVm.Name} ({seed}); it held the install token.");
    }

    /// <summary>
    /// Linux locks the CD-ROM door while a medium is in (udev's <c>cdrom_id --lock-media</c>), so taking the seed out
    /// raises the VM question "The guest operating system has locked the CD-ROM door …", and the reconfiguration waits
    /// for its answer (vCenter gives up after some minutes). It is answered with Yes: cloud-init read the seed long ago.
    /// </summary>
    private async Task AnswerCdromLockAsync(ManagedObjectReference vm, string name, IOperationLog log, CancellationToken cancellationToken)
    {
        var answered = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            var question = (await Vim.RetrievePropertiesAsync([vm], ["runtime.question"], cancellationToken).ConfigureAwait(false)).FirstOrDefault()?["runtime.question"];
            if (question?.Str("id") is not { } id || answered.Contains(id))
            {
                continue;
            }

            var cdrom = question.Children("message").Any(m => m.Str("id") == CdromLockedMessage)
                        || question.Str("text")?.Contains(CdromLockedMessage, StringComparison.Ordinal) == true
                        || question.Str("text")?.Contains("locked the CD-ROM door", StringComparison.OrdinalIgnoreCase) == true;
            var yes = question.Child("choice")?.Children("choiceInfo")
                .FirstOrDefault(c => new[] { c.Str("label"), c.Str("summary") }.Any(t => t is not null && (t.Equals("Yes", StringComparison.OrdinalIgnoreCase) || t.EndsWith(".yes", StringComparison.OrdinalIgnoreCase))));
            if (!cdrom || yes?.Str("key") is not { } key)
            {
                continue;
            }

            answered.Add(id);
            try
            {
                await Vim.InvokeAsync("AnswerVM", vm, cancellationToken, VimXml.E("questionId", id), VimXml.E("answerChoice", key)).ConfigureAwait(false);
                log.Info($"Proxy VM {name} ({vm.Value}) had locked its CD-ROM door; answered vCenter's question with Yes to take the setup CD out.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.Warning($"Proxy VM {name} ({vm.Value}) asks whether to override its locked CD-ROM door; answering in vCenter failed: {ex.Message}");
            }
        }
    }

    /// <summary>The id of vCenter's message when the guest locked the CD-ROM door that is being disconnected.</summary>
    internal const string CdromLockedMessage = "msg.cdromdisconnect.locked";

    public async Task RemoveAsync(string vmId, Guid proxyId, IOperationLog log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(log);
        var vm = new ManagedObjectReference("VirtualMachine", vmId);
        var row = (await Vim.RetrievePropertiesAsync([vm], ["name", "config.template", "config.extraConfig", "config.hardware.device", "config.files.vmPathName", "runtime.powerState"], cancellationToken)
            .ConfigureAwait(false)).FirstOrDefault();
        if (row is null)
        {
            return;
        }

        // vSphere copies extraConfig into clones: a template is a template with our template mark and no proxy mark. One whose
        // making stopped half-way is still a VM, never powered on.
        var name = row.Str("name") ?? vmId;
        var ours = proxyId == Guid.Empty
            ? Extra(row, TemplateKey) is not null && Extra(row, ProxyKey) is null && (row.Str("config.template") == "true" || row.Str("runtime.powerState") == "poweredOff")
            : string.Equals(Extra(row, ProxyKey), proxyId.ToString("N"), StringComparison.OrdinalIgnoreCase);
        if (!ours)
        {
            throw new InvalidOperationException(
                $"VM {name} ({vmId}) in vCenter {Vim.Endpoint} is not {(proxyId == Guid.Empty ? "a managed proxy template" : $"the managed proxy {proxyId}")}; it was not removed.");
        }

        // A seed ISO still attached (the proxy never enrolled) lives next to the template, so removing the VM leaves it behind.
        var seed = row["config.hardware.device"]?.Items
            .Where(d => d.Type == "VirtualCdrom" && d.Child("backing")?.Type == "VirtualCdromIsoBackingInfo")
            .Select(d => (File: d.Child("backing")?.Str("fileName"), Datastore: d.Child("backing")?.Ref("datastore")))
            .FirstOrDefault(s => s.File?.Contains("/bdfu-seed-", StringComparison.Ordinal) == true);
        var upload = proxyId == Guid.Empty ? UnattachedUploadFolder(row) : null;
        await VSphereRestoreSession.DestroyAsync(Vim, vm, cancellationToken).ConfigureAwait(false);
        if (seed is { File: { } file } && await DatacenterAsync(seed.Value.Datastore?.Value ?? await DatastoreIdAsync(file, cancellationToken).ConfigureAwait(false), cancellationToken)
                .ConfigureAwait(false) is { } datacenter)
        {
            await DeleteFileAsync(file, datacenter, cancellationToken).ConfigureAwait(false);
        }

        var folderGone = upload is not null && await RemoveUploadFolderAsync(upload, name, log, cancellationToken).ConfigureAwait(false);
        log.Info($"Removed {(proxyId == Guid.Empty ? "proxy template" : "proxy VM")} {name} ({vmId})" +
                 (folderGone ? $" and its folder {upload}, which held the disk upload that was never attached." : "."));
    }

    /// <summary>
    /// The folder of a template VM whose making stopped before its disk was attached ("[ds] folder"), or null. vCenter made the folder
    /// for this VM alone; removing the VM leaves the uploaded disk files in it, because they are no file of the VM yet.
    /// </summary>
    private static string? UnattachedUploadFolder(VimObjectContent row)
    {
        if (row["config.hardware.device"]?.Items.Any(d => d.Type == "VirtualDisk") == true
            || row.Str("config.files.vmPathName") is not { } vmx || !vmx.StartsWith('[') || vmx.IndexOf(']', StringComparison.Ordinal) is not (> 1 and var end))
        {
            return null;
        }

        var datastore = vmx[1..end];
        var path = vmx[(end + 1)..].TrimStart();
        return path.Contains('/', StringComparison.Ordinal) ? $"[{datastore}] {Directory(vmx, datastore)}" : null;
    }

    /// <summary>Removes the folder of a half-made template; a failure is a warning, as the VM itself is gone.</summary>
    private async Task<bool> RemoveUploadFolderAsync(string folder, string template, IOperationLog log, CancellationToken cancellationToken)
    {
        try
        {
            return await DatacenterAsync(await DatastoreIdAsync(folder, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false) is { } datacenter
                   && await DeleteFileAsync(folder, datacenter, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is VimFaultException or VimTaskException)
        {
            log.Warning($"The folder {folder} of proxy template {template} in vCenter {Vim.Endpoint} could not be removed: {ex.Message}. " +
                        "It holds only the disk upload of a template whose making stopped; remove it in the datastore browser.");
            return false;
        }
    }

    /// <summary>The seed ISO's file name: fixed per proxy, so a cleanup finds one a deployment left behind.</summary>
    internal static string SeedName(Guid proxyId) => $"bdfu-seed-{proxyId:N}.iso";

    public async Task RemoveSeedAsync(Guid proxyId, IOperationLog log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(log);
        var templates = (await FindAsync(cancellationToken).ConfigureAwait(false)).Where(t => t.IsTemplate && t.ProxyId == Guid.Empty).ToList();
        if (templates.Count == 0)
        {
            return;
        }

        foreach (var row in await Vim.RetrievePropertiesAsync([.. templates.Select(t => new ManagedObjectReference("VirtualMachine", t.VmId))], ["config.files.vmPathName"],
                     cancellationToken).ConfigureAwait(false))
        {
            if (row.Str("config.files.vmPathName") is not { } vmx || !vmx.StartsWith('[') || vmx.IndexOf(']', StringComparison.Ordinal) is not (> 1 and var end))
            {
                continue;
            }

            var datastore = vmx[1..end];
            var file = $"[{datastore}] {Directory(vmx, datastore)}/{SeedName(proxyId)}";
            if (await DatacenterAsync(await DatastoreIdAsync(file, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false) is { } datacenter
                && await DeleteFileAsync(file, datacenter, cancellationToken).ConfigureAwait(false))
            {
                log.Info($"Deleted the seed {file} that an unfinished deployment left.");
            }
        }
    }

    public async Task<IReadOnlyList<ManagedProxyVmInfo>> FindAsync(CancellationToken cancellationToken)
    {
        var marked = (await Vim.RetrieveAllAsync("VirtualMachine", ["name", "config.annotation"], cancellationToken).ConfigureAwait(false))
            .Where(v => v.Str("config.annotation")?.StartsWith(AnnotationStart, StringComparison.Ordinal) == true).ToList();
        if (marked.Count == 0)
        {
            return [];
        }

        var found = new List<ManagedProxyVmInfo>();
        foreach (var row in await Vim.RetrievePropertiesAsync([.. marked.Select(m => m.Obj)], ["name", "runtime.powerState", "config.template", "config.extraConfig", "datastore"], cancellationToken)
                     .ConfigureAwait(false))
        {
            var isTemplate = row.Str("config.template") == "true";
            if (Extra(row, ProxyKey) is { } id && Guid.TryParse(id, out var proxyId))
            {
                found.Add(new ManagedProxyVmInfo(row.Obj.Value, row.Str("name") ?? row.Obj.Value, proxyId, row.Str("runtime.powerState") ?? "unknown", isTemplate));
            }
            else if (Extra(row, TemplateKey) is not null)
            {
                found.Add(new ManagedProxyVmInfo(row.Obj.Value, row.Str("name") ?? row.Obj.Value, Guid.Empty, row.Str("runtime.powerState") ?? "unknown", isTemplate, Extra(row, TemplateKey),
                    row["datastore"]?.Items.Select(d => d.AsRef().Value).FirstOrDefault()));
            }
        }

        return found;
    }

    /// <summary>
    /// A managed proxy VM for a session that found no proxy to hot-add its disks: leased from the broker (which deploys one
    /// if needed) and checked like any other proxy. Null when managed proxies are off for the connection or have no placement
    /// in the cluster. The caller disposes the lease when its disks are detached.
    /// </summary>
    internal static async Task<(ProxyVm Proxy, IManagedProxyLease Lease)?> LeaseAsync(
        VSphereHypervisorSession owner, Backdafuckup.Core.Proxies.IProxyPool pool, string? hostId, string? clusterId, IReadOnlyCollection<(string Id, string Name)> datastores,
        string purpose, IOperationLog log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(pool);
        if (owner.Provider.ManagedProxies is not { } broker)
        {
            return null;
        }

        clusterId ??= await ClusterAsync(owner.Vim, hostId, datastores, cancellationToken).ConfigureAwait(false);
        var lease = await broker.AcquireAsync(owner.Settings.ConnectionId, new ManagedProxyNeed(clusterId, [.. datastores.Select(d => d.Id)], purpose), log, cancellationToken)
            .ConfigureAwait(false);
        if (lease is null)
        {
            return null;
        }

        try
        {
            var (usable, refused) = await VSphereHotAdd.ResolveAsync(owner.Vim, pool, cancellationToken, [lease.ProxyId]).ConfigureAwait(false);
            var (chosen, notSeeing) = owner.Provider.Slots.Choose(usable, hostId, clusterId, datastores);
            if (chosen is null)
            {
                var reasons = refused.Where(r => r.Contains(lease.Name, StringComparison.Ordinal)).Concat(notSeeing).ToList();
                throw new InvalidOperationException(
                    $"Managed proxy {lease.Name} cannot hot-add the disks for {purpose}: {(reasons.Count == 0 ? "it is not connected" : string.Join("; ", reasons))}.");
            }

            return (chosen, lease);
        }
        catch
        {
            await lease.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>The cluster (compute resource) of a host, or else of the first datastore's first host.</summary>
    internal static async Task<string?> ClusterAsync(VimSession vim, string? hostId, IReadOnlyCollection<(string Id, string Name)> datastores, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(vim);
        ArgumentNullException.ThrowIfNull(datastores);
        var host = hostId is { Length: > 0 } ? new ManagedObjectReference("HostSystem", hostId) : null;
        if (host is null && datastores.FirstOrDefault().Id is { Length: > 0 } datastoreId)
        {
            host = (await vim.RetrievePropertiesAsync([new ManagedObjectReference("Datastore", datastoreId)], ["host"], cancellationToken).ConfigureAwait(false))
                .FirstOrDefault()?["host"]?.Items.Select(m => m.Ref("key")).OfType<ManagedObjectReference>().FirstOrDefault();
        }

        return host is null ? null
            : (await vim.RetrievePropertiesAsync([host], ["parent"], cancellationToken).ConfigureAwait(false)).FirstOrDefault()?["parent"]?.AsRef().Value;
    }

    internal static string ProxyAnnotation(Guid proxyId) =>
        $"{AnnotationStart}managed proxy {proxyId}. The backup server deploys, updates and removes this VM; change it there, not here.";

    internal static string TemplateAnnotation(string version) =>
        $"{AnnotationStart}managed proxy template ({version}). Never power it on: the backup server clones its proxy VMs from it.";

    /// <summary>The template's name: one per placement datastore and image version (at most 80 characters, as vCenter allows).</summary>
    internal static string TemplateName(string version, string datastoreId)
    {
        var name = $"bdfu-proxy-template-{version}-{datastoreId}";
        return name.Length <= 80 ? name : name[..80];
    }

    /// <summary>The guest OS id for Debian that the vCenter's API version knows.</summary>
    internal static string GuestId(string apiVersion) =>
        Version.TryParse(apiVersion, out var version) && version.Major >= 8 ? "debian12_64Guest"
        : version is not null && version.Major >= 7 ? "debian11_64Guest" : "debian10_64Guest";

    private async Task<Template> TemplateAsync(Target target, IManagedProxyImage image, string forVm, IOperationLog log, CancellationToken cancellationToken)
    {
        var name = TemplateName(image.Version, target.Datastore.Value);
        var gate = TemplateLocks.GetOrAdd($"{Vim.Endpoint}|{name}", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var existing = (await Vim.RetrieveAllAsync("VirtualMachine", ["name", "config.annotation"], cancellationToken).ConfigureAwait(false))
                .Where(v => v.Str("name") == name && v.Str("config.annotation")?.StartsWith(AnnotationStart, StringComparison.Ordinal) == true).Select(v => v.Obj).ToList();
            foreach (var vm in existing)
            {
                var row = (await Vim.RetrievePropertiesAsync([vm], ["config.template", "config.extraConfig", "config.files.vmPathName", "config.hardware.device"], cancellationToken)
                    .ConfigureAwait(false)).FirstOrDefault();
                if (row is null || Extra(row, TemplateKey) != image.Version)
                {
                    continue;
                }

                if (row.Str("config.template") == "true" && Read(vm, name, row) is { } ready)
                {
                    return ready;
                }

                // A template whose making stopped half-way (a crash): it is ours and incomplete, so it is made again.
                log.Warning($"Template {name} ({vm.Value}) was left incomplete; it is removed and made again.");
                var upload = UnattachedUploadFolder(row);
                await VSphereRestoreSession.DestroyAsync(Vim, vm, cancellationToken).ConfigureAwait(false);
                if (upload is not null)
                {
                    await RemoveUploadFolderAsync(upload, name, log, cancellationToken).ConfigureAwait(false);
                }
            }

            log.Info($"Making template {name} for proxy VM {forVm}: uploading image {image.Version} ({VSphereDatastoreHttp.Size(image.Length)}) to datastore {target.DatastoreName} " +
                     $"through ESXi host {target.HostName}. This happens once per datastore and image version.");
            return await CreateTemplateAsync(target, image, name, log, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Template> CreateTemplateAsync(Target target, IManagedProxyImage image, string name, IOperationLog log, CancellationToken cancellationToken)
    {
        var nic = await VSphereVmSpecBuilder.NetworkBackingAsync(Vim, target.Network.Value, cancellationToken).ConfigureAwait(false);
        var config = VimXml.E(
            "config",
            VimXml.E("name", name),
            VimXml.E("guestId", GuestId(Vim.Content.About.ApiVersion)),
            VimXml.E("annotation", TemplateAnnotation(image.Version)),
            VimXml.E("files", VimXml.E("vmPathName", $"[{target.DatastoreName}]")),
            VimXml.E("numCPUs", 2),
            VimXml.E("memoryMB", 2048),
            VimXml.E("deviceChange", VimXml.E("operation", "add"), VimXml.Typed("device", "ParaVirtualSCSIController", VimXml.E("key", -101), VimXml.E("busNumber", 0), VimXml.E("sharedBus", "noSharing"))),
            VimXml.E(
                "deviceChange",
                VimXml.E("operation", "add"),
                VimXml.Typed(
                    "device", "VirtualVmxnet3",
                    VimXml.E("key", -103),
                    nic,
                    VimXml.E("connectable", VimXml.E("startConnected", "true"), VimXml.E("allowGuestControl", "true"), VimXml.E("connected", "false")),
                    VimXml.E("addressType", "generated"))),
            Option("disk.EnableUUID", "TRUE"),
            Option(TemplateKey, image.Version),
            VimXml.E("firmware", "bios"));
        ManagedObjectReference vm;
        try
        {
            var task = await Vim.StartTaskAsync("CreateVM_Task", target.Folder, cancellationToken, config, VimXml.Ref("pool", target.Pool), VimXml.Ref("host", target.Host)).ConfigureAwait(false);
            vm = (await Vim.WaitForTaskAsync(task, cancellationToken).ConfigureAwait(false))?.AsRef()
                 ?? throw new InvalidDataException($"vCenter {Vim.Endpoint}: CreateVM_Task for {name} returned no VM.");
        }
        catch (Exception ex) when (ex is VimFaultException or VimTaskException)
        {
            throw new InvalidOperationException($"vCenter {Vim.Endpoint} could not create template VM {name} in cluster {target.ComputeName} on datastore {target.DatastoreName}: {ex.Message}", ex);
        }

        var vmx = (await Vim.RetrievePropertiesAsync([vm], ["config.files.vmPathName"], cancellationToken).ConfigureAwait(false)).FirstOrDefault()?.Str("config.files.vmPathName")
                  ?? throw new InvalidDataException($"vCenter {Vim.Endpoint}: the new VM {name} has no files.");
        var directory = Directory(vmx, target.DatastoreName);
        const string Descriptor = "bdfu-proxy-disk.vmdk";
        const string Flat = "bdfu-proxy-disk-flat.vmdk";
        var descriptor = System.Text.Encoding.UTF8.GetBytes(VSphereDatastoreHttp.FlatDescriptor(Flat, image.Length));
        using (var text = new MemoryStream(descriptor, writable: false))
        {
            await VSphereDatastoreHttp.PutAsync(session, target.Host, target.DatastoreName, $"{directory}/{Descriptor}", text, descriptor.Length, cancellationToken).ConfigureAwait(false);
        }

        var started = DateTimeOffset.UtcNow;
        var raw = await image.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using (raw.ConfigureAwait(false))
        {
            await VSphereDatastoreHttp.PutAsync(session, target.Host, target.DatastoreName, $"{directory}/{Flat}", raw, image.Length, cancellationToken).ConfigureAwait(false);
        }

        var controller = (await DevicesAsync(vm, cancellationToken).ConfigureAwait(false)).FirstOrDefault(d => d.Type == "ParaVirtualSCSIController")?.Int("key")
                         ?? throw new InvalidDataException($"vCenter {Vim.Endpoint}: template VM {name} has no PVSCSI controller.");
        var attach = await Vim.StartTaskAsync("ReconfigVM_Task", vm, cancellationToken, VimXml.E(
            "spec",
            VimXml.E(
                "deviceChange",
                VimXml.E("operation", "add"),
                VimXml.Typed(
                    "device", "VirtualDisk",
                    VimXml.E("key", -201),
                    VimXml.Typed("backing", "VirtualDiskFlatVer2BackingInfo", VimXml.E("fileName", $"[{target.DatastoreName}] {directory}/{Descriptor}"), VimXml.E("diskMode", "persistent")),
                    VimXml.E("controllerKey", controller),
                    VimXml.E("unitNumber", 0),
                    VimXml.E("capacityInKB", image.Length / 1024))))).ConfigureAwait(false);
        await Vim.WaitForTaskAsync(attach, cancellationToken).ConfigureAwait(false);
        await Vim.InvokeAsync("MarkAsTemplate", vm, cancellationToken).ConfigureAwait(false);
        var row = (await Vim.RetrievePropertiesAsync([vm], ["config.files.vmPathName", "config.hardware.device"], cancellationToken).ConfigureAwait(false)).FirstOrDefault();
        var seconds = Math.Max(1, (DateTimeOffset.UtcNow - started).TotalSeconds);
        log.Info($"Template {name} ({vm.Value}) is ready: {VSphereDatastoreHttp.Size(image.Length)} uploaded in {seconds:0} s " +
                 $"({(image.Length / seconds / (1024 * 1024)).ToString("0", CultureInfo.InvariantCulture)} MiB/s).");
        return (row is null ? null : Read(vm, name, row)) ?? throw new InvalidDataException($"vCenter {Vim.Endpoint}: template VM {name} has no disk after its making.");
    }

    private static Template? Read(ManagedObjectReference vm, string name, VimObjectContent row)
    {
        var devices = row["config.hardware.device"]?.Items.ToList() ?? [];
        if (devices.FirstOrDefault(d => d.Type == "VirtualDisk")?.Int("key") is not { } disk || row.Str("config.files.vmPathName") is not { } vmx)
        {
            return null;
        }

        var datastore = vmx[1..vmx.IndexOf(']', StringComparison.Ordinal)];
        var ide = devices.Where(d => d.Type == "VirtualIDEController").Select(d => d.Int("key")).FirstOrDefault() ?? 200;
        return new Template(vm, name, Directory(vmx, datastore), disk, ide);
    }

    /// <summary>"[ds] folder/name.vmx" → "folder".</summary>
    private static string Directory(string vmxPath, string datastoreName)
    {
        var path = vmxPath[(datastoreName.Length + 2)..].TrimStart();
        return path.Contains('/', StringComparison.Ordinal) ? path[..path.LastIndexOf('/')] : path;
    }

    /// <summary>Deletes a datastore file; false when it was not there.</summary>
    private async Task<bool> DeleteFileAsync(string file, ManagedObjectReference datacenter, CancellationToken cancellationToken)
    {
        if (Vim.Content.FileManager is not { } fileManager)
        {
            return false;
        }

        try
        {
            var task = await Vim.StartTaskAsync("DeleteDatastoreFile_Task", fileManager, cancellationToken, VimXml.E("name", file), VimXml.Ref("datacenter", datacenter)).ConfigureAwait(false);
            await Vim.WaitForTaskAsync(task, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when ((ex is VimFaultException { FaultType: "FileNotFound" }) || (ex is VimTaskException task && task.FaultType == "FileNotFound"))
        {
            return false;
        }
    }

    /// <summary>The datastore of a path "[name] folder/file" by its name, or null.</summary>
    private async Task<string?> DatastoreIdAsync(string file, CancellationToken cancellationToken)
    {
        var name = file.StartsWith('[') && file.IndexOf(']', StringComparison.Ordinal) is > 1 and var end ? file[1..end] : null;
        return name is null ? null
            : (await Vim.RetrieveAllAsync("Datastore", ["summary.name"], cancellationToken).ConfigureAwait(false)).FirstOrDefault(d => d.Str("summary.name") == name)?.Obj.Value;
    }

    private async Task<ManagedObjectReference?> DatacenterAsync(string? datastoreId, CancellationToken cancellationToken)
    {
        if (datastoreId is null)
        {
            return null;
        }

        foreach (var dc in await Vim.RetrieveAllAsync("Datacenter", ["datastore"], cancellationToken).ConfigureAwait(false))
        {
            if (dc["datastore"]?.Items.Any(i => i.Value == datastoreId) == true)
            {
                return dc.Obj;
            }
        }

        return null;
    }

    private async Task<IReadOnlyList<VimObject>> DevicesAsync(ManagedObjectReference vm, CancellationToken cancellationToken) =>
        (await Vim.RetrievePropertiesAsync([vm], ["config.hardware.device"], cancellationToken).ConfigureAwait(false)).FirstOrDefault()?["config.hardware.device"]?.Items.ToList() ?? [];

    private static XElement Option(string key, string value) => VimXml.E("extraConfig", VimXml.E("key", key), VimXml.AnyString("value", value));

    private static string? Extra(VimObjectContent row, string key) =>
        row["config.extraConfig"]?.Items.FirstOrDefault(o => string.Equals(o.Str("key"), key, StringComparison.Ordinal))?.Str("value");

    /// <summary>The vCenter objects of a placement, checked: they exist, the datastore and network are the cluster's, a host is usable.</summary>
    private async Task<Target> ResolveAsync(ManagedProxyPlacement placement, CancellationToken cancellationToken)
    {
        var compute = new ManagedObjectReference(placement.ComputeResourceId.StartsWith("domain-s", StringComparison.Ordinal) ? "ComputeResource" : "ClusterComputeResource", placement.ComputeResourceId);
        var row = (await Vim.RetrievePropertiesAsync([compute], ["name", "resourcePool", "host", "datastore", "network"], cancellationToken).ConfigureAwait(false)).FirstOrDefault()
                  ?? throw new InvalidOperationException($"Cluster {placement.ComputeResourceId} does not exist in vCenter {Vim.Endpoint}.");
        var computeName = row.Str("name") ?? placement.ComputeResourceId;
        var datastore = new ManagedObjectReference("Datastore", placement.DatastoreId);
        var datastoreName = (await Vim.RetrievePropertiesAsync([datastore], ["summary.name"], cancellationToken).ConfigureAwait(false)).FirstOrDefault()?.Str("summary.name")
                            ?? throw new InvalidOperationException($"Cluster {computeName}: datastore {placement.DatastoreId} does not exist in vCenter {Vim.Endpoint}.");
        if (row["datastore"]?.Items.Any(d => d.Value == placement.DatastoreId) != true)
        {
            throw new InvalidOperationException($"Cluster {computeName}: datastore {datastoreName} is not mounted on its hosts.");
        }

        var network = new ManagedObjectReference(placement.NetworkId.StartsWith("dvportgroup-", StringComparison.Ordinal) ? "DistributedVirtualPortgroup" : "Network", placement.NetworkId);
        var networkName = (await Vim.RetrievePropertiesAsync([network], ["name"], cancellationToken).ConfigureAwait(false)).FirstOrDefault()?.Str("name")
                          ?? throw new InvalidOperationException($"Cluster {computeName}: network {placement.NetworkId} does not exist in vCenter {Vim.Endpoint}.");
        if (row["network"]?.Items.Any(n => n.Value == placement.NetworkId) != true)
        {
            throw new InvalidOperationException($"Cluster {computeName}: network {networkName} is not available on its hosts.");
        }

        var pool = placement.ResourcePoolId is { Length: > 0 } poolId ? new ManagedObjectReference("ResourcePool", poolId)
            : row["resourcePool"]?.AsRef() ?? throw new InvalidOperationException($"Cluster {computeName} has no resource pool.");
        var poolName = (await Vim.RetrievePropertiesAsync([pool], ["name"], cancellationToken).ConfigureAwait(false)).FirstOrDefault()?.Str("name")
                       ?? throw new InvalidOperationException($"Cluster {computeName}: resource pool {pool.Value} does not exist in vCenter {Vim.Endpoint}.");

        ManagedObjectReference? datacenter = null;
        ManagedObjectReference? vmFolder = null;
        foreach (var dc in await Vim.RetrieveAllAsync("Datacenter", ["datastore", "vmFolder"], cancellationToken).ConfigureAwait(false))
        {
            if (dc["datastore"]?.Items.Any(i => i.Value == placement.DatastoreId) == true)
            {
                datacenter = dc.Obj;
                vmFolder = dc["vmFolder"]?.AsRef();
                break;
            }
        }

        if (datacenter is null || vmFolder is null)
        {
            throw new InvalidOperationException($"Cluster {computeName}: datastore {datastoreName} belongs to no datacenter of vCenter {Vim.Endpoint}.");
        }

        var folder = placement.FolderId is { Length: > 0 } folderId ? new ManagedObjectReference("Folder", folderId) : vmFolder;
        var folderName = (await Vim.RetrievePropertiesAsync([folder], ["name"], cancellationToken).ConfigureAwait(false)).FirstOrDefault()?.Str("name")
                         ?? throw new InvalidOperationException($"Cluster {computeName}: VM folder {folder.Value} does not exist in vCenter {Vim.Endpoint}.");

        var hosts = row["host"]?.Items.Select(h => h.AsRef()).ToList() ?? [];
        var hostRows = hosts.Count == 0 ? [] : await Vim.RetrievePropertiesAsync(hosts, ["name", "runtime.connectionState", "runtime.inMaintenanceMode", "datastore"], cancellationToken).ConfigureAwait(false);
        var host = hostRows.Where(h => h.Str("runtime.connectionState") == "connected" && h.Str("runtime.inMaintenanceMode") != "true"
                                       && h["datastore"]?.Items.Any(d => d.Value == placement.DatastoreId) == true)
                       .OrderBy(h => h.Str("name"), StringComparer.Ordinal).FirstOrDefault()
                   ?? throw new InvalidOperationException($"Cluster {computeName}: no connected ESXi host outside maintenance mode sees datastore {datastoreName}.");
        return new Target(compute, computeName, pool, poolName, folder, folderName, datastore, datastoreName, datacenter, host.Obj, host.Str("name") ?? host.Obj.Value, network, networkName);
    }

    private sealed record Target(
        ManagedObjectReference Compute, string ComputeName, ManagedObjectReference Pool, string PoolName, ManagedObjectReference Folder, string FolderName,
        ManagedObjectReference Datastore, string DatastoreName, ManagedObjectReference Datacenter, ManagedObjectReference Host, string HostName,
        ManagedObjectReference Network, string NetworkName);

    private sealed record Template(ManagedObjectReference Vm, string Name, string Directory, int DiskKey, int IdeControllerKey);
}
