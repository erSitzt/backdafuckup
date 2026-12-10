using System.Net.WebSockets;
using Backdafuckup.Storage.Remote;

namespace Backdafuckup.Proxy;

/// <summary>
/// The proxy's repository role (spec 2026-11-24-1246): while the server says the proxy holds repositories, it keeps a
/// repository connection to the server (<see cref="Lanes"/> WebSockets of one session) and serves the repositories on
/// this machine through its <see cref="RepositoryHost"/>, their only owner. A lost lane ends the session (what it held is
/// dropped) and a new one is opened after a pause.
/// </summary>
/// <param name="connect">Opens lane <c>i</c> of session <c>s</c> (the server groups lanes by session).</param>
/// <param name="openDataPort">Opens the data port for other proxies (stage 5) while the proxy holds repositories; null: none.</param>
public sealed class ProxyRepositoryRole(
    RepositoryHost host, Func<Guid, int, int, CancellationToken, Task<WebSocket>> connect, Action<string> log, Func<RepositoryHost, Task<ProxyDataPort>>? openDataPort = null)
    : IAsyncDisposable
{
    private ProxyDataPort? _data;

    /// <summary>Parallel WebSockets of a repository connection.</summary>
    public const int Lanes = 4;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationTokenSource? _stop;
    private Task? _running;

    public RepositoryHost Host => host;

    /// <summary>Whether the repository connection is meant to be up.</summary>
    public bool On => _running is not null;

    /// <summary>Whether a repository is in use (an agent update waits).</summary>
    public bool Busy => host.Busy;

    public TimeSpan MaxPause { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Whether it can open a data port for other proxies.</summary>
    public bool CanListen => openDataPort is not null;

    /// <summary>The data port, while open.</summary>
    public ProxyDataPort? DataPort => _data;

    /// <summary>
    /// Turns the repository connection on or off, as the server says (repeated calls change nothing), and the data port
    /// with it while <paramref name="listen"/> (the proxy holds repositories).
    /// </summary>
    public async Task SetAsync(bool enabled, bool listen = false)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (enabled && listen && _data is null && openDataPort is not null)
            {
                try
                {
                    _data = await openDataPort(host).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is System.Net.Sockets.SocketException or IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    log($"Repositories: the data port for other proxies cannot be opened ({ex.Message}); their disks are sent through the server.");
                }
            }
            else if ((!enabled || !listen) && _data is not null)
            {
                await _data.DisposeAsync().ConfigureAwait(false);
                _data = null;
            }

            if (enabled && _running is null)
            {
                _stop = new CancellationTokenSource();
                var token = _stop.Token;
                _running = Task.Run(() => RunAsync(token), CancellationToken.None);
                log("Repositories: connection to the server opened.");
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
                log("Repositories: connection to the server closed.");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var pause = TimeSpan.FromSeconds(1);
        while (!cancellationToken.IsCancellationRequested)
        {
            var session = Guid.NewGuid();
            var lanes = new List<RepositoryLane>();
            try
            {
                for (var i = 0; i < Lanes; i++)
                {
                    lanes.Add(new RepositoryLane(await connect(session, i, Lanes, cancellationToken).ConfigureAwait(false)));
                }

                pause = TimeSpan.FromSeconds(1);
                await host.ServeAsync(lanes, cancellationToken).ConfigureAwait(false);
                lanes.Clear(); // disposed by the host
                log("Repositories: the server ended the connection; connecting again.");
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                return; // stopping: a connection cut off half-way may fail in any way
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or HttpRequestException or InvalidDataException or OperationCanceledException)
            {
                log($"Repositories: the connection to the server failed ({ex.Message}); again in {pause.TotalSeconds:0} s.");
            }
            finally
            {
                foreach (var lane in lanes)
                {
                    await lane.DisposeAsync().ConfigureAwait(false);
                }
            }

            try
            {
                await Task.Delay(pause, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            pause = TimeSpan.FromSeconds(Math.Min(MaxPause.TotalSeconds, pause.TotalSeconds * 2));
        }
    }

    public async ValueTask DisposeAsync()
    {
        await SetAsync(false).ConfigureAwait(false);
        await host.DisposeAsync().ConfigureAwait(false);
        _gate.Dispose();
    }
}
