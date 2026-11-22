using System;
using System.Collections.Generic;

namespace Backdafuckup.Agent.Core.Machine;

/// <summary>
/// Reads a disk image chunk by chunk along its <see cref="DiskPlan"/>: zero regions are not read, live regions come from the
/// disk, snapshot regions from the volume's shadow copy, and there only the clusters in use (free clusters are zeros, so
/// that garbage in free space never looks like a change).
/// </summary>
public sealed class DiskChunkReader : IDisposable
{
    private readonly DiskPlan _plan;
    private readonly Func<string, IRawDevice> _open;
    private readonly Dictionary<string, IRawDevice> _devices = new Dictionary<string, IRawDevice>(StringComparer.OrdinalIgnoreCase);

    public DiskChunkReader(DiskPlan plan, Func<string, IRawDevice> open)
    {
        _plan = plan;
        _open = open;
    }

    /// <summary>Bytes actually read from devices so far.</summary>
    public long BytesRead { get; private set; }

    public long ChunkCount(int chunkSize) => (_plan.Size + chunkSize - 1) / chunkSize;

    /// <summary>Fills <paramref name="buffer"/> with chunk <paramref name="chunk"/> and returns its length (short at the end of the disk).</summary>
    public int Read(long chunk, int chunkSize, byte[] buffer)
    {
        var start = chunk * chunkSize;
        var length = (int)Math.Min(chunkSize, _plan.Size - start);
        if (length <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(chunk), $"Chunk {chunk} lies beyond the end of disk {_plan.Key}.");
        }

        Array.Clear(buffer, 0, length);
        var end = start + length;
        foreach (var region in _plan.Regions)
        {
            if (region.End <= start || region.Offset >= end || region.Kind == DiskRegionKind.Zero)
            {
                continue;
            }

            var from = Math.Max(start, region.Offset);
            var to = Math.Min(end, region.End);
            if (region.Kind == DiskRegionKind.Live || region.UsedClusters is null || region.ClusterSize <= 0)
            {
                ReadRange(region, from, to, buffer, start);
                continue;
            }

            // Runs of clusters in use, clipped to the chunk.
            var cluster = (from - region.Offset) / region.ClusterSize;
            var lastCluster = (to - 1 - region.Offset) / region.ClusterSize;
            while (cluster <= lastCluster)
            {
                if (!region.IsUsed(cluster))
                {
                    cluster++;
                    continue;
                }

                var runStart = cluster;
                while (cluster <= lastCluster && region.IsUsed(cluster))
                {
                    cluster++;
                }

                var runFrom = Math.Max(from, region.Offset + (runStart * region.ClusterSize));
                var runTo = Math.Min(to, region.Offset + (cluster * region.ClusterSize));
                ReadRange(region, runFrom, runTo, buffer, start);
            }
        }

        return length;
    }

    private void ReadRange(DiskRegion region, long from, long to, byte[] buffer, long chunkStart)
    {
        var device = Device(region.Device ?? throw new InvalidOperationException($"A region of disk {_plan.Key} at {region.Offset} has no device."));
        device.Read(region.DeviceOffset + (from - region.Offset), buffer, (int)(from - chunkStart), (int)(to - from));
        BytesRead += to - from;
    }

    private IRawDevice Device(string path)
    {
        if (!_devices.TryGetValue(path, out var device))
        {
            device = _open(path);
            _devices[path] = device;
        }

        return device;
    }

    public void Dispose()
    {
        foreach (var device in _devices.Values)
        {
            device.Dispose();
        }

        _devices.Clear();
    }
}
