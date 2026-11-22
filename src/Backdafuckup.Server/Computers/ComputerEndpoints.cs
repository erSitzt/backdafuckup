using Backdafuckup.Agent.Protocol;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Agents;
using Backdafuckup.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Computers;

/// <summary>The console's view of the computers: list, add an agent by hand, the built-in connection for jobs.</summary>
public static class ComputerEndpoints
{
    public static void MapComputerEndpoints(this IEndpointRouteBuilder app)
    {
        var computers = app.MapGroup("/api/computers");

        computers.MapGet("/", async (AppDbContext db, AgentService agents, AgentRegistry registry, CancellationToken ct) =>
        {
            var rows = await db.Computers.AsNoTracking().OrderBy(c => c.Name).ToListAsync(ct);
            var agentIds = rows.Where(r => r.AgentId is not null).Select(r => r.AgentId!.Value).ToList();
            var agentRows = await db.Agents.AsNoTracking().Where(a => agentIds.Contains(a.Id)).ToDictionaryAsync(a => a.Id, ct);
            var nativeIds = rows.Select(r => r.NativeId).ToList();
            var lastBackups = await db.RestorePoints.AsNoTracking()
                .Where(r => nativeIds.Contains(r.VmNativeId) && r.State == RestorePointState.Available)
                .GroupBy(r => r.VmNativeId).Select(g => new { g.Key, Last = g.Max(r => r.CreatedUtc) }).ToDictionaryAsync(g => g.Key, g => g.Last, ct);
            return Results.Ok(rows.Select(c =>
            {
                var agent = c.AgentId is { } id && agentRows.TryGetValue(id, out var a) ? a : null;
                return new ComputerDto(
                    c.Id, c.NativeId, c.Name, c.OsName, c.ProductType, c.Manufacturer, c.Model, c.Origin, c.AgentId, agent?.AgentVersion,
                    agent is not null && agents.IsOnline(agent.Id), agent?.LastContactUtc,
                    agent is not null && registry.HasCapability(agent.Id, MachineProtocol.Capability), c.AddedUtc,
                    lastBackups.TryGetValue(c.NativeId, out var last) ? last : null);
            }).ToList());
        }).WithDescription("The computers backed up by their agents: physical computers, and agents added by hand.");

        computers.MapPost("/", async (AddComputerDto request, ComputerCatalog catalog, CancellationToken ct) =>
        {
            try
            {
                var computer = await catalog.AddAsync(request.AgentId, ct);
                return Results.Ok(new { computer.Id, computer.NativeId, computer.Name });
            }
            catch (KeyNotFoundException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status404NotFound);
            }
        }).WithDescription("Adds an agent's machine as a computer (for a VM on a hypervisor that is not connected, or for tests).");

        computers.MapGet("/connection", async (ComputerCatalog catalog, CancellationToken ct) =>
            Results.Ok(new ComputerConnectionDto(await catalog.ConnectionIdAsync(ct))))
            .WithDescription("The built-in connection that computer jobs use (created at the first call).");
    }
}
