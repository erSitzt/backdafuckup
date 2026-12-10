using Backdafuckup.Contracts;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Proxies;

/// <summary>
/// <c>/api/connections/{id}/managed-proxies</c>: a vCenter connection's managed proxy VMs (settings, test, list, removal),
/// and <c>/api/managed-proxies/image</c>: the pinned cloud image (state, download now, upload).
/// </summary>
public static class ManagedProxyEndpoints
{
    public static void Map(RouteGroupBuilder connections, IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentNullException.ThrowIfNull(app);
        connections.MapGet("/{id:guid}/managed-proxies", async (Guid id, AppDbContext db, ProxyAgents agents, ManagedProxyBroker broker, ManagedProxyImages images, CancellationToken ct) =>
        {
            var connection = await db.Connections.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);
            return Refusal(connection) ?? Results.Ok(await ListAsync(connection!, db, agents, broker, images, ct));
        }).WithDescription("A vCenter connection's managed proxy VMs: the settings, the VMs with their state, and the cloud image they are made from.");

        connections.MapPut("/{id:guid}/managed-proxies", async (Guid id, ManagedProxySettingsDto request, AppDbContext db, ProxyAgents agents, ManagedProxyBroker broker,
            ManagedProxyImages images, CancellationToken ct) =>
        {
            var connection = await db.Connections.FirstOrDefaultAsync(c => c.Id == id, ct);
            if (Refusal(connection) is { } refused)
            {
                return refused;
            }

            var config = ToCore(request);
            if (config.Problems() is { Count: > 0 } problems)
            {
                return Results.Problem(string.Join(" ", problems), statusCode: StatusCodes.Status400BadRequest);
            }

            connection!.ManagedProxies = config;
            await db.SaveChangesAsync(ct);
            return Results.Ok(await ListAsync(connection, db, agents, broker, images, ct));
        }).WithDescription("Saves a vCenter connection's managed proxy settings. Proxy VMs the new settings no longer want are removed by the cleanup when no run uses them.");

        connections.MapPost("/{id:guid}/managed-proxies/test", async (Guid id, ManagedProxySettingsDto request, AppDbContext db, ConnectionManager manager, CancellationToken ct) =>
        {
            var connection = await db.Connections.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);
            if (Refusal(connection) is { } refused)
            {
                return refused;
            }

            var config = ToCore(request);
            try
            {
                await using var session = await manager.OpenAsync(id, ct);
                if (session is not IManagedProxyPlatform platform)
                {
                    return Results.Problem("This connection cannot deploy proxy VMs.", statusCode: StatusCodes.Status400BadRequest);
                }

                return Results.Ok(new ManagedProxyTestDto(await platform.CheckManagedProxiesAsync(config, ct)));
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidOperationException or TimeoutException or System.Security.Authentication.AuthenticationException)
            {
                return Results.Ok(new ManagedProxyTestDto([.. config.Problems(), $"vCenter {connection!.Address}:{connection.Port}: {ex.Message}"]));
            }
        }).WithDescription("Checks managed proxy settings (not saved) against the vCenter: the placements' objects exist and fit together, and the account has the privileges.");

        connections.MapDelete("/{id:guid}/managed-proxies/{proxyId:guid}", async (Guid id, Guid proxyId, AppDbContext db, ManagedProxyBroker broker, ILogger<ManagedProxyBroker> logger,
            CancellationToken ct) =>
        {
            if (!await db.Proxies.AnyAsync(p => p.Id == proxyId && p.ManagedConnectionId == id, ct))
            {
                return Results.Problem($"Connection {id} has no managed proxy {proxyId}.", statusCode: StatusCodes.Status404NotFound);
            }

            try
            {
                await broker.RemoveAsync(proxyId, new LoggerLog(logger), ct);
                return Results.NoContent();
            }
            catch (ProxyRequestException ex)
            {
                return Results.Problem(ex.Message, statusCode: ex.StatusCode);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidOperationException or TimeoutException)
            {
                return Results.Problem($"The proxy VM could not be removed: {ex.Message}", statusCode: StatusCodes.Status502BadGateway);
            }
        }).WithDescription("Powers off and deletes a managed proxy VM in its vCenter, then its proxy record; refused while a run uses it.");

        var image = app.MapGroup("/api/managed-proxies/image");
        image.MapGet("/", (ManagedProxyImages images) => Results.Ok(ToDto(images.State())))
            .WithDescription("The cloud image of managed proxy VMs: the pinned build, its SHA-512, and whether the server has it.");
        image.MapPost("/download", async (ManagedProxyImages images, ILogger<ManagedProxyImages> logger, CancellationToken ct) =>
        {
            try
            {
                await images.EnsureAsync(new LoggerLog(logger), ct);
                return Results.Ok(ToDto(images.State()));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway);
            }
        }).WithDescription("Downloads and checks the cloud image now (otherwise the first proxy VM does it).");
        image.MapPut("/", async (HttpRequest request, ManagedProxyImages images, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(ToDto(await images.UploadAsync(request.Body, ct)));
            }
            catch (InvalidDataException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
            }
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.DisableRequestSizeLimitAttribute())
            .WithDescription("Uploads the cloud image file (installations without internet access); kept only when its SHA-512 is the pinned build's.");
    }

    internal static ManagedProxyConfig ToCore(ManagedProxySettingsDto dto)
    {
        ArgumentNullException.ThrowIfNull(dto);
        return new ManagedProxyConfig(
            dto.Enabled,
            dto.Lifecycle == ManagedProxyLifecycleDto.PerRun ? ManagedProxyLifecycle.PerRun : ManagedProxyLifecycle.Kept,
            [.. (dto.Placements ?? []).Select(p => new ManagedProxyPlacement(
                p.ComputeResourceId?.Trim() ?? string.Empty, p.DatastoreId?.Trim() ?? string.Empty, p.NetworkId?.Trim() ?? string.Empty,
                new ManagedProxyNetwork(p.Network?.Dhcp ?? true, Clean(p.Network?.Addresses), Blank(p.Network?.Gateway), Clean(p.Network?.DnsServers), Clean(p.Network?.SearchDomains)),
                Blank(p.FolderId), Blank(p.ResourcePoolId)))],
            dto.Cpus, dto.MemoryMb, dto.DiskGb, dto.GraceMinutes, dto.NamePrefix?.Trim() ?? string.Empty, Clean(dto.NtpServers), Clean(dto.SshKeys));
    }

    internal static ManagedProxySettingsDto ToDto(ManagedProxyConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return new ManagedProxySettingsDto(
            config.Enabled,
            config.Lifecycle == ManagedProxyLifecycle.PerRun ? ManagedProxyLifecycleDto.PerRun : ManagedProxyLifecycleDto.Kept,
            [.. config.Placements.Select(p => new ManagedProxyPlacementDto(
                p.ComputeResourceId, p.DatastoreId, p.NetworkId,
                new ManagedProxyNetworkDto(p.Network.Dhcp, p.Network.Addresses, p.Network.Gateway, p.Network.DnsServers, p.Network.SearchDomains), p.FolderId, p.ResourcePoolId))],
            config.Cpus, config.MemoryMb, config.DiskGb, config.GraceMinutes, config.NamePrefix, config.NtpServers, config.SshKeys);
    }

    internal static ManagedProxyImageDto ToDto(ManagedProxyImageState state) =>
        new(state.Version, state.FileName, state.Url.AbsoluteUri, state.Sha512, state.Present, state.Bytes);

    private static async Task<ManagedProxiesDto> ListAsync(
        HypervisorConnection connection, AppDbContext db, ProxyAgents agents, ManagedProxyBroker broker, ManagedProxyImages images, CancellationToken ct)
    {
        var online = agents.Connected().Select(p => p.Id).ToHashSet();
        var proxies = await db.Proxies.AsNoTracking().Where(p => p.ManagedConnectionId == connection.Id).OrderBy(p => p.CreatedUtc).ToListAsync(ct);
        return new ManagedProxiesDto(
            connection.ManagedProxies is { } config ? ToDto(config) : null,
            [.. proxies.Select(p => new ManagedProxyVmDto(
                p.Id, p.Name, p.ManagedState ?? string.Empty, online.Contains(p.Id), p.ManagedComputeResourceId, p.ManagedVmId, p.ManagedAddress, p.ManagedImageVersion,
                p.CreatedUtc, p.ManagedLastUsedUtc, broker.Leases(p.Id), p.ManagedError))],
            ToDto(images.State()));
    }

    private static IResult? Refusal(HypervisorConnection? connection) => connection switch
    {
        null => Results.NotFound(),
        { Kind: not HypervisorKind.VSphere } => Results.Problem("Managed proxy VMs exist only for vCenter connections.", statusCode: StatusCodes.Status400BadRequest),
        _ => null,
    };

    private static List<string>? Clean(IReadOnlyList<string>? values) =>
        values is null ? null : [.. values.Select(v => v?.Trim() ?? string.Empty).Where(v => v.Length > 0)];

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>A log for requests from the console: lines go to the server log.</summary>
    internal sealed class LoggerLog(ILogger logger) : IOperationLog
    {
        public void Write(LogSeverity severity, string message, string? key = null) =>
            logger.Log(severity switch { LogSeverity.Error => LogLevel.Error, LogSeverity.Warning => LogLevel.Warning, _ => LogLevel.Information }, "{Message}", message);
    }
}
