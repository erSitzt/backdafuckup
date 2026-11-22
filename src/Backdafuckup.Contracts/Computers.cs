namespace Backdafuckup.Contracts;

/// <summary>A computer backed up by its agent (Computers page, job editor).</summary>
/// <param name="NativeId">The object id of jobs and restore points (<c>computer-…</c>).</param>
/// <param name="ProductType">"workstation", "server" or "domain-controller"; null while unknown.</param>
/// <param name="Origin">"discovered" (an agent outside any connected hypervisor) or "manual".</param>
/// <param name="LastBackupUtc">Its newest restore point; null before the first.</param>
public sealed record ComputerDto(
    Guid Id,
    string NativeId,
    string Name,
    string? OsName,
    string? ProductType,
    string? Manufacturer,
    string? Model,
    string Origin,
    Guid? AgentId,
    string? AgentVersion,
    bool Online,
    DateTimeOffset? LastContactUtc,
    bool CanBackUp,
    DateTimeOffset AddedUtc,
    DateTimeOffset? LastBackupUtc);

/// <summary>Adds an agent's machine as a computer by hand (e.g. a VM on a hypervisor that is not connected).</summary>
public sealed record AddComputerDto(Guid AgentId);

/// <summary>The built-in connection computer jobs use.</summary>
public sealed record ComputerConnectionDto(Guid ConnectionId);

/// <summary>How a computer job backs up (whole computers through VSS).</summary>
/// <param name="CopyOnly">VSS copy-only: other backup tools and SQL Server log chains are not disturbed.</param>
/// <param name="LowPriority">Read and hash at background priority on the computer.</param>
/// <param name="MaxMbps">Upload limit per computer in Mbit/s (0: none).</param>
/// <param name="WaitOnlineMinutes">How long a run waits for a computer that is off.</param>
/// <param name="CatchUp">A computer that was off is backed up when it comes online, until the next scheduled run.</param>
/// <param name="Folders">A folder backup: these folders (absolute, e.g. <c>C:\Users</c>) file by file. Null or empty: the whole computer as disk images.</param>
/// <param name="ExcludeMasks">Names or paths left out of a folder backup (wildcards * and ?, e.g. <c>*.tmp</c>, <c>AppData\Local\Temp</c>).</param>
public sealed record ComputerBackupSettingsDto(
    bool ExcludeUsbDisks = true,
    bool CopyOnly = true,
    bool LowPriority = true,
    int MaxMbps = 0,
    int WaitOnlineMinutes = 10,
    bool CatchUp = true,
    IReadOnlyList<string>? Folders = null,
    IReadOnlyList<string>? ExcludeMasks = null);
