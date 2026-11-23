namespace Backdafuckup.Server.Data;

/// <summary>
/// A named set of VMs, computers and SQL instances (spec 2026-11-23-1344): members chosen by hand and rules that match the
/// inventory. A scoped role assignment holds on the objects of a group.
/// </summary>
public sealed class ObjectGroupEntity
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public required string Name { get; set; }

    public string? Description { get; set; }

    public DateTimeOffset CreatedUtc { get; set; }

    public DateTimeOffset UpdatedUtc { get; set; }

    public List<ObjectGroupMemberEntity> Members { get; set; } = [];

    public List<ObjectGroupRuleEntity> Rules { get; set; } = [];
}

/// <summary>A VM or computer of a group, or one SQL instance on it (<see cref="Instance"/>).</summary>
public sealed class ObjectGroupMemberEntity
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid GroupId { get; set; }

    /// <summary>The VM's or computer's native id (XCP-ng VM UUID, vSphere instance UUID, <c>computer-…</c>).</summary>
    public required string NativeId { get; set; }

    /// <summary>A SQL instance on it (<c>MSSQLSERVER</c>, <c>SQLEXPRESS</c>); null for the whole VM or computer.</summary>
    public string? Instance { get; set; }

    /// <summary>Its name when it was added (for the list; the inventory has the current one).</summary>
    public string? Name { get; set; }
}

/// <summary>A rule of a group: every VM or computer it matches is in the group (<see cref="ObjectGroupRuleKinds"/>).</summary>
public sealed class ObjectGroupRuleEntity
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid GroupId { get; set; }

    public required string Kind { get; set; }

    public required string Value { get; set; }
}

/// <summary>A role a user has on the objects of a group only, besides their global role.</summary>
public sealed class ScopedRoleAssignmentEntity
{
    public Guid Id { get; set; } = Guid.CreateVersion7();

    public Guid UserId { get; set; }

    public required string Role { get; set; }

    public Guid GroupId { get; set; }

    /// <summary>Who gave it: an administrator, or a claim value of the identity provider (Backdafuckup.Contracts.ScopedRoleSources).</summary>
    public string Source { get; set; } = Contracts.ScopedRoleSources.Manual;

    public DateTimeOffset CreatedUtc { get; set; }
}
