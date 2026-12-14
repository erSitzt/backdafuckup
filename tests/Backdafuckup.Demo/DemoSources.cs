using System.Globalization;
using System.Text.Json.Nodes;
using Backdafuckup.Testing.Kubernetes;
using Backdafuckup.Testing.Vim;

namespace Backdafuckup.Demo;

/// <summary>The demo company's vCenter, Hyper-V cluster and Kubernetes cluster, shaped in the fakes before they are connected.</summary>
internal static class DemoSources
{
    public const string Datastore = "ds-shared-01";

    public const string StorageClass = "ceph-rbd";

    public const string ProxyName = "backup-proxy-01";

    /// <summary>A datacenter with a cluster of two hosts, one shared datastore, the backup proxy VM and the company's VMs.</summary>
    public static void ShapeVsphere(FakeVsphereLab lab)
    {
        var vcenter = lab.Vcenter;
        vcenter.Set(lab.Datacenter, "name", Val.Str("Datacenter"));
        vcenter.Set(lab.Cluster, "name", Val.Str("Cluster-01"));
        vcenter.Set(lab.TestFolder, "name", Val.Str("Servers"));
        vcenter.Set(lab.ProxyVm, "name", Val.Str(ProxyName));
        vcenter.Set(lab.Datastore, "summary.capacity", Val.Long(16 * DemoCompany.TiB));
        vcenter.Set(lab.Datastore, "summary.freeSpace", Val.Long(7 * DemoCompany.TiB));
        var hosts = new List<(string Type, string Value)> { lab.Host };
        foreach (var name in DemoCompany.EsxHosts.Skip(1))
        {
            var host = vcenter.AddHost(lab.Cluster, name);
            vcenter.Set(host, "datastore", Val.Array("ArrayOfManagedObjectReference", [Val.Mor("ManagedObjectReference", lab.Datastore)]));
            hosts.Add(host);
        }

        foreach (var vm in DemoCompany.VsphereVms)
        {
            // Sparse files: the disks have their size without taking the space.
            var (reference, _, _) = lab.AddVm(vm.Name, [.. vm.DiskGiB.Select(g => g * DemoCompany.GiB)]);
            vcenter.Set(reference, "config.hardware.numCPU", Val.Int(vm.VCpus));
            vcenter.Set(reference, "config.hardware.memoryMB", Val.Int(vm.MemoryGiB * 1024));
            vcenter.Set(reference, "config.guestFullName", Val.Str(vm.Os));
            vcenter.Set(reference, "config.changeTrackingEnabled", Val.Bool(true));
            vcenter.Set(reference, "runtime.host", Val.Mor(hosts[vm.Host].Type, hosts[vm.Host].Value));
            vcenter.Set(reference, "parent", Val.Mor(lab.TestFolder.Type, lab.TestFolder.Value));
            vcenter.SetGuestAddresses(reference, vm.Address, vm.Address);
        }
    }

    /// <summary>
    /// The VMs of the Hyper-V cluster, each a clustered role of its node on the cluster shared volume: Generation 2,
    /// dynamic VHDX disks in the VM's folder, one network adapter on the server switch. The disks report their size
    /// without taking the space.
    /// </summary>
    public static void ShapeHyperV(DemoHyperVCluster hyperV)
    {
        for (var index = 0; index < DemoCompany.HyperVVms.Count; index++)
        {
            var vm = DemoCompany.HyperVVms[index];
            var fake = hyperV.Nodes[vm.Host].AddVm(vm.Name, [.. vm.DiskGiB.Select(g => g * DemoCompany.GiB)]);
            fake.ProcessorCount = vm.VCpus;
            fake.MemoryBytes = vm.MemoryGiB * DemoCompany.GiB;
            fake.State = vm.PoweredOff ? "off" : "running";
            fake.Notes = vm.Notes;
            for (var i = 0; i < fake.Disks.Count; i++)
            {
                fake.Disks[i].Path = $@"{DemoHyperVCluster.SharedVolumePath}\{vm.Name}\Virtual Hard Disks\{vm.Name}{(i == 0 ? string.Empty : $"-data{i}")}.vhdx";
            }

            fake.Nics.Clear();
            fake.Nics.Add(new Core.HyperV.HyperVNic("Network Adapter", $"00155D2A01{index:X2}", DemoHyperVCluster.Switches[0], null, vm.PoweredOff ? null : [vm.Address]));
        }
    }

    /// <summary>The cluster's namespaces with their deployments, and volume claims on a Ceph RBD storage class.</summary>
    public static void ShapeKubernetes(FakeKubernetesApi api)
    {
        api.Add("apis/storage.k8s.io/v1", "storageclasses", new JsonObject { ["metadata"] = new JsonObject { ["name"] = StorageClass }, ["provisioner"] = "rbd.csi.ceph.com" });
        api.Add("apis/snapshot.storage.k8s.io/v1", "volumesnapshotclasses", new JsonObject { ["metadata"] = new JsonObject { ["name"] = "ceph-rbd-snapshots" }, ["driver"] = "rbd.csi.ceph.com" });
        var volume = 0;
        foreach (var ns in DemoCompany.Namespaces)
        {
            api.Add("api/v1", "namespaces", FakeKubernetesApi.Namespace(ns.Name));
            foreach (var workload in ns.Workloads)
            {
                api.Add("apis/apps/v1", "deployments", new JsonObject
                {
                    ["metadata"] = new JsonObject { ["name"] = workload, ["namespace"] = ns.Name },
                    ["spec"] = new JsonObject { ["replicas"] = 2 },
                    ["status"] = new JsonObject { ["readyReplicas"] = 2 },
                });
            }

            foreach (var (claim, gib, _) in ns.Claims)
            {
                var pv = $"pvc-{++volume:D4}";
                api.Add("api/v1", "persistentvolumeclaims", new JsonObject
                {
                    ["metadata"] = new JsonObject { ["name"] = claim, ["namespace"] = ns.Name },
                    ["spec"] = new JsonObject { ["volumeName"] = pv, ["storageClassName"] = StorageClass, ["volumeMode"] = "Filesystem", ["accessModes"] = new JsonArray("ReadWriteOnce") },
                    ["status"] = new JsonObject { ["phase"] = "Bound", ["capacity"] = new JsonObject { ["storage"] = (gib * DemoCompany.GiB).ToString(CultureInfo.InvariantCulture) } },
                });
                api.Add("api/v1", "persistentvolumes", new JsonObject
                {
                    ["metadata"] = new JsonObject { ["name"] = pv },
                    ["spec"] = new JsonObject { ["storageClassName"] = StorageClass, ["csi"] = new JsonObject { ["driver"] = "rbd.csi.ceph.com", ["volumeHandle"] = $"0001-rbd-{volume}" } },
                });
            }
        }
    }
}
