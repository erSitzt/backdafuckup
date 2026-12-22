using System;
using System.Collections.Generic;

namespace Backdafuckup.Agent.Protocol;

/// <summary>How a check of an authoritative restore ended.</summary>
public static class AdCheckStates
{
    public const string Ok = "ok";

    /// <summary>Nothing in the way, but the user should know it.</summary>
    public const string Note = "note";

    /// <summary>The restore is not done; there is no override.</summary>
    public const string Refused = "refused";
}

/// <summary>One condition of an authoritative restore, in words for the user.</summary>
public sealed class AdAuthoritativeCheck
{
    /// <summary>Stable name, e.g. <c>partners</c>, <c>age</c>, <c>replication</c>.</summary>
    public string Id { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    /// <summary><see cref="AdCheckStates"/>.</summary>
    public string State { get; set; } = AdCheckStates.Ok;

    /// <summary>What was found, naming DCs, partitions and times.</summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>What the user can do about it.</summary>
    public string? Hint { get; set; }
}

/// <summary>An object chosen for an authoritative restore; a container stands for everything below it in the backup.</summary>
public sealed class AdAuthoritativeObject
{
    public Guid Guid { get; set; }

    public string Dn { get; set; } = string.Empty;

    public string ObjectClass { get; set; } = string.Empty;

    /// <summary>The container with everything below it.</summary>
    public bool Tree { get; set; }

    /// <summary>Objects that become authoritative (1 without <see cref="Tree"/>).</summary>
    public int Count { get; set; }

    /// <summary>After the run: found authoritative on this DC and on another one.</summary>
    public bool Restored { get; set; }

    public bool Replicated { get; set; }
}

/// <summary>What an authoritative restore would do (check) or did (run).</summary>
public sealed class AdAuthoritativeReport
{
    public List<AdAuthoritativeCheck> Checks { get; set; } = new List<AdAuthoritativeCheck>();

    public List<AdAuthoritativeObject> Objects { get; set; } = new List<AdAuthoritativeObject>();

    /// <summary>The DC whose AD DS stops.</summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>The domain has no other writable domain controller.</summary>
    public bool OnlyDc { get; set; }

    /// <summary>The other writable DCs of the domain that answer.</summary>
    public List<string> Partners { get; set; } = new List<string>();

    /// <summary>FSMO roles this DC holds (they pause while AD DS is down).</summary>
    public List<string> Roles { get; set; } = new List<string>();

    public int Users { get; set; }

    public int Groups { get; set; }

    public int Computers { get; set; }

    public int Others { get; set; }

    /// <summary>Users whose password now is another one than in the backup (or who are gone).</summary>
    public int PasswordsBack { get; set; }

    /// <summary>Computers that changed their password since: they lose their trust with the domain.</summary>
    public int ComputersBroken { get; set; }

    public List<string> ComputersBrokenNames { get; set; } = new List<string>();

    /// <summary>Objects in the chosen containers that the backup does not have there: they stay.</summary>
    public int Newer { get; set; }

    public List<string> NewerNames { get; set; } = new List<string>();

    /// <summary>Group memberships of the backup that are missing now ("user → group"); the run adds them.</summary>
    public int Memberships { get; set; }

    public List<string> MembershipNames { get; set; } = new List<string>();

    /// <summary>Run: how long AD DS did not run.</summary>
    public double? OutageSeconds { get; set; }

    /// <summary>Run: the backup's database was put in place and the objects became authoritative.</summary>
    public bool Restored { get; set; }

    public List<string> Warnings { get; set; } = new List<string>();
}
