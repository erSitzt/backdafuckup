using Backdafuckup.Nbd;

namespace Backdafuckup.Proxy.HyperV;

/// <summary>The restore point's disk over an NBD connection the backup server serves on a tunnel of this agent.</summary>
public sealed class NbdInstantBase(NbdClient client, IAsyncDisposable? tunnel) : IInstantBase
{
    public long Size => client.Size;

    public bool Usable => !client.IsFaulted;

    public ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken) => client.ReadAsync(offset, destination, cancellationToken);

    /// <summary>How long ending the connection may take before its tunnel is cut (the server may be gone without a word).</summary>
    internal static TimeSpan DisposeWait { get; set; } = TimeSpan.FromSeconds(10);

    public async ValueTask DisposeAsync()
    {
        var disposing = client.DisposeAsync().AsTask();
        try
        {
            await disposing.WaitAsync(DisposeWait).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The client waits for its reader, which waits for the server: cutting the tunnel ends both.
            (tunnel as System.Net.WebSockets.WebSocketStream)?.WebSocket.Abort();
        }

        if (tunnel is not null)
        {
            await tunnel.DisposeAsync().ConfigureAwait(false);
        }
    }
}
