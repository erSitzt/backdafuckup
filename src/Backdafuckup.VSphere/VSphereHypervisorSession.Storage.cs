using Backdafuckup.Core.Hypervisor;
using Backdafuckup.VSphere.Vim;

namespace Backdafuckup.VSphere;

internal sealed partial class VSphereHypervisorSession : IVmStorageLocator, IVmDiskSource
{
    /// <summary>The datastores of the VM's disks a backup reads (independent disks and those the job leaves out are left out, as the backup does).</summary>
    public async Task<IReadOnlyList<string>?> GetVmStorageIdsAsync(string vmNativeId, VmDiskSelection? disks, CancellationToken cancellationToken)
    {
        var vm = await VSphereInventory.FindVmAsync(Vim, vmNativeId, cancellationToken).ConfigureAwait(false);
        if (vm is null)
        {
            return null;
        }

        var devices = (await Vim.RetrievePropertiesAsync([vm.Ref], ["config.hardware.device"], cancellationToken).ConfigureAwait(false)).FirstOrDefault()?["config.hardware.device"];
        var (usable, _, _, _) = VSphereBackupSession.Classify(devices, disks, vm.Name);
        return [.. usable.Select(d => d.DatastoreId).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }

    /// <summary>The VM's disks in device order; independent disks, raw device mappings and multi-writer disks are named as never backed up.</summary>
    public async Task<IReadOnlyList<VmDiskInfo>?> GetVmDisksAsync(string vmNativeId, CancellationToken cancellationToken)
    {
        var vm = await VSphereInventory.FindVmAsync(Vim, vmNativeId, cancellationToken).ConfigureAwait(false);
        if (vm is null)
        {
            return null;
        }

        var devices = (await Vim.RetrievePropertiesAsync([vm.Ref], ["config.hardware.device"], cancellationToken).ConfigureAwait(false)).FirstOrDefault()?["config.hardware.device"];
        var (_, _, _, all) = VSphereBackupSession.Classify(devices, null, vm.Name);
        var ids = all.Select(d => d.StorageName).OfType<string>().Distinct(StringComparer.Ordinal).Select(id => new ManagedObjectReference("Datastore", id)).ToList();
        var names = ids.Count == 0 ? new Dictionary<string, string>()
            : (await Vim.RetrievePropertiesAsync(ids, ["summary.name"], cancellationToken).ConfigureAwait(false)).ToDictionary(d => d.Obj.Value, d => d.Str("summary.name") ?? d.Obj.Value, StringComparer.Ordinal);
        return [.. all.Select(d => d with { StorageName = d.StorageName is { } id ? names.GetValueOrDefault(id, id) : null })];
    }
}
