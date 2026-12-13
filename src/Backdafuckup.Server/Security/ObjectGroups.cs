using System.Globalization;
using System.Text.RegularExpressions;
using Backdafuckup.Contracts;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Security;

/// <summary>A VM or computer as object groups see it: what rules compare.</summary>
/// <param name="Kind">vm or computer.</param>
/// <param name="FolderPath">A vSphere VM's folder path (Datacenter/vm/dev).</param>
/// <param name="Tags">An XCP-ng VM's tags.</param>
public sealed record GroupObject(string Kind, string NativeId, string Name, Guid? ConnectionId, string? ConnectionName, string? FolderPath, IReadOnlyList<string> Tags);

/// <summary>
/// The objects of object groups (spec 2026-11-23-1344, F1): the members chosen by hand, and every VM or computer a rule
/// matches. The VMs come from the stored inventory of the XCP-ng and vSphere connections (what the Infrastructure page
/// shows), the computers from the catalog; read at most every two minutes. A preview, and a check that does not find the
/// VM, rescan the connections first (at most every two minutes), so that a VM tagged a moment ago counts.
/// </summary>
public sealed class ObjectGroupResolver(ConnectionManager connections, IDbContextFactory<AppDbContext> dbFactory, TimeProvider time, ILogger<ObjectGroupResolver> logger)
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(2);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (DateTimeOffset At, IReadOnlyList<GroupObject> Objects, IReadOnlyList<string> Warnings)? _cache;
    private DateTimeOffset _rescanned = DateTimeOffset.MinValue;

    /// <summary>Every VM and computer there is (cached), and what could not be read. With <paramref name="rescan"/> the connections are rescanned first.</summary>
    public async Task<(IReadOnlyList<GroupObject> Objects, IReadOnlyList<string> Warnings)> ObjectsAsync(bool rescan, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var warnings = new List<string>();
            if (rescan && time.GetUtcNow() - _rescanned >= CacheFor)
            {
                await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
                var sources = await db.Connections.AsNoTracking().Where(c => c.Kind == HypervisorKind.XenServer || c.Kind == HypervisorKind.VSphere || c.Kind == HypervisorKind.HyperV)
                    .Select(c => new { c.Id, c.DisplayName }).ToListAsync(cancellationToken).ConfigureAwait(false);
                foreach (var source in sources)
                {
                    if (await Api.InfrastructureEndpoints.TryRefreshInventoryAsync(source.Id, db, connections, time, cancellationToken).ConfigureAwait(false) is { } error)
                    {
                        warnings.Add($"{source.DisplayName} could not be rescanned ({error}); its VMs are as of its last scan.");
                        logger.LogWarning("Object groups: {Connection} not rescanned: {Error}", source.DisplayName, error);
                    }
                }

                _rescanned = time.GetUtcNow();
                _cache = null;
            }

            if (_cache is { } cached && time.GetUtcNow() - cached.At < CacheFor)
            {
                return (cached.Objects, [.. cached.Warnings, .. warnings]);
            }

            var objects = new List<GroupObject>();
            await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
            {
                var sources = await db.Connections.AsNoTracking().Where(c => c.Kind == HypervisorKind.XenServer || c.Kind == HypervisorKind.VSphere || c.Kind == HypervisorKind.HyperV || c.Kind == HypervisorKind.Computers)
                    .ToDictionaryAsync(c => c.Id, c => (c.Kind, c.DisplayName), cancellationToken).ConfigureAwait(false);
                var computers = sources.Where(c => c.Value.Kind == HypervisorKind.Computers).Select(c => (Guid?)c.Key).FirstOrDefault();
                objects.AddRange((await db.Computers.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false))
                    .Select(c => new GroupObject("computer", c.NativeId, c.Name, computers, "Computers", null, [])));

                var hypervisors = sources.Where(c => c.Value.Kind != HypervisorKind.Computers).Select(c => c.Key).ToList();
                var items = await db.Inventory.AsNoTracking().Where(i => hypervisors.Contains(i.ConnectionId) && (i.Kind == InventoryKind.Vm || i.Kind == InventoryKind.Folder))
                    .ToListAsync(cancellationToken).ConfigureAwait(false);
                var folders = items.Where(i => i.Kind == InventoryKind.Folder)
                    .GroupBy(i => (i.ConnectionId, i.NativeId)).ToDictionary(g => g.Key, g => g.First().Properties.GetValueOrDefault("path") ?? g.First().Name);
                foreach (var vm in items.Where(i => i.Kind == InventoryKind.Vm))
                {
                    var folder = vm.Properties.GetValueOrDefault("folder") is { } moref ? folders.GetValueOrDefault((vm.ConnectionId, moref)) : null;
                    var tags = vm.Properties.GetValueOrDefault("tags") is { Length: > 0 } list ? list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
                    objects.Add(new GroupObject("vm", vm.NativeId, vm.Name, vm.ConnectionId, sources[vm.ConnectionId].DisplayName, folder, tags));
                }
            }

            _cache = (time.GetUtcNow(), objects, []);
            return (objects, warnings);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>What a group holds: each object with why (a member, or the rule that matches it).</summary>
    public async Task<ObjectGroupPreviewDto> ResolveAsync(IReadOnlyList<ObjectGroupMemberDto> members, IReadOnlyList<ObjectGroupRuleDto> rules, bool refresh, CancellationToken cancellationToken)
    {
        var (objects, warnings) = await ObjectsAsync(rescan: refresh, cancellationToken).ConfigureAwait(false);
        var found = new List<GroupObjectDto>();
        var byId = objects.GroupBy(o => o.NativeId, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var member in members)
        {
            var obj = byId.GetValueOrDefault(member.NativeId);
            found.Add(new GroupObjectDto(obj?.Kind ?? "vm", member.NativeId, obj?.Name ?? member.Name ?? member.NativeId, obj?.ConnectionName,
                obj is null ? "chosen by hand (not in the inventory now)" : "chosen by hand", member.Instance));
        }

        var chosen = members.Where(m => m.Instance is null).Select(m => m.NativeId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var obj in objects.Where(o => !chosen.Contains(o.NativeId)))
        {
            if (rules.Select(r => Why(r, obj)).FirstOrDefault(w => w is not null) is { } why)
            {
                found.Add(new GroupObjectDto(obj.Kind, obj.NativeId, obj.Name, obj.ConnectionName, why));
            }
        }

        return new ObjectGroupPreviewDto([.. found.OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase)], warnings);
    }

    /// <summary>
    /// Whether the VM or computer (and, if given, its SQL instance) is in the group: a member for all of it or for that
    /// instance, or matched by a rule. Without an instance, a member for one of its instances counts too (to list them).
    /// </summary>
    public async Task<bool> ContainsAsync(Guid groupId, string nativeId, string? instance, CancellationToken cancellationToken)
    {
        ObjectGroupEntity? group;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            group = await db.ObjectGroups.AsNoTracking().Include(g => g.Members).Include(g => g.Rules).FirstOrDefaultAsync(g => g.Id == groupId, cancellationToken).ConfigureAwait(false);
        }

        if (group is null)
        {
            return false;
        }

        if (group.Members.Any(m => string.Equals(m.NativeId, nativeId, StringComparison.OrdinalIgnoreCase)
                                   && (m.Instance is null || instance is null || string.Equals(m.Instance, instance, StringComparison.OrdinalIgnoreCase))))
        {
            return true;
        }

        if (group.Rules.Count == 0)
        {
            return false;
        }

        var (objects, _) = await ObjectsAsync(rescan: false, cancellationToken).ConfigureAwait(false);
        var obj = objects.FirstOrDefault(o => string.Equals(o.NativeId, nativeId, StringComparison.OrdinalIgnoreCase));
        if (obj is null)
        {
            // Not in the inventory yet (a new VM): rescan once, at most every two minutes.
            (objects, _) = await ObjectsAsync(rescan: true, cancellationToken).ConfigureAwait(false);
            obj = objects.FirstOrDefault(o => string.Equals(o.NativeId, nativeId, StringComparison.OrdinalIgnoreCase));
        }

        return obj is not null && group.Rules.Any(r => Why(new ObjectGroupRuleDto(r.Kind, r.Value), obj) is not null);
    }

    /// <summary>Why the rule matches the object ("name matches dev-sql-*"), or null.</summary>
    public static string? Why(ObjectGroupRuleDto rule, GroupObject obj)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(obj);
        var value = rule.Value?.Trim() ?? string.Empty;
        return rule.Kind switch
        {
            ObjectGroupRuleKinds.Name when value.Length > 0 && Glob(value).IsMatch(obj.Name) => $"name matches {value}",
            ObjectGroupRuleKinds.XenTag when obj.Tags.Contains(value, StringComparer.OrdinalIgnoreCase) => $"XCP-ng tag {value}",
            ObjectGroupRuleKinds.VSphereFolder when obj.FolderPath is { } path && InFolder(path, value) => $"vSphere folder {value.Trim('/')}",
            ObjectGroupRuleKinds.Connection when obj.ConnectionId?.ToString() == value && obj.Kind == "vm" => $"a VM of {obj.ConnectionName}",
            ObjectGroupRuleKinds.Computers when obj.Kind == "computer" => "a computer",
            _ => null,
        };
    }

    /// <summary>What is wrong with a rule, or null.</summary>
    public static string? Problem(ObjectGroupRuleDto rule) => rule.Kind switch
    {
        ObjectGroupRuleKinds.Computers => null,
        ObjectGroupRuleKinds.Connection when !Guid.TryParse(rule.Value, out _) => "A connection rule names a connection by its id.",
        _ when !ObjectGroupRuleKinds.All.Contains(rule.Kind) => $"There is no rule kind '{rule.Kind}'; one of {string.Join(", ", ObjectGroupRuleKinds.All)}.",
        _ when string.IsNullOrWhiteSpace(rule.Value) => $"A {rule.Kind} rule needs a value.",
        _ => null,
    };

    private static bool InFolder(string path, string folder)
    {
        var p = path.Trim('/');
        var f = folder.Trim().Trim('/');
        return f.Length > 0 && (string.Equals(p, f, StringComparison.OrdinalIgnoreCase) || p.StartsWith(f + "/", StringComparison.OrdinalIgnoreCase));
    }

    private static Regex Glob(string pattern) => new(
        "^" + Regex.Escape(pattern).Replace("\\*", ".*", StringComparison.Ordinal).Replace("\\?", ".", StringComparison.Ordinal) + "$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"object groups, {(_cache?.Objects.Count ?? 0)} objects cached");
}
