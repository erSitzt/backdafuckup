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
