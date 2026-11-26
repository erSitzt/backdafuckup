namespace Backdafuckup.Core.Repository;

/// <summary>
/// Keeps a transfer at or below a rate (MB/s, 1 MB = 10^6 bytes) over its whole run: after each piece it waits until the
/// bytes so far are due. Null: no limit. Shared by everything one session copies, so the limit holds for the session.
/// </summary>
public sealed class TransferThrottle(int? megabytesPerSecond, TimeProvider time)
{
    private readonly long _started = time.GetTimestamp();
    private long _bytes;

    public int? MegabytesPerSecond => megabytesPerSecond;

    public async Task WaitAsync(long bytes, CancellationToken cancellationToken)
    {
        if (megabytesPerSecond is not { } rate || rate <= 0)
        {
            return;
        }

        var total = Interlocked.Add(ref _bytes, bytes);
        var due = TimeSpan.FromSeconds(total / (rate * 1_000_000.0));
        var elapsed = time.GetElapsedTime(_started);
        if (due > elapsed)
        {
            await Task.Delay(due - elapsed, time, cancellationToken).ConfigureAwait(false);
        }
    }
}
