using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;
using Backdafuckup.Core.Repository;
using Backdafuckup.FileLevel;
using Backdafuckup.FileLevel.Machines;

namespace Backdafuckup.Server.Engine;

/// <summary>
/// Reads the UEFI boot manager from a restore point's EFI system partition before the VM is created, for the Secure Boot
/// fallback (spec 2026-12-14-1553, E). It never fails a restore: what it cannot read leaves Secure Boot as backed up.
/// </summary>
internal static class BootManagerProbe
{
    /// <summary>
    /// The boot manager of a restore point with UEFI and Secure Boot (a VM's, or a computer's restored as a VM); null for
    /// BIOS, Secure Boot off and namespaces. The bootable disk is looked at first, then the others in key order.
    /// </summary>
    public static async Task<RestoreBootManager?> ReadAsync(
        IRestorePointReader reader, ChunkCache cache, RestorePointManifest manifest, MachineVmSpec? machine, IOperationLog log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(log);
        var (firmware, secureBoot) = machine is not null ? (machine.Firmware, machine.SecureBoot) : (manifest.Vm.Firmware, manifest.Vm.SecureBoot);
        if (manifest.Kubernetes is not null || !secureBoot || firmware is not ("efi" or "uefi"))
        {
            return null;
        }

        var disks = manifest.Disks.OrderBy(d => d.Bootable ? 0 : 1).ThenBy(d => d.Key, StringComparer.Ordinal).ToList();
        foreach (var disk in disks)
        {
            try
            {
                var index = await reader.ReadDiskIndexAsync(disk.Key, cancellationToken).ConfigureAwait(false);
                var found = await Task.Run(() =>
                {
                    using var stream = new RestorePointDiskStream(index, reader.Chunks, cache);
                    return EfiBootManager.Read(stream);
                }, cancellationToken).ConfigureAwait(false);
                if (found is not { } file)
                {
                    continue;
                }

                var signature = BootManagerSigner.Read(file.Content);
                log.Info($"The UEFI boot manager of the restore point, {file.Path} on disk {disk.Name}, is " +
                         (signature?.IssuerCommonName is { } issuer ? $"signed by {issuer}." : "not signed (or its signature is unreadable)."));
                return new RestoreBootManager(disk.Name, file.Path, signature);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                log.Info($"The EFI system partition on disk {disk.Name} of the restore point could not be read ({ex.Message}): Secure Boot stays as backed up.");
                return new RestoreBootManager(disk.Name, null, null, ex.Message);
            }
        }

        log.Info($"The restore point's disks hold no UEFI boot manager ({string.Join(" or ", EfiBootManager.Paths)} on an EFI system partition): " +
                 "Secure Boot stays as backed up.");
        return new RestoreBootManager(null, null, null);
    }
}
