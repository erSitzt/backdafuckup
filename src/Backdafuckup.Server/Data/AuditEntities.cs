namespace Backdafuckup.Server.Data;

/// <summary>
/// One entry of the audit log: who did what to which object, with what result. Never changed or deleted by an endpoint;
/// only the retention prunes it. <see cref="Detail"/> holds what a handler adds about the change, never a secret.
/// </summary>
public sealed class AuditEventEntity
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public DateTimeOffset TimeUtc { get; set; }

    public Guid? UserId { get; set; }

    /// <summary>Kept after the user is deleted.</summary>
    public required string UserName { get; set; }

    public string? Role { get; set; }

    /// <summary>console, token (with its prefix: <c>token bdfu_ab12cd34</c>), system or cli.</summary>
    public required string Via { get; set; }

    /// <summary>A dotted code, e.g. <c>auth.sign-in</c>, <c>jobs.run</c>, <c>restores.create</c>.</summary>
    public required string Action { get; set; }

    /// <summary>The method and route of the request (<c>POST /api/jobs/{id:guid}/run</c>), if it was one.</summary>
    public string? Route { get; set; }

    public string? TargetType { get; set; }

    public string? TargetId { get; set; }

    public string? TargetName { get; set; }

    /// <summary>succeeded, failed or denied.</summary>
    public required string Result { get; set; }

    public int? StatusCode { get; set; }

    /// <summary>JSON: what changed (what a handler adds; never a secret).</summary>
    public string? Detail { get; set; }

    public string? RemoteAddress { get; set; }

    /// <summary>The session the action started, if any.</summary>
    public Guid? SessionId { get; set; }
}
