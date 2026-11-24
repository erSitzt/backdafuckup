using System.Collections.Concurrent;
using System.Net.WebSockets;
using Backdafuckup.Server.Data;
using Backdafuckup.Storage.Remote;

namespace Backdafuckup.Server.Proxies;

/// <summary>
/// The repository connections of backup proxies (spec 2026-11-24-1246): the agent opens the lanes of a session
/// (<see cref="Storage.Remote.RepositoryCaller"/> once all have arrived); a newer session of the same proxy replaces the
/// older one. Each lane's request is held open until its connection ends.
/// </summary>
public sealed class ProxyRepositoryChannels(ILogger<ProxyRepositoryChannels> logger)
{
    private static readonly TimeSpan GatherTimeout = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<Guid, RepositoryCaller> _callers = new();
    private readonly ConcurrentDictionary<(Guid Proxy, Guid Session), Gathering> _gathering = new();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<RepositoryCaller>> _waiting = new();

    /// <summary>Raised when a proxy's repository connection is up (its repositories are reconciled then).</summary>
    public event Func<Guid, RepositoryCaller, Task>? Connected;

    /// <summary>The proxy's live repository connection, or null.</summary>
    public RepositoryCaller? Caller(Guid proxyId) => _callers.TryGetValue(proxyId, out var caller) && caller.Connected ? caller : null;

    /// <summary>Waits until the proxy's repository connection is up.</summary>
    public async Task<RepositoryCaller> WaitAsync(Guid proxyId, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (Caller(proxyId) is { } caller)
        {
            return caller;
        }

        var waiting = _waiting.GetOrAdd(proxyId, _ => new TaskCompletionSource<RepositoryCaller>(TaskCreationOptions.RunContinuationsAsynchronously));
        if (Caller(proxyId) is { } now)
        {
            return now;
        }

        return await waiting.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One lane of a session, until the session ends.</summary>
    internal async Task RunLaneAsync(ProxyEntity proxy, Guid session, int lane, int lanes, WebSocket socket, CancellationToken cancellationToken)
    {
        if (lanes is < 1 or > 16 || lane < 0 || lane >= lanes)
        {
            await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, "lane numbers out of range", CancellationToken.None).ConfigureAwait(false);
            return;
        }

        var key = (proxy.Id, session);
        var gathering = _gathering.GetOrAdd(key, _ => new Gathering(lanes));
        var complete = gathering.Add(lane, new RepositoryLane(socket));
        RepositoryCaller caller;
        if (complete)
        {
            _gathering.TryRemove(key, out _);
            caller = new RepositoryCaller(gathering.Lanes, $"proxy {proxy.Name}");
            if (_callers.TryGetValue(proxy.Id, out var older))
            {
                _ = older.DisposeAsync().AsTask();
            }

            _callers[proxy.Id] = caller;
            gathering.Done.TrySetResult(caller);
            if (_waiting.TryRemove(proxy.Id, out var waiting))
            {
                waiting.TrySetResult(caller);
            }

            logger.LogInformation("Proxy {Proxy}: repository connection up ({Lanes} lanes).", proxy.Name, lanes);
            if (Connected is { } connected)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await connected(proxy.Id, caller).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        logger.LogWarning(ex, "Proxy {Proxy}: reconciling its repositories failed.", proxy.Name);
                    }
                }, CancellationToken.None);
            }
        }
        else
        {
            try
            {
                caller = await gathering.Done.Task.WaitAsync(GatherTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _gathering.TryRemove(key, out _);
                logger.LogWarning("Proxy {Proxy}: not all {Lanes} lanes of a repository connection arrived within {Seconds} s.", proxy.Name, lanes, GatherTimeout.TotalSeconds);
                foreach (var gathered in gathering.Lanes.OfType<RepositoryLane>())
                {
                    await gathered.DisposeAsync().ConfigureAwait(false);
                }

                return;
            }
        }

        try
        {
            await caller.Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The server stops.
        }

        if (_callers.TryRemove(new KeyValuePair<Guid, RepositoryCaller>(proxy.Id, caller)))
        {
            logger.LogInformation("Proxy {Proxy}: repository connection ended.", proxy.Name);
            await caller.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Ends the proxy's repository connection (the proxy was removed).</summary>
    public async Task DisconnectAsync(Guid proxyId)
    {
        if (_callers.TryRemove(proxyId, out var caller))
        {
            await caller.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class Gathering(int count)
    {
        private readonly RepositoryLane?[] _lanes = new RepositoryLane?[count];
        private int _arrived;

        public TaskCompletionSource<RepositoryCaller> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<RepositoryLane> Lanes => [.. _lanes.OfType<RepositoryLane>()];

        /// <summary>Adds a lane; true when it was the last one.</summary>
        public bool Add(int lane, RepositoryLane connection)
        {
            if (Interlocked.CompareExchange(ref _lanes[lane], connection, null) is not null)
            {
                throw new InvalidOperationException($"Lane {lane} of the repository connection arrived twice.");
            }

            return Interlocked.Increment(ref _arrived) == count;
        }
    }
}
