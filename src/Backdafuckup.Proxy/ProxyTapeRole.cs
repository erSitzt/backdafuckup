using System.Net.WebSockets;
using Backdafuckup.Tape.Agent;
using Backdafuckup.Tape.Devices;

namespace Backdafuckup.Proxy;

/// <summary>
/// The proxy's tape role: while the server has tape on for the proxy, a tape channel (the tape agent protocol over the
/// proxy's key) serves the machine's tape drives and changers. It reports no devices when it connects: a tape device is
/// only touched when the server scans the host or a library uses it. Off, the channel closes and any device it opened.
/// </summary>
public sealed class ProxyTapeRole(ITapeHost host, Func<CancellationToken, Task<WebSocket>> connect, string server, string agentVersion, Action<string> log) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationTokenSource? _stop;
    private Task? _running;

    /// <summary>Whether the tape channel is meant to be up.</summary>
    public bool On => _running is not null;

    /// <summary>Longest pause between connection attempts (tests shorten it).</summary>
    public TimeSpan MaxPause { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Where the devices opened for the server are registered for the repository host (tape on the proxy); null: nowhere.</summary>
    public LocalTapeDevices? Local { get; init; }

    /// <summary>Turns the role on or off, as the server says (repeated calls change nothing).</summary>
    public async Task SetAsync(bool enabled)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (enabled && _running is null)
            {
                _stop = new CancellationTokenSource();
                var client = new TapeAgentClient(host, connect, server, agentVersion, log) { DiscoverOnHello = false, MaxPause = MaxPause, Local = Local };
                var token = _stop.Token;
                _running = Task.Run(() => client.RunAsync(token), CancellationToken.None);
                log("Tape is on for this proxy: tape channel opened (devices are touched only when the server scans or uses them).");
            }
            else if (!enabled && _running is not null)
            {
                await _stop!.CancelAsync().ConfigureAwait(false);
                try
                {
                    await _running.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Stopped.
                }

                _stop.Dispose();
                (_stop, _running) = (null, null);
                log("Tape is off for this proxy: tape channel closed.");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await SetAsync(false).ConfigureAwait(false);
        _gate.Dispose();
    }
}
