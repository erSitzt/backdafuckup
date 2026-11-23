namespace Backdafuckup.Contracts;

/// <param name="Via">console, token (with its prefix), system or cli.</param>
/// <param name="Action">A dotted code, e.g. auth.sign-in, jobs.run, restores.create.</param>
/// <param name="Result">succeeded, failed or denied.</param>
public sealed record AuditEventDto(
    Guid Id, DateTimeOffset TimeUtc, string UserName, string? Role, string Via, string Action, string? Route, string? TargetType, string? TargetId, string? TargetName,
    string Result, int? StatusCode, string? Detail, string? RemoteAddress, Guid? SessionId);

/// <summary>A page of the audit log, newest first, and how many entries match the filter.</summary>
public sealed record AuditPageDto(int Total, int Offset, IReadOnlyList<AuditEventDto> Entries);
