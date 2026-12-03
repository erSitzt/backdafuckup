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

        /// <summary>Chunks whose "does the repository have it?" answer is still out (asked outside the lock, in one batch per offer).</summary>
        private readonly HashSet<long> _checking = [];
        private readonly Random _random = new();
        private readonly int _reportEvery = (int)Math.Max(1, ExtentMath.ChunkCount(capacity, chunkSize) / 200);
        private long _coveredCount;
        private int _auditsLeft = AuditChunks;

        public long Total => _covered.LongLength;

        public long Changed { get; private set; }

        public int ChunkSize => chunkSize;

        public async ValueTask<IReadOnlyList<ChunkRequest>> OfferAsync(IReadOnlyList<ChunkOffer> offers, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(offers);
            var start = Stopwatch.GetTimestamp();
            var requests = new List<ChunkRequest>();
            var checks = new List<(long Chunk, ChunkId Id)>();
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
                        Offer(chunk, offer.Id, requests, checks);
                    }
                }
            }

            // Whether the repository has the changed chunks: one batch, outside the lock (a repository on a proxy answers over
            // the network). The chunks stay covered meanwhile; a repeated offer of one of them waits for this answer.
            if (checks.Count > 0)
            {
                var ids = new ChunkId[checks.Count];
                for (var i = 0; i < ids.Length; i++)
                {
                    ids[i] = checks[i].Id;
                }

                var reused = new bool[ids.Length];
                try
                {
                    await state.Job.Writer.TryReuseChunksAsync(ids, reused, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    lock (_lock)
                    {
                        // Unanswered: the chunks are offered again.
                        foreach (var (chunk, _) in checks)
                        {
                            _checking.Remove(chunk);
                            _covered[chunk] = false;
                            _coveredCount--;
                            Changed--;
                        }
                    }

                    throw;
                }

                lock (_lock)
                {
                    for (var i = 0; i < checks.Count; i++)
                    {
                        var (chunk, id) = checks[i];
                        _checking.Remove(chunk);
                        if (reused[i])
                        {
                            state.DedupedChunks++;
                            state.DedupedBytes += ExtentMath.ChunkLength(chunk, capacity, chunkSize);
                            MaybeAudit(chunk, id, requests);
                        }
                        else
                        {
                            _pending[chunk] = (id, false);
                            requests.Add(new ChunkRequest(chunk, false));
                        }
                    }
                }
            }

            lock (_lock)
            {
                var before = state.ProcessedWork;
                state.ProcessedWork = _coveredCount;
                if (state.Job.Progress is not null && (before / _reportEvery != _coveredCount / _reportEvery))
                {
                    state.Job.Progress.Report(new DiskBackupProgress(_coveredCount, Total, state.Snapshot(Math.Min(capacity, _coveredCount * (long)chunkSize))));
                }
            }

            Interlocked.Add(ref state.ProcessingTicks, Stopwatch.GetTimestamp() - start);
            return requests;
        }

        private void Offer(long chunk, ChunkId id, List<ChunkRequest> requests, List<(long Chunk, ChunkId Id)> checks)
        {
            if (_covered[chunk])
            {
                if (state.Index.Entries[chunk] != id)
                {
                    throw new InvalidDataException($"Chunk {chunk} was offered twice with different content ({state.Index.Entries[chunk]}, then {id}).");
                }

                // The same offer again (a retried request): ask again for what is still missing (not for what is being checked:
                // the offer that checks it asks for it if needed).
                if (!_checking.Contains(chunk) && _pending.TryGetValue(chunk, out var waiting))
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
            _checking.Add(chunk);
            checks.Add((chunk, id));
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

        public IRepositoryWriter Writer => state.Job.Writer;

        public async ValueTask<IReadOnlyList<long>> ConfirmStoredAsync(IReadOnlyList<SourceStoredChunk> stored, TimeSpan sending, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(stored);
            lock (_lock)
            {
                foreach (var chunk in stored)
                {
                    if (!_pending.TryGetValue(chunk.Chunk, out var wanted))
                    {
                        throw new InvalidDataException($"Chunk {chunk.Chunk} was reported as stored, but was not requested (or arrived twice).");
                    }

                    if (wanted.Id != chunk.Id)
                    {
                        throw new InvalidDataException($"Chunk {chunk.Chunk} was stored as {chunk.Id}, but was offered as {wanted.Id}.");
                    }
                }
            }

            // Whether the repository holds them (and keeps them for this restore point): one batch, ids only.
            var ids = new ChunkId[stored.Count];
            for (var i = 0; i < ids.Length; i++)
            {
                ids[i] = stored[i].Id;
            }

            var present = new bool[ids.Length];
            var start = Stopwatch.GetTimestamp();
            await state.Job.Writer.TryReuseChunksAsync(ids, present, cancellationToken).ConfigureAwait(false);
            Interlocked.Add(ref state.TargetTicks, (long)(sending.TotalSeconds * Stopwatch.Frequency) + (Stopwatch.GetTimestamp() - start));
            var missing = new List<long>();
            lock (_lock)
            {
                for (var i = 0; i < stored.Count; i++)
                {
                    var chunk = stored[i];
                    if (!present[i])
                    {
                        missing.Add(chunk.Chunk);
                        continue;
                    }

                    if (!_pending.Remove(chunk.Chunk, out var wanted) || wanted.Audit)
                    {
                        continue;
                    }

                    var length = ExtentMath.ChunkLength(chunk.Chunk, capacity, chunkSize);
                    if (chunk.New)
                    {
                        state.NewChunks++;
                        state.NewDataBytes += length;
                        state.StoredBytes += Math.Max(0, chunk.StoredBytes);
                    }
                    else
                    {
                        state.DedupedChunks++;
                        state.DedupedBytes += length;
                    }
                }
            }

            return missing;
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
