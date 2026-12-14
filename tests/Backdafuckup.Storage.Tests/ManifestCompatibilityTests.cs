using System.Text.Json;
using System.Text.Json.Nodes;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Repository;

namespace Backdafuckup.Storage.Tests;

/// <summary>Manifests written by older versions, without the members added since, read with those empty.</summary>
public sealed class ManifestCompatibilityTests
{
    /// <summary>
    /// The JSON source generator sets a member missing from the JSON to null (it initialises every member of a type with
    /// required members); garbage collection failed on manifests from before file trees with a NullReferenceException.
    /// </summary>
    [Fact]
    public void A_manifest_without_the_members_added_later_reads_them_as_empty_lists()
    {
        var manifest = new RestorePointManifest
        {
            RestorePointId = Guid.NewGuid(), RepositoryId = Guid.NewGuid(), CreatedUtc = DateTimeOffset.UtcNow, Kind = RestorePointKind.Full,
            Source = new ManifestSource(HypervisorKind.Kubernetes, "uid", "web", "web", null),
            Vm = new VmDescriptor { VmId = "web", Name = "web" },
            Chunking = new ManifestChunking(4 << 20, "sha256", "zstd"),
            Disks = [],
            Kubernetes = new KubernetesNamespaceDescriptor { Cluster = "10.26.1.10", Namespace = "web" },
        };
        var json = JsonSerializer.SerializeToNode(manifest, CoreJsonContext.Default.RestorePointManifest)!.AsObject();
        json.Remove("fileTrees");
        json.Remove("excludedDisks");
        json.Remove("consistency");
        json["vm"]!.AsObject().Remove("nics");
        foreach (var name in new[] { "volumes", "hooks", "podVolumes", "containerWrites" })
        {
            json["kubernetes"]!.AsObject().Remove(name);
        }

        var read = JsonSerializer.Deserialize(json.ToJsonString(), CoreJsonContext.Default.RestorePointManifest)!;

        Assert.NotNull(read.FileTrees);
        Assert.NotNull(read.ExcludedDisks);
        Assert.NotNull(read.Vm.Nics);
        Assert.Equal("crash", read.Consistency);
        Assert.NotNull(read.Kubernetes!.Volumes);
        Assert.NotNull(read.Kubernetes.Hooks);
        Assert.NotNull(read.Kubernetes.PodVolumes);
        Assert.NotNull(read.Kubernetes.ContainerWrites);
    }

    /// <summary>
    /// The short form of a VM's firmware state (spec 2026-12-14-1553, A) is in the manifest's VM description: older manifests
    /// have none, newer ones keep it, and neither holds the content.
    /// </summary>
    [Fact]
    public void A_manifest_without_a_firmware_state_reads_none_and_one_with_it_keeps_it()
    {
        var summary = new VmFirmwareState { Kind = VmFirmwareKinds.VmwareNvram, Content = new byte[540_672], Encrypted = true, KeyProviderId = "native-provider", HasVtpm = true }.Summary();
        var manifest = new RestorePointManifest
        {
            RestorePointId = Guid.NewGuid(), RepositoryId = Guid.NewGuid(), CreatedUtc = DateTimeOffset.UtcNow, Kind = RestorePointKind.Full,
            Source = new ManifestSource(HypervisorKind.VSphere, "vc", "vm-42", "app01", null),
            Vm = new VmDescriptor { VmId = "vm-42", Name = "app01", Firmware = "efi", SecureBoot = true, FirmwareState = summary },
            Chunking = new ManifestChunking(4 << 20, "sha256", "zstd"),
            Disks = [],
        };
        var json = JsonSerializer.SerializeToNode(manifest, CoreJsonContext.Default.RestorePointManifest)!.AsObject();

        var read = JsonSerializer.Deserialize(json.ToJsonString(), CoreJsonContext.Default.RestorePointManifest)!;
        Assert.Equal(summary, read.Vm.FirmwareState);
        Assert.Equal(["kind", "sizeBytes", "encrypted", "hasVtpm", "keyProviderId"], json["vm"]!["firmwareState"]!.AsObject().Select(p => p.Key));

        json["vm"]!.AsObject().Remove("firmwareState");
        var old = JsonSerializer.Deserialize(json.ToJsonString(), CoreJsonContext.Default.RestorePointManifest)!;
        Assert.Null(old.Vm.FirmwareState);
        Assert.True(old.Vm.SecureBoot);
    }
}
