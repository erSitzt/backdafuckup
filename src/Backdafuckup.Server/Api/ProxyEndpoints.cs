using System.Net.WebSockets;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Proxies;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Api;

/// <summary>Backup proxies: the console's management, and the agent's enrollment, control connection and tunnels.</summary>
public static class ProxyEndpoints
{
    public static void MapProxyEndpoints(this IEndpointRouteBuilder app)
    {
        var proxies = app.MapGroup("/api/proxies");
        proxies.MapGet("/", (ProxyAgents agents, CancellationToken ct) => Run(async () => Results.Ok(await agents.ListAsync(ct))));
        proxies.MapPost("/", (CreateProxyDto request, ProxyAgents agents, CancellationToken ct) => Run(async () => Results.Ok(await agents.CreateAsync(request.Name, ct))))
            .WithDescription("Creates a proxy and its one-time install token (24 hours); the answer's command enrolls the agent on the proxy machine.");
        proxies.MapPost("/{id:guid}/renew", (Guid id, ProxyAgents agents, CancellationToken ct) => Run(async () => Results.Ok(await agents.RenewInstallAsync(id, ct))))
            .WithDescription("A new install token; the proxy's current key stops working until it enrolls again.");
        proxies.MapGet("/package", (ProxyPackage package) =>
        {
            var directory = package.Directory;
            var files = ProxyPackage.Files.Select(name => new FileInfo(Path.Combine(directory, name))).Where(f => f.Exists).Select(f => new ProxyPackageFileDto(f.Name, f.Length)).ToList();
            return Results.Ok(new ProxyPackageDto(files.Count == 0 ? null : package.Version, files));
        }).WithDescription("The proxy agent this server offers: version and files (linux-x64 binary and systemd unit).");
        proxies.MapGet("/package/{name}", (string name, ProxyPackage package) =>
            ProxyPackage.Files.Contains(name) && Path.Combine(package.Directory, name) is var path && File.Exists(path)
                ? Results.File(path, "application/octet-stream", name)
                : Results.NotFound()).WithDescription("Downloads a file of the proxy agent package.");
        proxies.MapDelete("/{id:guid}", (Guid id, ProxyAgents agents, ManagedProxyBroker managed, AppDbContext db, ILogger<ManagedProxyBroker> logger, CancellationToken ct) => Run(async () =>
        {
            // A managed proxy VM goes with its VM; the broker refuses while a run uses it.
            if (await db.Proxies.AnyAsync(p => p.Id == id && p.ManagedConnectionId != null, ct))
            {
                await managed.RemoveAsync(id, new ManagedProxyEndpoints.LoggerLog(logger), ct);
            }
            else
            {
                await agents.DeleteAsync(id, ct);
            }

            return Results.NoContent();
        })).WithDescription("Removes a proxy; a managed proxy VM is powered off and deleted in its vCenter first.");

        proxies.MapPut("/{id:guid}/tape", (Guid id, SetProxyTapeDto request, ProxyAgents agents, CancellationToken ct) =>
            Run(async () => Results.Ok(await agents.SetTapeAsync(id, request.Enabled, ct))))
            .WithDescription("Turns tape on or off for a proxy. On: its agent opens a tape channel and the proxy is a tape host (Tape → Add library); no tape device is " +
                             "touched until the host is scanned or a library uses it. Off: refused while libraries use the proxy.");

        proxies.MapPut("/{id:guid}/repository-disks", (Guid id, SetProxyRepositoryDisksDto request, ProxyAgents agents, CancellationToken ct) =>
            Run(async () => Results.Ok(await agents.SetRepositoryDisksAsync(id, request.Enabled, ct))))
            .WithDescription("Lets a proxy prepare repository disks (log in to a target you name, partition, format and mount a blank LUN of it), or not. Off by default.");
        proxies.MapPost("/{id:guid}/tape/iscsi/discover", (Guid id, ProxyTapeIscsiDiscoverDto request, ProxyAgents agents, CancellationToken ct) =>
            Run(async () => Results.Ok(await agents.DiscoverTapeIscsiAsync(id, request.Portal, ct))))
            .WithDescription("Lists the targets an iSCSI tape library (a VTL, an iSCSI bridge) publishes at the portal, as the proxy sees them, with whether it is logged in to each and does so at boot. Tape must be on for the proxy.");
        proxies.MapPost("/{id:guid}/tape/iscsi/connect", (Guid id, ProxyTapeIscsiDto request, ProxyAgents agents, CancellationToken ct) =>
            Run(async () => Results.Ok(await agents.TapeIscsiAsync(id, request, connect: true, ct))))
            .WithDescription("Has the proxy log in to these targets of an iSCSI tape library, also at boot (dryRun: only the commands). Its changer and drives then show up when the proxy is scanned as a tape host. Linux proxies.");
        proxies.MapPost("/{id:guid}/tape/iscsi/disconnect", (Guid id, ProxyTapeIscsiDto request, ProxyAgents agents, CancellationToken ct) =>
            Run(async () => Results.Ok(await agents.TapeIscsiAsync(id, request, connect: false, ct))))
            .WithDescription("Has the proxy log out of these targets and no longer log in at boot (dryRun: only the commands); refused while the server has tape devices of the proxy open.");
        proxies.MapPost("/{id:guid}/restart", (Guid id, ProxyAgents agents, CancellationToken ct) => Run(async () => Results.Ok(await agents.RestartAsync(id, ct))))
            .WithDescription("Restarts the proxy's agent (its service starts it again, and it reports itself afresh); refused while sessions have disks open on it, a repository on it is in use or a tape drive on it is busy.");
        proxies.MapPut("/{id:guid}/automatic", (Guid id, SetProxyAutomaticDto request, ProxyAgents agents, CancellationToken ct) =>
            Run(async () => Results.Ok(await agents.SetAutomaticAsync(id, request.ExcludeFromAutomatic, ct))))
            .WithDescription("Leaves a proxy out of automatic proxy selection (excludeFromAutomatic: true), or lets it be picked again. Left out, it reads sources and moves " +
                             "data only for jobs that name it in their proxy list; repositories and tape it holds are served as before.");
        proxies.MapGet("/{id:guid}/repository-disks", (Guid id, ProxyAgents agents, CancellationToken ct) => Run(async () => Results.Ok(await agents.ListDisksAsync(id, ct))))
            .WithDescription("The proxy's repository disks and their state now, as its agent sees them.");
        proxies.MapPost("/{id:guid}/repository-disks/scan", (Guid id, ScanProxyDisksDto request, ProxyAgents agents, CancellationToken ct) =>
            Run(async () => Results.Ok(await agents.ScanDisksAsync(id, request, ct))))
            .WithDescription("Logs the proxy in to the target and lists its LUNs; each says why it cannot become a repository disk (signature, partitions, in use, not blank).");
        proxies.MapPost("/{id:guid}/repository-disks", (Guid id, PrepareProxyDiskDto request, ProxyAgents agents, CancellationToken ct) =>
            Run(async () => Results.Ok(await agents.PrepareDiskAsync(id, request, ct))))
            .WithDescription("Makes a blank LUN a repository disk on the proxy (iSCSI login at boot, GPT, XFS, mount), or with dryRun only lists the commands. " +
                             "Needs the last 6 characters of the LUN's serial; the agent checks the LUN again before writing and restarts afterwards.");

        proxies.MapPost("/{id:guid}/repository-disks/{name}/remove", (Guid id, string name, RemoveProxyDiskDto request, ProxyAgents agents, CancellationToken ct) =>
                Run(async () => Results.Ok(await agents.RemoveDiskAsync(id, name, request, ct))))
            .WithDescription("Takes a repository disk out of use on the proxy (unmounted, not mounted at boot, out of its registry; the target's session ends when no " +
                             "other disk uses it), or with dryRun only lists how. Refused while a repository lies on it; needs the disk's name to confirm. The data stays on the LUN.");

        // The agent's side: like the other agents' interfaces these ignore the user sign-in; the agent proves itself.
        var accept = new WebSocketAcceptContext { KeepAliveInterval = TimeSpan.FromSeconds(20), KeepAliveTimeout = TimeSpan.FromSeconds(60) };
        app.MapPost("/" + Proxy.ProxyAgentProtocol.EnrollPath, (EnrollProxyRequestDto request, ProxyAgents agents, HttpContext http, CancellationToken ct) =>
            Run(async () => Results.Ok(await agents.EnrollAsync(request, Remote(http), ct)))).AllowAnonymous().ExcludeFromDescription();

        app.MapGet("/api/agent/proxies/{id:guid}/control", async (Guid id, ProxyAgents agents, IHostApplicationLifetime lifetime, HttpContext http, CancellationToken ct) =>
        {
            if (!http.WebSockets.IsWebSocketRequest)
            {
                return Results.Problem("The control connection of a proxy is a WebSocket.", statusCode: StatusCodes.Status400BadRequest);
            }

            if (await agents.AuthenticateAsync(id, http.Request.Headers.Authorization, ct) is not { } proxy)
            {
                return Results.Problem($"There is no proxy {id}, or its key does not match (enrolled again elsewhere? renew its install token).", statusCode: StatusCodes.Status401Unauthorized);
            }

            using var socket = await http.WebSockets.AcceptWebSocketAsync(accept);
            await Agents.AgentSocketShutdown.RunAsync(socket, lifetime, ct, token => agents.RunControlAsync(proxy, socket, Remote(http), token, Addresses(http)));
            return Results.Empty;
        }).AllowAnonymous().ExcludeFromDescription();

        // A lane of a proxy's repository connection (spec 2026-11-24-1246).
        app.MapGet("/" + "api/agent/proxies/{id:guid}/repository", async (Guid id, Guid session, int lane, int lanes, ProxyAgents agents, ProxyRepositoryChannels channels,
            IHostApplicationLifetime lifetime, HttpContext http, CancellationToken ct) =>
        {
            if (!http.WebSockets.IsWebSocketRequest)
            {
                return Results.Problem("A lane of a proxy's repository connection is a WebSocket.", statusCode: StatusCodes.Status400BadRequest);
            }

            if (await agents.AuthenticateAsync(id, http.Request.Headers.Authorization, ct) is not { } proxy)
            {
                return Results.Problem($"There is no proxy {id}, or its key does not match.", statusCode: StatusCodes.Status401Unauthorized);
            }

            using var socket = await http.WebSockets.AcceptWebSocketAsync(accept);
            await Agents.AgentSocketShutdown.RunAsync(socket, lifetime, ct, token => channels.RunLaneAsync(proxy, session, lane, lanes, socket, token));
            return Results.Empty;
        }).AllowAnonymous().ExcludeFromDescription();

        // The tape channel (tape agent protocol) of a proxy with tape on.
        app.MapGet("/" + "api/agent/proxies/{id:guid}/tape", async (Guid id, ProxyAgents agents, Tape.ProxyTapeChannels channels, IHostApplicationLifetime lifetime, HttpContext http, CancellationToken ct) =>
        {
            if (!http.WebSockets.IsWebSocketRequest)
            {
                return Results.Problem("The tape channel of a proxy is a WebSocket.", statusCode: StatusCodes.Status400BadRequest);
            }

            if (await agents.AuthenticateAsync(id, http.Request.Headers.Authorization, ct) is not { } proxy)
            {
                return Results.Problem($"There is no proxy {id}, or its key does not match.", statusCode: StatusCodes.Status401Unauthorized);
            }

            if (!proxy.TapeEnabled)
            {
                return Results.Problem($"Tape is off for proxy {proxy.Name} (Backup Proxies → the proxy → Tape devices).", statusCode: StatusCodes.Status409Conflict);
            }

            using var socket = await http.WebSockets.AcceptWebSocketAsync(accept);
            await Agents.AgentSocketShutdown.RunAsync(socket, lifetime, ct, token => channels.RunAsync(proxy, socket, Remote(http), token));
            return Results.Empty;
        }).AllowAnonymous().ExcludeFromDescription();

        // The installer (curl … | sudo bash) and the program it downloads, for the install token in the Authorization header.
        app.MapGet("/api/agent/proxies/{id:guid}/" + ProxyInstallScript.ScriptName, async (Guid id, ProxyAgents agents, HttpContext http, CancellationToken ct) =>
        {
            try
            {
                return Results.Text(await agents.InstallScriptAsync(id, http.Request.Headers.Authorization, ct), "text/x-shellscript; charset=utf-8");
            }
            catch (ProxyRequestException ex)
            {
                // A script that says why: the one-liner pipes the answer into bash, whatever its status.
                return Results.Text(ProxyInstallScript.Refusal(ex.Message), "text/x-shellscript; charset=utf-8", statusCode: ex.StatusCode);
            }
        }).AllowAnonymous().ExcludeFromDescription();
        app.MapGet("/api/agent/proxies/{id:guid}/" + ProxyWindowsInstall.ScriptName, async (Guid id, ProxyAgents agents, HttpContext http, CancellationToken ct) =>
        {
            try
            {
                return Results.Text(await agents.WindowsInstallScriptAsync(id, http.Request.Headers.Authorization, ct), "text/plain; charset=utf-8");
            }
            catch (ProxyRequestException ex)
            {
                // A script that throws why: the one-liner runs whatever comes, whatever its status.
                return Results.Text(ProxyWindowsInstall.Refusal(ex.Message), "text/plain; charset=utf-8", statusCode: ex.StatusCode);
            }
        }).AllowAnonymous().ExcludeFromDescription();
        app.MapGet("/api/agent/proxies/{id:guid}/install/{file}", (Guid id, string file, ProxyAgents agents, ProxyPackage package, HttpContext http, CancellationToken ct) => Run(async () =>
        {
            if (PlatformOf(file) is not { } platform)
            {
                return Results.NotFound();
            }

            await agents.CheckInstallTokenAsync(id, http.Request.Headers.Authorization, ct);
            return package.Program(platform) is { } program
                ? Results.File(program.Path, "application/octet-stream", file)
                : Results.Problem($"This server has no proxy agent package for {platform} ({file} is missing in {package.Directory}).", statusCode: StatusCodes.Status404NotFound);
        })).AllowAnonymous().ExcludeFromDescription();

        // The program file for the agent's self-update, for an enrolled agent only.
        app.MapGet("/api/agent/proxies/{id:guid}/package/{file}", async (Guid id, string file, ProxyAgents agents, ProxyPackage package, HttpContext http, CancellationToken ct) =>
        {
            if (PlatformOf(file) is not { } platform)
            {
                return Results.NotFound();
            }

            if (await agents.AuthenticateAsync(id, http.Request.Headers.Authorization, ct) is null)
            {
                return Results.Problem($"There is no proxy {id}, or its key does not match.", statusCode: StatusCodes.Status401Unauthorized);
            }

            return package.Program(platform) is { } program
                ? Results.File(program.Path, "application/octet-stream", file)
                : Results.Problem($"This server has no proxy agent package for {platform}.", statusCode: StatusCodes.Status404NotFound);
        }).AllowAnonymous().ExcludeFromDescription();

        app.MapGet("/api/agent/proxies/{id:guid}/tunnel/{stream:guid}", async (Guid id, Guid stream, ProxyAgents agents, HttpContext http, CancellationToken ct) =>
        {
            if (!http.WebSockets.IsWebSocketRequest)
            {
                return Results.Problem("A proxy's tunnel is a WebSocket.", statusCode: StatusCodes.Status400BadRequest);
            }

            if (!agents.TryClaimTunnel(id, stream, http.Request.Headers.Authorization, out var pending))
            {
                return Results.Problem($"No tunnel {stream} is expected from proxy {id}, or its token does not match.", statusCode: StatusCodes.Status401Unauthorized);
            }

            using var socket = await http.WebSockets.AcceptWebSocketAsync(accept);
            var tunnel = new TunnelStream(WebSocketStream.Create(socket, WebSocketMessageType.Binary, ownsWebSocket: false));
            if (!pending.Socket.TrySetResult(tunnel))
            {
                await tunnel.DisposeAsync();
                return Results.Empty;
            }

            try
            {
                await tunnel.Closed.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                // The request ended (server stopping, or the proxy closed it).
            }

            // The proxy's end learns that the tunnel is over (a host agent that reads from it waits for that).
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var closing = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, closing.Token);
                }
                catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException or IOException)
                {
                    // Gone already.
                }
            }

            return Results.Empty;
        }).AllowAnonymous().ExcludeFromDescription();
    }

    /// <summary>The proxy's address and this server's on the connection (IPv4 when mapped).</summary>
    private static (string? Proxy, string? Server) Addresses(HttpContext http)
    {
        static string? Plain(System.Net.IPAddress? address) => (address is { IsIPv4MappedToIPv6: true } ? address.MapToIPv4() : address)?.ToString();
        return (Plain(http.Connection.RemoteIpAddress), Plain(http.Connection.LocalIpAddress));
    }

    private static string Remote(HttpContext http)
    {
        var address = http.Connection.RemoteIpAddress is { IsIPv4MappedToIPv6: true } mapped ? mapped.MapToIPv4() : http.Connection.RemoteIpAddress;
        return $"{address}:{http.Connection.RemotePort}";
    }

    /// <summary>The platform whose program a file name is: the Linux or the Windows program, nothing else.</summary>
    private static string? PlatformOf(string file) =>
        file == Proxy.ProxySelfUpdate.ProgramName ? Core.Proxies.ProxyPlatforms.Linux
        : file == Proxy.ProxySelfUpdate.WindowsProgramName ? Core.Proxies.ProxyPlatforms.Windows
        : null;

    private static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (ProxyRequestException ex)
        {
            return Results.Problem(ex.Message, statusCode: ex.StatusCode);
        }
    }
}
