using Backdafuckup.Core.HyperV;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;

namespace Backdafuckup.HyperV;

/// <summary>
/// A restore of a VM with a vTPM (spec 2026-12-14-1553, D, spike H6): the TPM's contents need the VM's own configuration,
/// so the recovery checkpoint's files from the backup are imported with a new id instead of defining a new VM. That works
/// on hosts that hold the original's key protector guardian; elsewhere the restore falls back to a new VM with the backed-up
/// UEFI variables and a new, empty vTPM.
/// </summary>
internal sealed partial class HyperVRestoreSession
{
    /// <summary>
    /// Imports the VM from <paramref name="state"/>'s files into <paramref name="folder"/>, set up as
    /// <paramref name="definition"/> says. Null and why, when it did not: the host cannot unwrap the key protector, or the
    /// import failed (a VM it left is removed first, so that the fallback's new VM is the only one).
    /// </summary>
    private async Task<((string Id, IReadOnlyList<string> Warnings)? Imported, string? Lost)> ImportAsync(
        HyperVHostAgent target, HyperVVmDefinition definition, string folder, VmFirmwareState state, CancellationToken cancellationToken)
    {
        var host = target.Host.ComputerName;
        try
        {
            var result = await HyperVGuestStateTransfer.ImportAsync(_owner, target, state, definition, cancellationToken).ConfigureAwait(false);
            if (result.Refused is { } refused)
            {
                foreach (var warning in result.Warnings ?? [])
                {
                    _log.Warning($"The host agent on {host} about {_plan.VmName}: {warning}");
                }

                return (null, $"the original's key protector does not unwrap on {host}, which does not hold its guardian (Hyper-V refused a test start of a copy without disks: {refused})");
            }

            if (result.TestStartFailed is { } failed)
            {
                _log.Warning($"The test start of a copy of {_plan.VmName} without disks on {host} failed for another reason than its key protector ({failed}): " +
                             "the VM is imported with its vTPM anyway, but whether the original's key protector unwraps on this host is not checked.");
            }

            return ((result.VmId ?? throw new InvalidDataException($"The host agent on {host} imported no VM {_plan.VmName}."), result.Warnings ?? []), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The host may have imported the VM before the failure (its answer lost on the way): it goes before a new one is
            // defined; if it cannot, the restore stops and removes it with the disks.
            if (await LeftoverVmAsync(target, folder).ConfigureAwait(false) is { } leftover
                && !await TryAsync(() => _owner.RunAsync(target, new HyperVCommand { Op = HyperVOps.SetState, VmId = leftover, State = HyperVStates.Remove }, CancellationToken.None),
                    $"removing the half-imported VM {_plan.VmName}").ConfigureAwait(false))
            {
                _vmId = leftover;
                throw;
            }

            return (null, $"importing the backed-up configuration on {host} failed ({ex.Message})");
        }
    }
}
