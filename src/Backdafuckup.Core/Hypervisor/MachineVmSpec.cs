namespace Backdafuckup.Core.Hypervisor;

/// <summary>
/// The VM a physical computer is restored as (P2V): built from the computer's own facts at the backup (its
/// <c>machine-v1</c> descriptor) and the restore's choices, so a hypervisor creates the VM without a configuration of its
/// own kind. The disks keep their restore point keys; the NICs are keyed "0", "1", … in the descriptor's order (the keys
/// of <see cref="VmRestorePlan.NetworkMap"/>).
/// </summary>
public sealed record MachineVmSpec
{
    /// <summary>"efi" or "bios".</summary>
    public required string Firmware { get; init; }

    public bool SecureBoot { get; init; }

    public required int Cpus { get; init; }

    public required long MemoryBytes { get; init; }

    public required MachineVmOs Os { get; init; }

    /// <summary>The disks in the computer's order; the first one marked <see cref="MachineVmDisk.Boot"/> boots.</summary>
    public required IReadOnlyList<MachineVmDisk> Disks { get; init; }

    public IReadOnlyList<MachineVmNic> Nics { get; init; } = [];

    /// <summary>One of <see cref="MachineDiskControllers"/>; "auto" lets the hypervisor pick what Windows finds at boot.</summary>
    public string Controller { get; init; } = MachineDiskControllers.Auto;

    /// <summary>One of <see cref="MachineNicModels"/>.</summary>
    public string NicModel { get; init; } = MachineNicModels.Auto;
}

/// <param name="Family">"windows" (Linux and macOS follow).</param>
/// <param name="Version">"10.0.26100" for Windows: major.minor.build.</param>
/// <param name="ProductType">Windows: 1 workstation, 2 domain controller, 3 server.</param>
/// <param name="Architecture">"x64", "x86" or "arm64".</param>
public sealed record MachineVmOs(string Family, string? Name, string? Version, int ProductType, string? Architecture)
{
    public bool IsWindows => string.Equals(Family, "windows", StringComparison.OrdinalIgnoreCase);

    public bool IsServer => ProductType is 2 or 3;

    /// <summary>The Windows build number (26100), 0 when not known.</summary>
    public int Build => Version?.Split('.') is [_, _, var build, ..] && int.TryParse(build, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : 0;
}

/// <param name="Key">The disk's key in the restore point.</param>
/// <param name="SourceDiskId">The disk's id at the backup (the computer's disk key).</param>
public sealed record MachineVmDisk(string Key, string SourceDiskId, string Name, long CapacityBytes, bool Boot);

/// <param name="Key">"0", "1", … in the computer's order.</param>
public sealed record MachineVmNic(string Key, string Name, string? Mac);

public static class MachineDiskControllers
{
    public const string Auto = "auto";
    public const string LsiSas = "lsisas";
    public const string Sata = "sata";
    public const string Ide = "ide";
    public const string Pvscsi = "pvscsi";

    public static readonly IReadOnlyList<string> All = [Auto, LsiSas, Sata, Ide, Pvscsi];
}

public static class MachineNicModels
{
    public const string Auto = "auto";
    public const string E1000e = "e1000e";
    public const string E1000 = "e1000";
    public const string Vmxnet3 = "vmxnet3";

    public static readonly IReadOnlyList<string> All = [Auto, E1000e, E1000, Vmxnet3];
}
