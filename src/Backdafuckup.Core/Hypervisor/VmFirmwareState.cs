using System.Text;

namespace Backdafuckup.Core.Hypervisor;

/// <summary>What the bytes of a <see cref="VmFirmwareState"/> are: which platform file or store.</summary>
public static class VmFirmwareKinds
{
    /// <summary>A vSphere VM's <c>.nvram</c> file (UEFI variables), as the datastore serves it: ciphertext for an encrypted VM home.</summary>
    public const string VmwareNvram = "vmware-nvram";

    /// <summary>An XCP-ng VM's UEFI variables (<c>VM.NVRAM</c>).</summary>
    public const string XenNvram = "xen-nvram";

    /// <summary>A Hyper-V VM's guest state file (<c>.vmgs</c>): its UEFI variables and its vTPM.</summary>
    public const string HyperVVmgs = "hyperv-vmgs";
}

/// <summary>
/// A VM's firmware state at backup time (spec 2026-12-14-1553, A): its UEFI variables (the Secure Boot keys PK, KEK, db,
/// dbx and the boot entries) and, where the platform keeps it there, its vTPM. It is an optional member of the VM
/// metadata a provider stores (<see cref="VmMetadataBlob"/>), so copy jobs, tape, object storage and repository
/// encryption carry it unchanged; older restore points have none. A restore writes it back before the VM's first start,
/// so the copy boots the way the original did. <see cref="Summary"/> is what the restore point's description keeps.
/// </summary>
public sealed record VmFirmwareState
{
    /// <summary>One of <see cref="VmFirmwareKinds"/>.</summary>
    public required string Kind { get; init; }

    /// <summary>The file or store as the platform handed it out (base64 in JSON); ciphertext when <see cref="Encrypted"/>.</summary>
    public required byte[] Content { get; init; }

    /// <summary>
    /// The name of the file <see cref="Content"/> was read from, where other files find it by that name (Hyper-V: the
    /// recovery checkpoint's <c>&lt;checkpoint id&gt;.vmgs</c>, which its <c>.vmcx</c> names); null otherwise.
    /// </summary>
    public string? ContentName { get; init; }

    /// <summary>
    /// Further files that belong with <see cref="Content"/>, by file name (base64 in JSON); null when there are none.
    /// Hyper-V: the recovery checkpoint's configuration (<c>.vmcx</c>) and runtime state (<c>.vmrs</c>), which a restore
    /// imports to bring a vTPM back with its contents.
    /// </summary>
    public IReadOnlyDictionary<string, byte[]>? Files { get; init; }

    /// <summary>The platform encrypted <see cref="Content"/> (vSphere: an encrypted VM home); only the original key opens it.</summary>
    public bool Encrypted { get; init; }

    /// <summary>The key provider the VM's encryption uses (vSphere: <c>config.keyId.providerId.id</c>); null without encryption.</summary>
    public string? KeyProviderId { get; init; }

    /// <summary>The key's id at <see cref="KeyProviderId"/> (vSphere: <c>config.keyId.keyId</c>); null without encryption.</summary>
    public string? KeyId { get; init; }

    /// <summary>
    /// vSphere, encrypted VM home: the <c>.vmx</c> lines that carry the wrapped key and the vTPM's identity
    /// (<c>encryption.keySafe</c>, <c>encryption.data</c>, <c>vtpm.present</c>, <c>vtpm.ekCSR</c>, <c>vtpm.ekCRT</c>, those
    /// the file has), in the file's order: each key as the file spells it and its value as it stands between the quotes,
    /// so a restore writes them back unchanged. Null otherwise.
    /// </summary>
    public IReadOnlyList<KeyValuePair<string, string>>? VmxLines { get; init; }

    /// <summary>The VM had a virtual TPM.</summary>
    public bool HasVtpm { get; init; }

    /// <summary>The short form without the content, for the restore point's description (<see cref="VmDescriptor.FirmwareState"/>).</summary>
    public VmFirmwareSummary Summary() => new(Kind, Content.LongLength, Encrypted, HasVtpm, KeyProviderId);

    /// <summary>Kind, size, flags and file names only: neither the content, the key id nor the <c>.vmx</c> lines end up in a log.</summary>
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append($"Kind = {Kind}, SizeBytes = {Content.LongLength}, Encrypted = {Encrypted}, HasVtpm = {HasVtpm}, KeyProviderId = {KeyProviderId}");
        if (ContentName is not null)
        {
            builder.Append($", ContentName = {ContentName}");
        }

        if (Files is { Count: > 0 })
        {
            builder.Append($", Files = [{string.Join(", ", Files.Select(f => $"{f.Key} ({f.Value.LongLength} bytes)"))}]");
        }

        return true;
    }
}

/// <summary>What a restore point holds of a VM's firmware state, without the content (<see cref="VmFirmwareState.Summary"/>).</summary>
/// <param name="Kind">One of <see cref="VmFirmwareKinds"/>.</param>
/// <param name="SizeBytes">The size of the saved file or store.</param>
/// <param name="Encrypted">The platform encrypted it (vSphere: an encrypted VM home).</param>
/// <param name="HasVtpm">The VM had a virtual TPM.</param>
/// <param name="KeyProviderId">The key provider of the VM's encryption; null without encryption.</param>
public sealed record VmFirmwareSummary(string Kind, long SizeBytes, bool Encrypted, bool HasVtpm, string? KeyProviderId);
