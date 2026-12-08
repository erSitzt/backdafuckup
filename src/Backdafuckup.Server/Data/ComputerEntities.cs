namespace Backdafuckup.Server.Data;

/// <summary>
/// A computer backed up by its agent (spec 2026-11-22-1608-computer-backup): a physical Windows computer, or any agent added
/// by hand. Its <see cref="NativeId"/> is the object id of jobs and restore points, so that a re-installed agent keeps the
/// chain.
/// </summary>
public sealed class ComputerEntity
{
    public const string NativeIdPrefix = "computer-";

    public Guid Id { get; set; } = Guid.CreateVersion7();

    /// <summary><c>computer-{Id:N}</c>.</summary>
    public string NativeId { get; set; } = string.Empty;

    public required string Name { get; set; }

    /// <summary>The agent that backs it up now; null while none is bound (removed, or not enrolled again yet).</summary>
    public Guid? AgentId { get; set; }

    /// <summary>The Windows installation (<c>MachineGuid</c>); binds a re-installed agent to the same computer.</summary>
    public string? MachineGuid { get; set; }

    public string? SmbiosUuid { get; set; }

    public string? BiosSerial { get; set; }

    public string? Manufacturer { get; set; }

    public string? Model { get; set; }

    /// <summary>"workstation", "server" or "domain-controller" (from the OS product type).</summary>
    public string? ProductType { get; set; }

    public string? OsName { get; set; }

    /// <summary>How it was added: "discovered" (an agent outside any connected hypervisor) or "manual".</summary>
    public string Origin { get; set; } = "discovered";

    public DateTimeOffset AddedUtc { get; set; }

    /// <summary>The descriptor of its last backup (JSON of <c>MachineDescriptor</c>), for the console; null before the first.</summary>
    public string? LastDescriptor { get; set; }

    public static string NativeIdOf(Guid id) => NativeIdPrefix + id.ToString("N");
}

/// <summary>How a computer job backs up (owned by <see cref="BackupJob"/>).</summary>
public sealed class ComputerBackupSettings
{
    /// <summary>"EntireComputer" (all fixed disks as images) or "Folders" (<see cref="Folders"/> file by file).</summary>
    public string Mode { get; set; } = "EntireComputer";

    /// <summary>A folder backup's folders (absolute, e.g. <c>C:\Users</c>), one per line.</summary>
    public string? Folders { get; set; }

    /// <summary>Names or paths left out of a folder backup (wildcards), one per line.</summary>
    public string? ExcludeMasks { get; set; }

    /// <summary>
    /// A folder backup's known folders of every user profile (Desktop, Documents, …), one per line; the agent finds them
    /// wherever each profile keeps them (spec 2026-12-08-1222).
    /// </summary>
    public string? KnownFolders { get; set; }

    /// <summary>Names or paths a folder backup reads on every run (wildcards), one per line; null: none.</summary>
    public string? AlwaysReadMasks { get; set; } = string.Join('\n', Contracts.ComputerBackupSettingsDto.DefaultAlwaysReadMasks);

    /// <summary>A folder backup reads every file once in so many days (0: never).</summary>
    public int FullReadDays { get; set; } = 7;

    public bool ExcludeUsbDisks { get; set; } = true;

    /// <summary>VSS copy-only: other backup tools and SQL Server log chains are not disturbed.</summary>
    public bool CopyOnly { get; set; } = true;

    /// <summary>Read and hash at background priority on the computer.</summary>
    public bool LowPriority { get; set; } = true;

    /// <summary>Upload limit per computer in Mbit/s (0: none).</summary>
    public int MaxMbps { get; set; }

    /// <summary>How long a scheduled run waits for a computer that is off before it is left for the catch-up.</summary>
    public int WaitOnlineMinutes { get; set; } = 10;

    /// <summary>A computer that was off at the scheduled time is backed up when it comes online, until the next scheduled run.</summary>
    public bool CatchUp { get; set; } = true;

    /// <summary>
    /// The catch-up also backs up a computer whose backup failed for another reason (a full disk, a lost connection), not only
    /// one that was off; within the same number of tries.
    /// </summary>
    public bool CatchUpAfterFailures { get; set; }
}
