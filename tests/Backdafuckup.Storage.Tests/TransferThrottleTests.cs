using Backdafuckup.Core.Repository;
using Microsoft.Extensions.Time.Testing;

namespace Backdafuckup.Storage.Tests;

public sealed class TransferThrottleTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_transfer_waits_until_its_bytes_are_due_at_the_rate()
    {
        var time = new FakeTimeProvider();
        var throttle = new TransferThrottle(2, time);

        // 1 MB at 2 MB/s: due after half a second.
        var first = throttle.WaitAsync(1_000_000, Ct);
        Assert.False(first.IsCompleted);
        time.Advance(TimeSpan.FromMilliseconds(400));
        Assert.False(first.IsCompleted);
        time.Advance(TimeSpan.FromMilliseconds(100));
        await first;

        // The rate holds over the whole run: 3 MB in all are due at 1.5 s.
        var second = throttle.WaitAsync(2_000_000, Ct);
        time.Advance(TimeSpan.FromMilliseconds(900));
        Assert.False(second.IsCompleted);
        time.Advance(TimeSpan.FromMilliseconds(100));
        await second;
    }

    [Fact]
    public async Task Without_a_rate_nothing_waits()
    {
        var throttle = new TransferThrottle(null, new FakeTimeProvider());
        Assert.True(throttle.WaitAsync(long.MaxValue / 4, Ct).IsCompleted);
        await throttle.WaitAsync(1, Ct);
    }
}
