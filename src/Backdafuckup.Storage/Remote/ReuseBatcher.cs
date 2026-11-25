using Backdafuckup.Core.Repository;

namespace Backdafuckup.Storage.Remote;

/// <summary>
/// Gathers the "does the host have this chunk?" questions of a writer's parallel puts into few round trips: the first
/// question goes at once; those that come while it (and one more) are on their way go together with the next, up to
/// <see cref="MaxBatch"/> at a time. No timer: on Windows a 1 ms wait takes 15 ms.
/// </summary>
/// <param name="ask">Asks the host about the chunks (and protects those it has for the restore point being written).</param>
internal sealed class ReuseBatcher(Func<ReadOnlyMemory<ChunkId>, Memory<bool>, CancellationToken, ValueTask> ask)
{
    public const int MaxBatch = 256;

    /// <summary>Round trips on their way at once.</summary>
    private const int MaxInFlight = 2;

    private readonly Queue<(ChunkId Id, TaskCompletionSource<bool> Answer)> _waiting = new();
    private readonly Lock _lock = new();
    private int _inFlight;

    /// <summary>Round trips made so far (for tests).</summary>
    public int RoundTrips => Volatile.Read(ref _roundTrips);

    private int _roundTrips;

    /// <summary>Whether the host has the chunk (then it is kept for this restore point and need not be sent).</summary>
    public Task<bool> HasAsync(ChunkId id, CancellationToken cancellationToken)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool pump;
        lock (_lock)
        {
            _waiting.Enqueue((id, answer));
            pump = _inFlight < MaxInFlight;
            if (pump)
            {
                _inFlight++;
            }
        }

        if (pump)
        {
            _ = Task.Run(PumpAsync, CancellationToken.None);
        }

        return answer.Task.WaitAsync(cancellationToken);
    }

    private async Task PumpAsync()
    {
        while (true)
        {
            (ChunkId Id, TaskCompletionSource<bool> Answer)[] batch;
            lock (_lock)
            {
                if (_waiting.Count == 0)
                {
                    _inFlight--;
                    return;
                }

                batch = new (ChunkId, TaskCompletionSource<bool>)[Math.Min(MaxBatch, _waiting.Count)];
                for (var i = 0; i < batch.Length; i++)
                {
                    batch[i] = _waiting.Dequeue();
                }
            }

            try
            {
                var ids = batch.Select(b => b.Id).ToArray();
                var has = new bool[ids.Length];
                Interlocked.Increment(ref _roundTrips);
                await ask(ids, has, CancellationToken.None).ConfigureAwait(false);
                for (var i = 0; i < batch.Length; i++)
                {
                    batch[i].Answer.TrySetResult(has[i]);
                }
            }
            catch (Exception ex)
            {
                foreach (var (_, answer) in batch)
                {
                    answer.TrySetException(ex);
                }
            }
        }
    }
}
