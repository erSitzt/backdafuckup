using System.Text.Json.Nodes;
using Backdafuckup.Xen.Xapi;

namespace Backdafuckup.Xen;

/// <summary>A VM that import_metadata just created from a restore point's metadata, before it first starts.</summary>
internal static class XenImportedVm
{
    /// <summary>
    /// Removes a disk's VBD from such a VM. The import gives the VBDs "currently attached" as the metadata had them (true when
    /// the VM ran at the backup), although the new VM is halted, and XAPI refuses to destroy an attached VBD. VM.power_state_reset
    /// sets the VM's devices detached first: in the pool database only, since nothing of the VM runs.
    /// </summary>
    internal static async Task DestroyVbdAsync(XapiSession xapi, string vmRef, string vbdRef, CancellationToken cancellationToken)
    {
        var vbd = await xapi.GetRecordAsync("VBD", vbdRef, cancellationToken).ConfigureAwait(false);
        if (vbd.Bool("currently_attached") || vbd.Bool("reserved"))
        {
            var vm = await xapi.GetRecordAsync("VM", vmRef, cancellationToken).ConfigureAwait(false);
            if (vm.Str("power_state") != "Halted")
            {
                throw new InvalidOperationException(
                    $"VM {vm.Str("name_label")} ({vm.Str("uuid")}) is {vm.Str("power_state")}, not halted: its disk at device {vbd.Str("userdevice")} cannot be detached.");
            }

            await xapi.CallAsync("VM.power_state_reset", cancellationToken, vmRef).ConfigureAwait(false);
        }

        await xapi.CallAsync("VBD.destroy", cancellationToken, vbdRef).ConfigureAwait(false);
    }

    /// <summary>The VBD through which the VM has the VDI, or null.</summary>
    internal static async Task<string?> VbdOfAsync(XapiSession xapi, JsonObject vm, string vdiRef, CancellationToken cancellationToken)
    {
        foreach (var vbdRef in vm.Set("VBDs"))
        {
            if ((await xapi.GetRecordAsync("VBD", vbdRef, cancellationToken).ConfigureAwait(false)).Str("VDI") == vdiRef)
            {
                return vbdRef;
            }
        }

        return null;
    }
}
