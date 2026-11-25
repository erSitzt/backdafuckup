using Backdafuckup.Core.Repository;
using Backdafuckup.Storage.Remote;

namespace Backdafuckup.Storage.Tests;

/// <summary>The questions of a remote writer's parallel puts whether the host has a chunk travel together, a few round trips for many chunks.</summary>
public sealed class ReuseBatcherTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ChunkId Id(int i) => ChunkId.Compute(BitConverter.GetBytes(i));

    [Fact]
    public async Task Parallel_questions_share_round_trips_and_each_gets_its_own_answer()
    {
        var batches = new List<int>();
        var has = Enumerable.Range(0, 64).Where(i => i % 3 == 0).Select(Id).ToHashSet();
        var batcher = new ReuseBatcher(async (ids, answers, _) =>
        {
            lock (batches)
            {
                batches.Add(ids.Length);
            }

            await Task.Delay(20, Ct);
            for (var i = 0; i < ids.Length; i++)
            {
                answers.Span[i] = has.Contains(ids.Span[i]);
            }
        });

        var answers = await Task.WhenAll(Enumerable.Range(0, 64).Select(i => batcher.HasAsync(Id(i), Ct)));

        Assert.Equal(Enumerable.Range(0, 64).Select(i => i % 3 == 0), answers);
        Assert.Equal(64, batches.Sum());
        Assert.True(batches.Count <= 4, $"{batches.Count} round trips: {string.Join(", ", batches)}");
        Assert.Equal(batches.Count, batcher.RoundTrips);
    }

    [Fact]
    public async Task A_failed_round_trip_fails_its_questions_and_the_next_ones_ask_again()
    {
        var fail = true;
        var batcher = new ReuseBatcher((ids, answers, _) =>
        {
            if (fail)
            {
                throw new IOException("the connection to the host was lost");
            }

            answers.Span.Fill(true);
            return ValueTask.CompletedTask;
        });

        Assert.Equal("the connection to the host was lost", (await Assert.ThrowsAsync<IOException>(() => batcher.HasAsync(Id(1), Ct))).Message);
        fail = false;
        Assert.True(await batcher.HasAsync(Id(2), Ct));
    }
}
