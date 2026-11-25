using System.Diagnostics;
using System.Text.Json;
using Backdafuckup.Core.DataMover;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Repository;

namespace Backdafuckup.DataMover;

/// <summary>The answer of a disk backup run where the repository is: the disk's index reference, its statistics and counters.</summary>
/// <param name="Verification">The check of unchanged regions against the base restore point, if one was asked for and made.</param>
public sealed record DirectDiskAnswer(ManifestIndexRef Index, DiskBackupStats Stats, DiskBackupCounters Counters, DiskVerification? Verification = null);

/// <summary>
/// A disk backup run on the machine that holds the repository (spec 2026-11-24-1246, stages 3 and 4): the proxy reads the
/// disk, the pipeline hashes, deduplicates, compresses and stores into the restore point's writer, and the disk's index
/// is written; the server gets the index reference, statistics and counters, and progress as it goes. An experimental
/// reader's check of unchanged regions runs there too, so their data does not pass the server either.
/// </summary>
public static class HostedDiskBackup
{
    /// <summary>How the server and the proxy write the request's changes, the progress and the answer.</summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(1);

    public static async Task<ReadOnlyMemory<byte>> RunAsync(
        DirectDiskRequest request, ReadOnlyMemory<byte> changesJson, IDiskReader reader, IBackupRepository repository, IRepositoryWriter writer, IProgress<string> progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(progress);
        var changes = JsonSerializer.Deserialize<ChangedExtents>(changesJson.Span, Json) ?? throw new InvalidDataException("The request names no changed extents.");
        if (reader.Capacity != request.CapacityBytes)
        {
            throw new InvalidDataException($"The disk open on this proxy has {reader.Capacity} bytes, not {request.CapacityBytes}.");
        }

        ChunkIndex? baseIndex = null;
        if (request.BaseRestorePointId is { } baseId && request.BaseDiskKey is { } baseKey)
        {
            await using var baseReader = await repository.OpenRestorePointAsync(baseId, cancellationToken).ConfigureAwait(false);
            baseIndex = await baseReader.ReadDiskIndexAsync(baseKey, cancellationToken).ConfigureAwait(false);
        }

        var result = await DiskBackupPipeline.RunAsync(
            new DiskBackupJob
            {
                Reader = reader,
                Writer = writer,
                ChunkSize = request.ChunkSize,
                Changes = changes,
                BaseIndex = baseIndex,
                Parallelism = Math.Clamp(request.Parallelism, 1, 32),
                Progress = new Throttled(progress),
            },
            cancellationToken).ConfigureAwait(false);
        var verification = request.UnchangedCheckRegions > 0 && baseIndex is not null
            ? await UnchangedRegionCheck.RunAsync(reader, changes, baseIndex, request.UnchangedCheckRegions, cancellationToken).ConfigureAwait(false)
            : null;
        var indexRef = await writer.WriteDiskIndexAsync(request.DiskKey, result.Index, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.SerializeToUtf8Bytes(new DirectDiskAnswer(indexRef, result.Stats, result.Counters, verification), Json);
    }

    /// <summary>The pipeline's progress as JSON, at most once a second (and the last one).</summary>
    private sealed class Throttled(IProgress<string> target) : IProgress<DiskBackupProgress>
    {
        private long _last = Stopwatch.GetTimestamp() - Stopwatch.Frequency;

        public void Report(DiskBackupProgress value)
        {
            var now = Stopwatch.GetTimestamp();
            if (value.ProcessedChunks < value.TotalChunks && Stopwatch.GetElapsedTime(Interlocked.Read(ref _last), now) < ProgressInterval)
            {
                return;
            }

            Interlocked.Exchange(ref _last, now);
            target.Report(JsonSerializer.Serialize(value, Json));
        }
    }
}
