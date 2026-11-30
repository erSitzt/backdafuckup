using Backdafuckup.Contracts;
using Backdafuckup.Web.Components;

namespace Backdafuckup.Web.Tests;

/// <summary>Rows of Backups &amp; Restore say what they are: VM, namespace, a cluster's cluster-scoped objects, computer.</summary>
public sealed class BackupRowTests
{
    private static BackupRow Row(string name, string kind) =>
        new($"g/{name}", new BackupVmDto(name, name, null, [], 1, 0, null, BackupVmStates.Ok), null, kind);

    [Fact]
    public void Computers_and_a_clusters_own_objects_are_neither_counted_nor_shown_as_vms()
    {
        var vm = Row("web-01", RestorePointObjectKinds.Vm);
        var ns = Row("shop", RestorePointObjectKinds.KubernetesNamespace);
        var cluster = Row("k8s-prod", RestorePointObjectKinds.KubernetesCluster);
        var computer = Row("laptop-07", RestorePointObjectKinds.Computer);

        Assert.Equal("4 computers", BackupRow.Count([computer, computer, computer, computer]));
        Assert.Equal("1 VM, 1 namespace, 1 computer", BackupRow.Count([vm, ns, computer]));
        Assert.Equal("2 namespaces", BackupRow.Count([ns, ns, cluster]));
        Assert.Equal(("Computer", "Namespace", "VM or computer"), (BackupRow.Noun([computer]), BackupRow.Noun([ns, cluster]), BackupRow.Noun([vm, computer])));

        Assert.Equal(AppIcons.PhysicalComputer, ObjectKindUi.Icon(computer.ObjectKind));
        Assert.Equal(AppIcons.Kubernetes, ObjectKindUi.Icon(cluster.ObjectKind));
        Assert.StartsWith("A computer backed up by the agent", computer.Description, StringComparison.Ordinal);
        Assert.StartsWith("The cluster-scoped objects", cluster.Description, StringComparison.Ordinal);
    }
}
