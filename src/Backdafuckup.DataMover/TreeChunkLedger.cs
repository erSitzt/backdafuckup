using System.Buffers.Binary;
using Backdafuckup.Core.DataMover;
using Backdafuckup.Core.Repository;

namespace Backdafuckup.DataMover;

/// <summary>
/// The chunks of a file tree whose mover cuts, hashes and stores the content itself (a computer's agent, spec
/// 2026-12-03-1937): it offers each chunk under its running number, uploads what the repository lacks (through the server,
/// or straight to the proxy that holds it, confirmed here), and names the chunk in the tree stream (<see cref="TreeChunkRef"/>).
/// A chunk is done once both happened: the tree is only written when every chunk it names is in the repository. A few
/// chunks the repository has already are asked for anyway, to check the mover's hashing. Thread-safe.
/// </summary>
public sealed class TreeChunkLedger(IRepositoryWriter writer, int chunkSize) : IPrehashedChunkSink
{
    /// <summary>At most this many chunks the repository has are asked for anyway, to check the mover's hashing.</summary>
    public const int AuditChunks = 8;

    private readonly Lock _lock = new();
    private readonly Dictionary<long, Entry> _open = [];
    private readonly Random _random = new();
    private int _audits;
    private long _new;
    private long _deduped;
    private long _stored;
    private long _targetTicks;

    public int ChunkSize => chunkSize;

    public IRepositoryWriter Writer => writer;

    /// <summary>Data of the chunks the repository took now (before compression).</summary>
    public long NewBytes => Interlocked.Read(ref _new);

    /// <summary>Data of the chunks the repository had already.</summary>
    public long DedupedBytes => Interlocked.Read(ref _deduped);

    /// <summary>What the new chunks take in the repository.</summary>
    public long StoredBytes => Interlocked.Read(ref _stored);

    /// <summary>Time spent storing and confirming (the target's share), including the mover's own time sending to the proxy.</summary>
    public TimeSpan TargetTime => TimeSpan.FromSeconds(Interlocked.Read(ref _targetTicks) / (double)System.Diagnostics.Stopwatch.Frequency);

    public async ValueTask<IReadOnlyList<ChunkRequest>> OfferAsync(IReadOnlyList<ChunkOffer> offers, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(offers);
        var fresh = new List<ChunkOffer>();
        lock (_lock)
        {
            foreach (var offer in offers.Where(o => !o.Id.IsZero))
            {
                if (offer.Count != 1 || offer.ReadBytes is <= 0 || offer.ReadBytes > chunkSize)
                {
                    throw new InvalidDataException($"Chunk {offer.Chunk} was offered with {offer.ReadBytes} bytes in {offer.Count} chunk(s); a file tree's chunks come one by one, of at most {chunkSize} bytes.");
                }

                if (_open.TryGetValue(offer.Chunk, out var entry))
                {
                    if (entry.Id != offer.Id)
                    {
                        throw new InvalidDataException($"Chunk {offer.Chunk} was offered as {offer.Id}, but named {entry.Id} before.");
                    }

                    if (entry.Offered)
                    {
                        continue;
                    }

                    entry.Offered = true;
                    entry.Length = (int)offer.ReadBytes;
                }
                else
                {
                    _open[offer.Chunk] = new Entry(offer.Id) { Offered = true, Length = (int)offer.ReadBytes };
                }

                fresh.Add(offer);
            }
        }

        if (fresh.Count == 0)
        {
            return [];
        }

        var ids = fresh.Select(o => o.Id).ToArray();
        var present = new bool[ids.Length];
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        await writer.TryReuseChunksAsync(ids, present, cancellationToken).ConfigureAwait(false);
        Interlocked.Add(ref _targetTicks, System.Diagnostics.Stopwatch.GetTimestamp() - start);
        var requests = new List<ChunkRequest>();
        lock (_lock)
        {
            for (var i = 0; i < fresh.Count; i++)
            {
                var offer = fresh[i];
                var entry = _open[offer.Chunk];
                if (!present[i])
                {
                    entry.Requested = true;
                    requests.Add(new ChunkRequest(offer.Chunk, Audit: false));
                }
                else if (_audits < AuditChunks && (_audits == 0 || _random.Next(64) == 0))
                {
                    _audits++;
                    entry.Requested = true;
                    entry.Audit = true;
                    requests.Add(new ChunkRequest(offer.Chunk, Audit: true));
                }
                else
                {
                    _deduped += entry.Length;
                    Confirm(offer.Chunk, entry);
                }
            }
        }

        return requests;
    }

    public async ValueTask ReceiveAsync(long chunk, ChunkId id, ReadOnlyMemory<byte> record, CancellationToken cancellationToken)
    {
        Entry entry;
        lock (_lock)
        {
            entry = Requested(chunk, id, "arrived");
        }

        if (record.Length < 16 || BinaryPrimitives.ReadUInt32BigEndian(record.Span[8..]) != (uint)entry.Length)
        {
            throw new InvalidDataException($"Chunk {chunk}: its record does not hold the {entry.Length} bytes it was offered with.");
        }

        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        ChunkPutResult put;
        try
        {
            put = await writer.PutEncodedChunkAsync(id, record, cancellationToken).ConfigureAwait(false);
        }
        catch (ChunkCorruptException ex) when (entry.Audit)
        {
            throw new InvalidDataException($"Chunk {chunk} was named {id} by the agent, but its content differs ({ex.Message}): the agent hashes wrongly.", ex);
        }

        Interlocked.Add(ref _targetTicks, System.Diagnostics.Stopwatch.GetTimestamp() - start);
        lock (_lock)
        {
            Count(entry, put.Outcome == ChunkPutOutcome.Stored, put.StoredBytes);
            Confirm(chunk, entry);
        }
    }

    public async ValueTask<IReadOnlyList<long>> ConfirmStoredAsync(IReadOnlyList<SourceStoredChunk> stored, TimeSpan sending, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stored);
        lock (_lock)
        {
            foreach (var chunk in stored)
            {
                Requested(chunk.Chunk, chunk.Id, "was reported as stored");
            }
        }

        // Whether the repository holds them (and keeps them for this restore point): one batch, ids only.
        var ids = stored.Select(s => s.Id).ToArray();
        var present = new bool[ids.Length];
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        await writer.TryReuseChunksAsync(ids, present, cancellationToken).ConfigureAwait(false);
        Interlocked.Add(ref _targetTicks, (long)(sending.TotalSeconds * System.Diagnostics.Stopwatch.Frequency) + (System.Diagnostics.Stopwatch.GetTimestamp() - start));
        var missing = new List<long>();
        lock (_lock)
        {
            for (var i = 0; i < stored.Count; i++)
            {
                var chunk = stored[i];
                if (!present[i])
                {
                    missing.Add(chunk.Chunk);
                }
                else if (_open.TryGetValue(chunk.Chunk, out var entry) && entry.Requested)
                {
                    Count(entry, chunk.New, chunk.StoredBytes);
                    Confirm(chunk.Chunk, entry);
                }
            }
        }

        return missing;
    }

    /// <summary>The tree stream names a chunk of a file; it must be (or become) the chunk offered under that number.</summary>
    public void Reference(long chunk, ChunkId id, int length, string path)
    {
        lock (_lock)
        {
            if (_open.TryGetValue(chunk, out var entry))
            {
                if (entry.Referenced)
                {
                    throw new InvalidDataException($"The agent named chunk {chunk} twice (again for {path}).");
                }

                if (entry.Id != id || (entry.Offered && entry.Length != length))
                {
                    throw new InvalidDataException($"The agent named chunk {chunk} of {path} as {id} with {length} bytes, but offered it as {entry.Id} with {entry.Length} bytes.");
                }

                entry.Referenced = true;
                entry.Path = path;
                if (entry.Confirmed)
                {
                    _open.Remove(chunk);
                }
            }
            else
            {
                _open[chunk] = new Entry(id) { Referenced = true, Length = length, Path = path };
            }
        }
    }

    /// <summary>The tree stream ended: every chunk it named must be in the repository by now (the agent ends it only after that).</summary>
    public void EnsureComplete()
    {
        lock (_lock)
        {
            var missing = _open.Where(e => e.Value.Referenced && !e.Value.Confirmed).OrderBy(e => e.Key).ToList();
            if (missing.Count > 0)
            {
                var (chunk, entry) = (missing[0].Key, missing[0].Value);
                throw new InvalidDataException(
                    $"The agent named {missing.Count} chunk(s) the repository did not get, the first chunk {chunk} ({entry.Id}) of {entry.Path} " +
                    (entry.Offered ? "(offered, never stored)." : "(never offered)."));
            }
        }
    }

    private Entry Requested(long chunk, ChunkId id, string what)
    {
        if (!_open.TryGetValue(chunk, out var entry) || !entry.Requested)
        {
            throw new InvalidDataException($"Chunk {chunk} {what}, but was not requested (or arrived twice).");
        }

        if (entry.Id != id)
        {
            throw new InvalidDataException($"Chunk {chunk} {what} as {id}, but was offered as {entry.Id}.");
        }

        return entry;
    }

    private void Count(Entry entry, bool stored, long storedBytes)
    {
        if (entry.Audit)
        {
            _deduped += entry.Length;
        }
        else if (stored)
        {
            _new += entry.Length;
            _stored += Math.Max(0, storedBytes);
        }
        else
        {
            _deduped += entry.Length;
        }
    }

    private void Confirm(long chunk, Entry entry)
    {
        entry.Requested = false;
        entry.Confirmed = true;
        if (entry.Referenced)
        {
            _open.Remove(chunk);
        }
    }

    private sealed class Entry(ChunkId id)
    {
        public ChunkId Id { get; } = id;

        public int Length { get; set; }

        public bool Offered { get; set; }

        public bool Requested { get; set; }

        public bool Audit { get; set; }

        public bool Confirmed { get; set; }

        public bool Referenced { get; set; }

        public string? Path { get; set; }
    }
}
