using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using Backdafuckup.Agent.Protocol;

namespace Backdafuckup.Agent.Core.Machine;

/// <summary>
/// What a computer backup needs from the operating system (Windows now; Linux later): shadow copies with a description
/// of the computer and a read plan per disk, raw devices to read from, and the CPU settings of the reading thread.
/// </summary>
public interface IMachinePlatform
{
    /// <summary>Takes the shadow copies (blocks for seconds to minutes) and describes the computer and its disks.</summary>
    MachineSnapshot TakeSnapshot(MachineBackupRequest request);

    /// <summary>Completes the backup with the writers (or aborts it) and drops the shadow copies.</summary>
    MachineFinish Finish(bool succeeded);

    /// <summary>Drops the shadow copies without completing the backup; harmless when there are none.</summary>
    void Abort();

    /// <summary>Opens a device to read from: a shadow copy (<c>\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopyN</c>) or a disk.</summary>
    IRawDevice OpenDevice(string path);

    /// <summary>A folder backup: the shadow copy of the volume of tree <paramref name="treeKey"/>, read file by file.</summary>
    IFolderSource OpenFolders(string treeKey);

    /// <summary>The SHA-256 implementation of the runtime (CNG on .NET Framework).</summary>
    HashAlgorithm CreateSha256();

    /// <summary>Runs the calling thread at background priority (low I/O and CPU priority) until <see cref="IDisposable.Dispose"/>.</summary>
    IDisposable Background();

    /// <summary>Keeps the computer from sleeping until <see cref="IDisposable.Dispose"/>.</summary>
    IDisposable KeepAwake();
}

/// <summary>A device read at offsets and lengths that are multiples of its sector size.</summary>
public interface IRawDevice : IDisposable
{
    void Read(long offset, byte[] buffer, int bufferOffset, int count);
}

/// <summary>The shadow copies are taken: the report for the server, and how to read each disk.</summary>
public sealed class MachineSnapshot
{
    public MachineSnapshot(MachineSnapshotReport report, IReadOnlyDictionary<string, DiskPlan> disks, IReadOnlyDictionary<string, TreePlan>? trees = null)
    {
        Report = report;
        Disks = disks;
        Trees = trees ?? new Dictionary<string, TreePlan>(StringComparer.Ordinal);
    }

    /// <summary>A folder backup: the folders per volume (tree key).</summary>
    public IReadOnlyDictionary<string, TreePlan> Trees { get; }

    public MachineSnapshotReport Report { get; }

    public IReadOnlyDictionary<string, DiskPlan> Disks { get; }
}

/// <summary>How to read one disk as an image: regions in order, covering it from start to end.</summary>
/// <summary>The chosen folders of one volume, relative to its root ("Users\Alice").</summary>
public sealed class TreePlan
{
    public TreePlan(string key, IReadOnlyList<string> folders)
    {
        Key = key;
        Folders = folders;
    }

    public string Key { get; }

    public IReadOnlyList<string> Folders { get; }
}

public sealed class DiskPlan
{
    public DiskPlan(string key, long size, IReadOnlyList<DiskRegion> regions)
    {
        Key = key;
        Size = size;
        Regions = regions;
    }

    public string Key { get; }

    public long Size { get; }

    public IReadOnlyList<DiskRegion> Regions { get; }
}

public enum DiskRegionKind
{
    /// <summary>Stored as zeros, not read (a volume that is skipped).</summary>
    Zero,

    /// <summary>Read from the disk as it runs (partition table, gaps, partitions without a shadow copy).</summary>
    Live,

    /// <summary>Read from a volume's shadow copy; clusters the bitmap marks free are zeros.</summary>
    Snapshot,
}

/// <summary>
/// A part of a disk. <see cref="DeviceOffset"/> is where <see cref="Offset"/> lies on <see cref="Device"/> (the disk itself
/// for live regions; 0 for a volume, which starts at its partition). <see cref="UsedClusters"/> has one bit per cluster of
/// the region (least significant bit first) for its first <see cref="BitmapClusters"/> clusters; clusters after them (the
/// end of a partition behind the file system, e.g. NTFS's backup boot sector) are read. Null: every cluster is read.
/// </summary>
public sealed class DiskRegion
{
    public DiskRegion(long offset, long length, DiskRegionKind kind, string? device = null, long deviceOffset = 0, int clusterSize = 0, byte[]? usedClusters = null, long? bitmapClusters = null)
    {
        BitmapClusters = bitmapClusters ?? (usedClusters is null ? 0 : usedClusters.LongLength * 8);
        Offset = offset;
        Length = length;
        Kind = kind;
        Device = device;
        DeviceOffset = deviceOffset;
        ClusterSize = clusterSize;
        UsedClusters = usedClusters;
    }

    public long Offset { get; }

    public long Length { get; }

    public long End => Offset + Length;

    public DiskRegionKind Kind { get; }

    public string? Device { get; }

    public long DeviceOffset { get; }

    public int ClusterSize { get; }

    public byte[]? UsedClusters { get; }

    public long BitmapClusters { get; }

    public bool IsUsed(long cluster) =>
        UsedClusters is null || cluster >= BitmapClusters || (cluster >> 3) >= UsedClusters.Length || (UsedClusters[cluster >> 3] & (1 << (int)(cluster & 7))) != 0;
}
