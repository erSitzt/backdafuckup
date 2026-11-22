using System.Buffers.Binary;
using System.Diagnostics;
using Backdafuckup.Core.DataMover;
using Backdafuckup.Core.Extents;
using Backdafuckup.Core.Repository;

namespace Backdafuckup.DataMover;

/// <summary>
/// "Hash first": the source (an agent on a computer) reads every chunk in use, hashes it and offers its id. A chunk equal
/// to the previous restore point's is unchanged; one the repository holds is deduplicated (and protected for this commit);
/// only the others are requested and arrive as stored records, which are decoded and hash-checked before they are kept.
/// A few unchanged or deduplicated chunks per disk are requested anyway, to catch a source that names chunks wrongly. The
/// disk is complete only when every chunk was offered and every requested chunk arrived.
/// </summary>
public static partial class DiskBackupPipeline
{
    /// <summary>Chunks per disk and run that matched the base or the repository and are requested anyway to check the source.</summary>
    public const int AuditChunks = 8;

    private static async Task<DiskBackupResult> RunPrehashedAsync(DiskBackupJob job, IPrehashedDiskSource source, CancellationToken cancellationToken)
    {
        var capacity = source.Capacity;
        var chunkSize = job.ChunkSize;
        var withBase = job.BaseIndex is { } baseIndex && baseIndex.DiskSize == capacity && baseIndex.ChunkSize == chunkSize;
        var state = new RunState(job, ChunkIndex.CreateEmpty(chunkSize, capacity), withBase ? job.BaseIndex!.Entries : null, capacity);
        var sink = new PrehashedSink(state, capacity, chunkSize);
        await source.RunAsync(sink, cancellationToken).ConfigureAwait(false);
        sink.Complete(source.TransportName);
        var counters = state.Snapshot(capacity);
        job.Progress?.Report(new DiskBackupProgress(sink.Total, sink.Total, counters));
        var stats = new DiskBackupStats
        {
            Mode = withBase ? DiskBackupMode.HashCompare : DiskBackupMode.Full,
            FullReason = withBase ? null : job.Changes.FullReason ?? "no usable base",
            ReadBytes = counters.ReadBytes,
            ChangedChunks = sink.Changed,
            NewChunks = counters.NewChunks,
            NewStoredBytes = counters.StoredBytes,
            ZeroChunks = counters.ZeroChunks,
            UnchangedChunks = state.IdenticalToBase,
            Transport = source.TransportName,
            DedupedChunks = counters.DedupedChunks,
            NewDataBytes = counters.NewDataBytes,
            DurationSeconds = Math.Round(counters.Elapsed.TotalSeconds, 3),
        };
        return new DiskBackupResult(state.Index, stats, counters);
    }

    private sealed class PrehashedSink(RunState state, long capacity, int chunkSize) : IPrehashedDiskSink
    {
        private readonly Lock _lock = new();
        private readonly bool[] _covered = new bool[ExtentMath.ChunkCount(capacity, chunkSize)];
        private readonly Dictionary<long, (ChunkId Id, bool Audit)> _pending = [];
        private readonly Random _random = new();
        private readonly int _reportEvery = (int)Math.Max(1, ExtentMath.ChunkCount(capacity, chunkSize) / 200);
        private long _coveredCount;
        private int _auditsLeft = AuditChunks;

        public long Total => _covered.LongLength;

        public long Changed { get; private set; }

        public int ChunkSize => chunkSize;

        public ValueTask<IReadOnlyList<ChunkRequest>> OfferAsync(IReadOnlyList<ChunkOffer> offers, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(offers);
            var start = Stopwatch.GetTimestamp();
            var requests = new List<ChunkRequest>();
            lock (_lock)
            {
                foreach (var offer in offers)
                {
                    var count = offer.Id.IsZero ? offer.Count : 1;
                    if (offer.Chunk < 0 || count < 1 || offer.Chunk + count > _covered.LongLength)
                    {
                        throw new InvalidDataException($"Chunk offer {offer.Chunk} (+{count}) lies outside the disk ({_covered.LongLength} chunks of {chunkSize} bytes).");
                    }

                    state.ReadBytes += Math.Max(0, offer.ReadBytes);
                    for (var chunk = offer.Chunk; chunk < offer.Chunk + count; chunk++)
                    {
                        Offer(chunk, offer.Id, requests);
                    }
                }

                var before = state.ProcessedWork;
                state.ProcessedWork = _coveredCount;
                if (state.Job.Progress is not null && (before / _reportEvery != _coveredCount / _reportEvery))
                {
                    state.Job.Progress.Report(new DiskBackupProgress(_coveredCount, Total, state.Snapshot(Math.Min(capacity, _coveredCount * (long)chunkSize))));
                }
            }

            Interlocked.Add(ref state.ProcessingTicks, Stopwatch.GetTimestamp() - start);
            return ValueTask.FromResult<IReadOnlyList<ChunkRequest>>(requests);
        }

        private void Offer(long chunk, ChunkId id, List<ChunkRequest> requests)
        {
            if (_covered[chunk])
            {
                if (state.Index.Entries[chunk] != id)
                {
                    throw new InvalidDataException($"Chunk {chunk} was offered twice with different content ({state.Index.Entries[chunk]}, then {id}).");
                }

                // The same offer again (a retried request): ask again for what is still missing.
                if (_pending.TryGetValue(chunk, out var waiting))
                {
                    requests.Add(new ChunkRequest(chunk, waiting.Audit));
                }

                return;
            }

            _covered[chunk] = true;
            _coveredCount++;
            state.Index.Entries[chunk] = id;
            var length = ExtentMath.ChunkLength(chunk, capacity, chunkSize);
            if (id.IsZero)
            {
                state.ZeroChunks++;
                state.ZeroBytes += length;
                return;
            }

            if (state.BaseEntries is { } baseEntries && baseEntries[chunk] == id)
            {
                state.IdenticalToBase++;
                MaybeAudit(chunk, id, requests);
                return;
            }

            Changed++;
            if (state.Job.Writer.TryReuseChunk(id))
            {
                state.DedupedChunks++;
                state.DedupedBytes += length;
                MaybeAudit(chunk, id, requests);
                return;
            }

            _pending[chunk] = (id, false);
            requests.Add(new ChunkRequest(chunk, false));
        }

        private void MaybeAudit(long chunk, ChunkId id, List<ChunkRequest> requests)
        {
            // About twice the budget is drawn over the disk, so that the audits spread over it and the budget is usually spent.
            if (_auditsLeft > 0 && _random.NextDouble() < Math.Min(1.0, AuditChunks * 2.0 / Total))
            {
                _auditsLeft--;
                _pending[chunk] = (id, true);
                requests.Add(new ChunkRequest(chunk, true));
            }
        }

        public async ValueTask ReceiveAsync(long chunk, ChunkId id, ReadOnlyMemory<byte> record, CancellationToken cancellationToken)
        {
            bool audit;
            lock (_lock)
            {
                if (!_pending.TryGetValue(chunk, out var wanted))
                {
                    throw new InvalidDataException($"Chunk {chunk} was not requested (or arrived twice).");
                }

                if (wanted.Id != id)
                {
                    throw new InvalidDataException($"Chunk {chunk} arrived as {id}, but was offered as {wanted.Id}.");
                }

                audit = wanted.Audit;
            }

            var length = ExtentMath.ChunkLength(chunk, capacity, chunkSize);
            if (record.Length < 16 || BinaryPrimitives.ReadUInt32BigEndian(record.Span[8..]) != (uint)length)
            {
                throw new InvalidDataException($"Chunk {chunk}: its record does not hold {length} bytes.");
            }

            var start = Stopwatch.GetTimestamp();
            ChunkPutResult put;
            try
            {
                put = await state.Job.Writer.PutEncodedChunkAsync(id, record, cancellationToken).ConfigureAwait(false);
            }
            catch (ChunkCorruptException ex) when (audit)
            {
                throw new InvalidDataException($"Chunk {chunk} was named {id} by the source, but its content differs ({ex.Message}): the source hashes wrongly.", ex);
            }

            Interlocked.Add(ref state.TargetTicks, Stopwatch.GetTimestamp() - start);
            lock (_lock)
            {
                _pending.Remove(chunk);
                if (audit)
                {
                    return;
                }

                if (put.Outcome == ChunkPutOutcome.Stored)
                {
                    state.NewChunks++;
                    state.NewDataBytes += length;
                    state.StoredBytes += put.StoredBytes;
                }
                else
                {
                    state.DedupedChunks++;
                    state.DedupedBytes += length;
                }
            }
        }

        public void ReportSource(TimeSpan reading, TimeSpan processing)
        {
            Interlocked.Add(ref state.SourceTicks, (long)(reading.TotalSeconds * Stopwatch.Frequency));
            Interlocked.Add(ref state.ProcessingTicks, (long)(processing.TotalSeconds * Stopwatch.Frequency));
        }

        /// <summary>Every chunk offered, every requested chunk received; else the disk is incomplete.</summary>
        public void Complete(string transport)
        {
            lock (_lock)
            {
                if (_coveredCount < _covered.LongLength)
                {
                    var first = Array.IndexOf(_covered, false);
                    throw new InvalidDataException($"The disk is incomplete: {_covered.LongLength - _coveredCount} of {_covered.LongLength} chunks were never offered by {transport} (the first is chunk {first}).");
                }

                if (_pending.Count > 0)
                {
                    throw new InvalidDataException($"The disk is incomplete: {_pending.Count} requested chunk(s) were never sent by {transport} (the first is chunk {_pending.Keys.Min()}).");
                }
            }
        }
    }
}
