using System.Collections.Concurrent;
using System.Net.WebSockets;
using Backdafuckup.Server.Data;
using Backdafuckup.Tape.Agent;

namespace Backdafuckup.Server.Tape;

/// <summary>
/// The tape channels of backup proxies with tape on: the tape agent protocol over the proxy's key (the agent opens it when
/// the server tells it tape is on). A connected channel makes the proxy a tape host like a tape agent; a newer channel of
/// the same proxy replaces the older one, and turning tape off closes it.
/// </summary>
public sealed class ProxyTapeChannels(ILogger<ProxyTapeChannels> logger)
{
    private static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<Guid, Channel> _channels = new();

    public TapeAgentConnection? Connection(Guid proxyId) => _channels.TryGetValue(proxyId, out var channel) ? channel.Connection : null;

    /// <summary>Closes the proxy's channel (tape turned off, or the proxy removed).</summary>
    public void Disconnect(Guid proxyId)
    {
        if (_channels.TryGetValue(proxyId, out var channel))
        {
            try
            {
                channel.Stop.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // It ended meanwhile.
            }
        }
    }

    /// <summary>The proxy's tape channel, until it closes.</summary>
    internal async Task RunAsync(ProxyEntity proxy, WebSocket socket, string remote, CancellationToken cancellationToken)
    {
        (TapeAgentMessage Header, byte[] Data)? hello;
        try
        {
            using var first = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            first.CancelAfter(HelloTimeout);
            hello = await TapeAgentProtocol.ReceiveAsync(socket, first.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or InvalidDataException or System.Text.Json.JsonException)
        {
            logger.LogWarning("Proxy {Proxy} from {Remote}: its tape channel sent no valid hello: {Error}", proxy.Name, remote, ex.Message);
            return;
        }

        if (hello is not { Header: { Type: TapeAgentMessageTypes.Hello } header } || header.Protocol is < TapeAgentProtocol.OldestVersion or > TapeAgentProtocol.Version)
        {
            var reason = hello is { Header.Type: TapeAgentMessageTypes.Hello }
                ? $"tape protocol {hello.Value.Header.Protocol} is not between {TapeAgentProtocol.OldestVersion} and {TapeAgentProtocol.Version}: update the proxy agent"
                : "a hello comes first";
            await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, reason, CancellationToken.None).ConfigureAwait(false);
            logger.LogWarning("Proxy {Proxy} from {Remote}: tape channel refused: {Reason}.", proxy.Name, remote, reason);
            return;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var channel = new Channel(new TapeAgentConnection(socket, $"proxy {proxy.Name}", header), stop);
        if (_channels.TryGetValue(proxy.Id, out var older))
        {
            await older.Stop.CancelAsync().ConfigureAwait(false);
        }

        _channels[proxy.Id] = channel;
        logger.LogInformation("Proxy {Proxy}: tape channel connected from {Remote} (host {Host}, version {Version}).", proxy.Name, remote, header.HostName, header.AgentVersion);
        try
        {
            await channel.Connection.RunAsync(stop.Token).ConfigureAwait(false);
        }
        finally
        {
            _channels.TryRemove(new KeyValuePair<Guid, Channel>(proxy.Id, channel));
            logger.LogInformation("Proxy {Proxy}: tape channel ({Remote}) closed.", proxy.Name, remote);
        }
    }

    private sealed record Channel(TapeAgentConnection Connection, CancellationTokenSource Stop);
}
