using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Backdafuckup.Tape.Devices;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Tape;

/// <summary>The hosts tape devices can be attached to: this server, every tape agent, and every backup proxy with tape on.</summary>
public sealed class TapeHosts(ITapeHost local, TapeAgents agents, ProxyTapeChannels proxies, IDbContextFactory<AppDbContext> dbFactory)
{
    public async Task<IReadOnlyList<TapeHostDto>> ListAsync(CancellationToken cancellationToken)
    {
        var result = new List<TapeHostDto> { new(TapeHostIds.Local, local.Name, true) };
        foreach (var agent in await agents.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(new TapeHostDto(TapeHostIds.Agent(agent.Id), $"tape agent {agent.Name}", agent.Online));
        }

        foreach (var proxy in await TapeProxiesAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(new TapeHostDto(TapeHostIds.Proxy(proxy.Id), $"proxy {proxy.Name}", proxies.Connection(proxy.Id) is not null));
        }

        return result;
    }

    /// <summary>The host; an agent that is not connected fails with a message that says since when and from where it was last seen.</summary>
    public async Task<ITapeHost> GetAsync(string id, CancellationToken cancellationToken)
    {
        if (id == TapeHostIds.Local)
        {
            return local;
        }

        if (TapeHostIds.ProxyOf(id) is { } proxyId)
        {
            var proxy = (await TapeProxiesAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(p => p.Id == proxyId)
                ?? throw new TapeRequestException($"There is no proxy {proxyId} with tape on (Backup Proxies → the proxy → Tape devices).", StatusCodes.Status404NotFound);
            return proxies.Connection(proxyId) ?? throw new IOException(
                $"The tape channel of proxy {proxy.Name} is not connected" +
                (proxy.LastSeenUtc is { } proxySeen ? $" (the proxy was last seen {proxySeen.UtcDateTime.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)} UTC)" : string.Empty) +
                $". Is the proxy online, and is its agent new enough for tape (it updates itself)?");
        }

        if (!Guid.TryParse(id, out var agentId) || await agents.FindAsync(agentId, cancellationToken).ConfigureAwait(false) is not { } agent)
        {
            throw new TapeRequestException($"There is no tape host '{id}': it is this server ('{TapeHostIds.Local}'), a tape agent's id, or proxy:<id> of a proxy with tape on.", StatusCodes.Status404NotFound);
        }

        return agents.Connection(agentId) ?? throw new IOException(
            $"The tape agent {agent.Name} is not connected" +
            (agent.LastSeenUtc is { } seen ? $" (last seen {seen.UtcDateTime.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)} UTC from {agent.LastAddress ?? "an unknown address"})" : " (it has never connected)") +
            $". Is the service backdafuckup-tape-agent running on {agent.HostName ?? "its host"}, and does it reach this server?");
    }

    private async Task<List<ProxyEntity>> TapeProxiesAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Proxies.AsNoTracking().Where(p => p.TapeEnabled).OrderBy(p => p.Name).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Host names for messages and the console, by host id.</summary>
    public async Task<IReadOnlyDictionary<string, string>> NamesAsync(CancellationToken cancellationToken) =>
        (await ListAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(h => h.Id, h => h.Name, StringComparer.Ordinal);
}

/// <summary>A request that cannot be done as asked; the message says why, for the console.</summary>
public sealed class TapeRequestException(string message, int statusCode = StatusCodes.Status400BadRequest) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>A tape action without a session writes to the server log.</summary>
public sealed class TapeLoggerLog(ILogger logger) : Core.Operations.IOperationLog
{
    public void Write(Core.Operations.LogSeverity severity, string message, string? key = null) =>
        logger.Log(severity == Core.Operations.LogSeverity.Error ? LogLevel.Error : severity == Core.Operations.LogSeverity.Warning ? LogLevel.Warning : LogLevel.Information, "{Message}", message);
}
