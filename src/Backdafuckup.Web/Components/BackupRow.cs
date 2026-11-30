using Backdafuckup.Contracts;

namespace Backdafuckup.Web.Components;

/// <summary>A row of <c>Backups &amp; Restore</c>: a VM in a job (by job, <paramref name="Job"/> set), or the VM with all its jobs (by VM).</summary>
/// <param name="Key">Unique on the page: the group and the VM.</param>
/// <param name="Kind">What it is (<see cref="RestorePointObjectKinds"/>), also without a restore point (from its job's connection).</param>
public sealed record BackupRow(string Key, BackupVmDto Vm, BackupVmJobDto? Job, string? Kind = null)
{
    public BackupVmPointDto? Latest => Job is null ? Vm.Latest : Job.Latest;

    /// <summary>What the row is (<see cref="RestorePointObjectKinds"/>): from its job's connection, else from its newest restore point.</summary>
    public string? ObjectKind => Kind ?? (Vm.Latest ?? Latest)?.ObjectKind;

    /// <summary>A namespace of a Kubernetes cluster rather than a VM.</summary>
    public bool IsNamespace => ObjectKind == RestorePointObjectKinds.KubernetesNamespace;

    /// <summary>A physical computer (or a VM of another platform) backed up by the agent.</summary>
    public bool IsComputer => ObjectKind == RestorePointObjectKinds.Computer;

    /// <summary>What the row is, for its icon's tooltip.</summary>
    public string Description => ObjectKind switch
    {
        RestorePointObjectKinds.KubernetesNamespace => "A namespace of a Kubernetes cluster: its objects and the data of its volumes",
        RestorePointObjectKinds.KubernetesCluster => "The cluster-scoped objects of a whole-cluster backup (restored with the cluster restore)",
        RestorePointObjectKinds.Computer => "A computer backed up by the agent: a physical machine, or a VM of a platform this server does not back up directly",
        _ => "A VM",
    };

    /// <summary>"3 VMs", "1 namespace", "2 VMs, 1 namespace", "4 computers".</summary>
    public static string Count(IReadOnlyCollection<BackupRow> rows)
    {
        var namespaces = rows.Count(r => r.IsNamespace);
        var computers = rows.Count(r => r.IsComputer);
        var vms = rows.Count(r => !r.IsNamespace && !r.IsComputer && r.ObjectKind != RestorePointObjectKinds.KubernetesCluster);
        var parts = new List<string>(3);
        if (vms > 0 || (namespaces == 0 && computers == 0))
        {
            parts.Add($"{vms} VM{(vms == 1 ? string.Empty : "s")}");
        }

        if (namespaces > 0)
        {
            parts.Add($"{namespaces} namespace{(namespaces == 1 ? string.Empty : "s")}");
        }

        if (computers > 0)
        {
            parts.Add($"{computers} computer{(computers == 1 ? string.Empty : "s")}");
        }

        return string.Join(", ", parts);
    }

    /// <summary>The header of the name column: VM, Namespace, or both.</summary>
    public static string Noun(IReadOnlyCollection<BackupRow> rows) =>
        rows.Count == 0 ? "VM"
        : rows.All(r => ObjectKindUi.IsNamespace(r.ObjectKind)) ? "Namespace"
        : rows.All(r => r.IsComputer) ? "Computer"
        : rows.Any(r => ObjectKindUi.IsNamespace(r.ObjectKind)) ? "VM or namespace"
        : rows.Any(r => r.IsComputer) ? "VM or computer"
        : "VM";

    public int PointCount => Job?.PointCount ?? Vm.PointCount;

    public long StoredBytes => Job?.StoredBytes ?? Vm.StoredBytes;

    public string State => Job is null ? Vm.State : Job.State;

    public DateTimeOffset? MissedRunUtc => Job is null ? Vm.Jobs.Where(j => j.MissedRunUtc is not null).Min(j => j.MissedRunUtc) : Job.MissedRunUtc;
}
