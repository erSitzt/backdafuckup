using System.Globalization;
using System.Security.Cryptography;
using Backdafuckup.Core.HyperV;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;
using Backdafuckup.Core.Proxies;

namespace Backdafuckup.HyperV;

/// <summary>
/// A Hyper-V VM's guest state between its host and a restore point (spec 2026-12-14-1553, D, spike H6): at the backup the
/// recovery checkpoint's <c>.vmcx</c>, <c>.vmgs</c> and <c>.vmrs</c> are read read-only through the host agent; a restore
/// writes them into a staging folder on the target host, from where the agent puts the <c>.vmgs</c> into a new VM or
/// imports the VM. Files travel in pieces (<see cref="HyperVGuestStateFiles.PieceBytes"/>): an agent message is at most
/// 1 MiB, a <c>.vmgs</c> 4 MiB.
/// </summary>
internal static class HyperVGuestStateTransfer
{
    /// <summary>How long an import may take: a test start, the import itself, a cluster role.</summary>
    private static readonly TimeSpan ImportTimeout = TimeSpan.FromMinutes(10);

    /// <summary>The firmware state of the VM from the files of its recovery checkpoint <paramref name="snapshotId"/>.</summary>
    public static async Task<VmFirmwareState> CaptureAsync(HyperVHypervisorSession owner, HyperVHostAgent agent, string snapshotId, CancellationToken cancellationToken)
    {
        var host = agent.Host.ComputerName;
        var state = (await owner.RunAsync(agent, new HyperVCommand { Op = HyperVOps.GuestState, SnapshotId = snapshotId }, cancellationToken).ConfigureAwait(false)).GuestState
                    ?? throw new InvalidDataException($"The host agent on {host} named no guest state files for the checkpoint {snapshotId}.");
        byte[]? guestState = null;
        var others = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in state.Files ?? throw new InvalidDataException($"The host agent on {host} named the guest state files of {snapshotId} without their sizes."))
        {
            var content = await ReadAsync(owner, agent, file, cancellationToken).ConfigureAwait(false);
            if (string.Equals(file.Path, state.GuestState, StringComparison.OrdinalIgnoreCase))
            {
                guestState = content;
            }
            else
            {
                others[HyperVGuestStateFiles.Leaf(file.Path)] = content;
            }
        }

        return new VmFirmwareState
        {
            Kind = VmFirmwareKinds.HyperVVmgs,
            Content = guestState ?? throw new InvalidDataException($"The host agent on {host} did not hand out the guest state file {state.GuestState}."),
            ContentName = HyperVGuestStateFiles.Leaf(state.GuestState),
            Files = others,
            HasVtpm = state.Tpm,
        };
    }

    /// <summary>
    /// The guest state of <paramref name="state"/> replaces that of the new VM <paramref name="vmId"/> (off, never started),
    /// staged in <paramref name="parent"/>; with <paramref name="newKeyProtector"/> the VM gets a new local key protector
    /// and a vTPM around it. Answers what the agent warned about (a staging folder it could not remove).
    /// </summary>
    public static async Task<IReadOnlyList<string>> RestoreAsync(
        HyperVHypervisorSession owner, HyperVHostAgent agent, string vmId, string parent, VmFirmwareState state, bool newKeyProtector, CancellationToken cancellationToken)
    {
        var name = GuestStateName(state);
        var (folder, paths) = await StageAsync(owner, agent, parent, new Dictionary<string, byte[]> { [name] = state.Content }, cancellationToken).ConfigureAwait(false);
        try
        {
            return (await owner.RunAsync(agent, new HyperVCommand { Op = HyperVOps.RestoreGuestState, VmId = vmId, Path = paths[name], NewKeyProtector = newKeyProtector }, cancellationToken)
                .ConfigureAwait(false)).Warnings ?? [];
        }
        catch
        {
            // The agent removes the staging folder itself; one that lost its answer may not have.
            await DropQuietlyAsync(owner, agent, folder).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Imports the VM from the checkpoint's files in <paramref name="state"/>, staged in <paramref name="definition"/>'s
    /// folder: the answer has the VM's id, or <see cref="HyperVResult.Refused"/> when the host cannot unwrap its key protector.
    /// </summary>
    public static async Task<HyperVResult> ImportAsync(
        HyperVHypervisorSession owner, HyperVHostAgent agent, VmFirmwareState state, HyperVVmDefinition definition, CancellationToken cancellationToken)
    {
        var files = new Dictionary<string, byte[]>(ImportFiles(state) ?? throw new InvalidOperationException("The restore point holds no configuration of the VM to import."),
            StringComparer.OrdinalIgnoreCase);
        var configuration = files.Keys.First(n => n.EndsWith(".vmcx", StringComparison.OrdinalIgnoreCase));
        var (folder, paths) = await StageAsync(owner, agent, definition.Path, files, cancellationToken).ConfigureAwait(false);
        try
        {
            return await owner.RunAsync(agent, new HyperVCommand { Op = HyperVOps.ImportVm, Path = paths[configuration], Define = definition }, cancellationToken, ImportTimeout)
                .ConfigureAwait(false);
        }
        catch
        {
            await DropQuietlyAsync(owner, agent, folder).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// The guest state a restore or instant recovery of <paramref name="config"/> puts into the new VM <paramref name="vmName"/>
    /// on <paramref name="target"/>, or null (logged why): a computer's or generation 1 VM's has none, an older restore
    /// point none was saved in, and an older agent cannot write it.
    /// </summary>
    public static VmFirmwareState? Usable(HyperVVmConfig config, bool fromComputer, HyperVHostAgent target, string vmName, IOperationLog log)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(log);
        if (fromComputer || config.Vm.Generation != 2)
        {
            return null;
        }

        if (config.FirmwareState is not { Kind: VmFirmwareKinds.HyperVVmgs } state)
        {
            log.Info($"The restore point of {config.Vm.Name} holds no UEFI variables (backed up before they were saved, or they could not be read then): " +
                     $"{vmName} gets fresh ones from its Secure Boot template, as before.");
            return null;
        }

        if (!target.Can(ProxyCapabilities.HyperVGuestState))
        {
            log.Warning($"The host agent on {target.Host.ComputerName} cannot write guest state files (it does not offer {ProxyCapabilities.HyperVGuestState}; an older version?): " +
                        $"{vmName} gets fresh UEFI variables{(state.HasVtpm ? " and no vTPM" : string.Empty)}. Update the agent and restore again to bring them back.");
            return null;
        }

        return state;
    }

    /// <summary>
    /// <see cref="RestoreAsync"/> with what it did in the log; a failure is a warning (the VM keeps fresh UEFI variables).
    /// A state with a vTPM gives the VM a new key protector and an empty vTPM, and <paramref name="lostTpm"/> says why its
    /// contents do not come back.
    /// </summary>
    public static async Task RestoreLoggedAsync(
        HyperVHypervisorSession owner, HyperVHostAgent target, string vmId, string vmName, string parent, VmFirmwareState state, string? lostTpm, IOperationLog log,
        CancellationToken cancellationToken)
    {
        var host = target.Host.ComputerName;
        try
        {
            foreach (var warning in await RestoreAsync(owner, target, vmId, parent, state, state.HasVtpm, cancellationToken).ConfigureAwait(false))
            {
                log.Warning($"The host agent on {host} about {vmName}: {warning}");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            log.Warning($"The UEFI variables of {vmName} could not be restored on {host}: {ex.Message} It starts with fresh ones (the Secure Boot keys of its template, " +
                        $"new boot entries){(state.HasVtpm ? " and without a vTPM" : string.Empty)}.");
            return;
        }

        var restored = $"the guest state file of the backup ({Size(state.Content.LongLength)}) replaced the new VM's before its first start";
        if (state.HasVtpm)
        {
            log.Warning($"The vTPM of {vmName} comes back without its contents: {lostTpm ?? "they could not be restored"}. It got a new key protector of {host} and a new, empty vTPM; " +
                        $"its UEFI variables (Secure Boot keys, boot entries) are restored ({restored}). BitLocker in the guest may ask for its recovery key at the first start: have it at hand.");
        }
        else
        {
            log.Info($"UEFI variables of {vmName} (Secure Boot keys, boot entries) restored: {restored}.");
        }
    }

    /// <summary>The checkpoint's files to import (configuration, guest state, runtime state by name); null when the state lacks the configuration.</summary>
    public static IReadOnlyDictionary<string, byte[]>? ImportFiles(VmFirmwareState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.Files is not { } files || state.ContentName is null || !files.Keys.Any(n => n.EndsWith(".vmcx", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var all = new Dictionary<string, byte[]>(files, StringComparer.OrdinalIgnoreCase) { [state.ContentName] = state.Content };
        return all;
    }

    /// <summary>A size for the log ("4 MiB", "47 KiB").</summary>
    public static string Size(long bytes) => bytes >= 1L << 20
        ? (bytes / (double)(1L << 20)).ToString("0.#", CultureInfo.CurrentCulture) + " MiB"
        : (bytes / 1024.0).ToString("0.#", CultureInfo.CurrentCulture) + " KiB";

    private static string GuestStateName(VmFirmwareState state) =>
        state.ContentName is { } name && HyperVGuestStateFiles.IsGuestStateFile(name) && name.IndexOfAny(['\\', '/', ':']) < 0 ? name : "guest-state.vmgs";

    /// <summary>One file of the host, in pieces; its size and SHA-256 must be what the host read before.</summary>
    private static async Task<byte[]> ReadAsync(HyperVHypervisorSession owner, HyperVHostAgent agent, HyperVHostFile file, CancellationToken cancellationToken)
    {
        var host = agent.Host.ComputerName;
        if (file.SizeBytes is < 0 or > HyperVGuestStateFiles.MostBytes)
        {
            throw new InvalidDataException($"{file.Path} on {host} has {file.SizeBytes} bytes; a guest state file of more than {HyperVGuestStateFiles.MostBytes >> 20} MiB is not taken.");
        }

        var content = new byte[file.SizeBytes];
        var offset = 0;
        while (offset < content.Length)
        {
            var length = Math.Min(HyperVGuestStateFiles.PieceBytes, content.Length - offset);
            var piece = (await owner.RunAsync(agent, new HyperVCommand { Op = HyperVOps.ReadFile, Path = file.Path, Offset = offset, Length = length }, cancellationToken)
                .ConfigureAwait(false)).Data ?? [];
            if (piece.Length == 0 || piece.Length > length)
            {
                throw new InvalidDataException($"{file.Path} on {host} gave {piece.Length} bytes at {offset} instead of {length} (it has {file.SizeBytes}).");
            }

            piece.CopyTo(content, offset);
            offset += piece.Length;
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(content));
        if (!string.Equals(hash, file.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"{file.Path} on {host} changed while it was read (SHA-256 {hash} instead of {file.Sha256}).");
        }

        return content;
    }

    /// <summary>Writes the files into a new staging folder below <paramref name="parent"/> on the host; the folder and each file's path by name.</summary>
    private static async Task<(string Folder, IReadOnlyDictionary<string, string> Paths)> StageAsync(
        HyperVHypervisorSession owner, HyperVHostAgent agent, string parent, IReadOnlyDictionary<string, byte[]> files, CancellationToken cancellationToken)
    {
        var folder = HyperVStorage.Join(parent, $"{HyperVGuestStateFiles.StagingPrefix}-{Guid.NewGuid().ToString("N")[..12]}");
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var (name, content) in files)
            {
                if (name.IndexOfAny(['\\', '/', ':']) >= 0 || !HyperVGuestStateFiles.IsGuestStateFile(name))
                {
                    throw new InvalidDataException($"The restore point names a guest state file \"{name}\".");
                }

                var path = HyperVStorage.Join(folder, HyperVGuestStateFiles.ConfigurationFolder, name);
                var offset = 0;
                do
                {
                    var length = Math.Min(HyperVGuestStateFiles.PieceBytes, content.Length - offset);
                    await owner.RunAsync(agent, new HyperVCommand { Op = HyperVOps.WriteFile, Path = path, Offset = offset, Data = content.AsSpan(offset, length).ToArray() }, cancellationToken)
                        .ConfigureAwait(false);
                    offset += length;
                }
                while (offset < content.Length);

                paths[name] = path;
            }
        }
        catch
        {
            await DropQuietlyAsync(owner, agent, folder).ConfigureAwait(false);
            throw;
        }

        return (folder, paths);
    }

    private static async Task DropQuietlyAsync(HyperVHypervisorSession owner, HyperVHostAgent agent, string folder)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            await owner.RunAsync(agent, new HyperVCommand { Op = HyperVOps.DropStaging, Path = folder }, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException or OperationCanceledException or InvalidDataException)
        {
            // A folder left behind holds a copy of the guest state in the restored VM's folder; it does no harm there.
        }
    }
}
