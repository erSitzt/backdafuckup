using Backdafuckup.Core.Operations;

namespace Backdafuckup.Core.Hypervisor;

/// <summary>
/// The start of a restored VM: it comes after the restore is final (the VM and its disks are complete and stay), so a start
/// that fails (too little memory on the host, a device it cannot attach) is a warning, not a failed restore.
/// </summary>
public static class RestorePowerOn
{
    /// <param name="start">Starts (or resumes) the VM.</param>
    /// <param name="vmName">The restored VM.</param>
    /// <param name="where">Where it was to start, e.g. "Hyper-V host HV01" or "vCenter vc01.example.com".</param>
    /// <returns>Whether it started.</returns>
    public static async Task<bool> StartAsync(Func<Task> start, string vmName, string where, IOperationLog log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(log);
        try
        {
            await start().ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            log.Warning($"The restored VM {vmName} is complete, but it did not start on {where}: {ex.Message.Trim().TrimEnd('.')}. " +
                        "Start it yourself once the cause is fixed; nothing else of the restore is missing.");
            return false;
        }
    }
}
