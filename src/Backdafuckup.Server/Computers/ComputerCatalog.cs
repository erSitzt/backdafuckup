using Backdafuckup.Agent.Protocol;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Computers;

/// <summary>
/// The computers backed up by their agents: which agent belongs to which computer, and the built-in connection of kind
/// <see cref="HypervisorKind.Computers"/> that their jobs use.
/// </summary>
public sealed class ComputerCatalog(IDbContextFactory<AppDbContext> dbFactory, CredentialProtector protector, TimeProvider time)
{
    public const string ConnectionName = "Computers";

    private readonly SemaphoreSlim _ensure = new(1, 1);
    private Guid? _connectionId;

    /// <summary>The built-in connection of the computers; created at its first use.</summary>
    public async Task<Guid> ConnectionIdAsync(CancellationToken cancellationToken)
    {
        if (_connectionId is { } known)
        {
            return known;
        }

        await _ensure.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            var id = await db.Connections.Where(c => c.Kind == HypervisorKind.Computers).Select(c => (Guid?)c.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (id is null)
            {
                // Its credential holds nothing: the agents authenticate with their own keys.
                var now = time.GetUtcNow();
                var credential = new Credential { Username = "agents", ProtectedSecret = protector.Protect(string.Empty), Description = "Built-in: the computers' agents", CreatedUtc = now, UpdatedUtc = now };
                var connection = new HypervisorConnection
                {
                    Kind = HypervisorKind.Computers,
                    DisplayName = db.Connections.Any(c => c.DisplayName == ConnectionName) ? ConnectionName + " (agents)" : ConnectionName,
                    Address = "agents",
                    Port = 0,
                    PlatformName = "Computers",
                    ProductName = "backdafuckup agents",
                    Credential = credential,
                    Status = ConnectionStatus.Connected,
                };
                db.Connections.Add(connection);
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                id = connection.Id;
            }

            _connectionId = id;
            return id.Value;
        }
        finally
        {
            _ensure.Release();
        }
    }

    /// <summary>The agent that backs up the computer now, if one is bound.</summary>
    public async Task<AgentEntity?> FindAgentAsync(string computerNativeId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await (from c in db.Computers.AsNoTracking()
                      join a in db.Agents.AsNoTracking() on c.AgentId equals a.Id
                      where c.NativeId == computerNativeId
                      select a).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Adds an agent's machine as a computer by hand (a VM, for tests or a hypervisor we do not back up).</summary>
    public async Task<ComputerEntity> AddAsync(Guid agentId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var agent = await db.Agents.FirstOrDefaultAsync(a => a.Id == agentId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Agent {agentId} does not exist.");
        if (agent.ComputerId is { } bound && await db.Computers.FirstOrDefaultAsync(c => c.Id == bound, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            return existing;
        }

        var computer = Create(agent, "manual", time.GetUtcNow());
        db.Computers.Add(computer);
        agent.ComputerId = computer.Id;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return computer;
    }

    /// <summary>
    /// Binds an agent to its computer at every contact: by the Windows installation (<c>MachineGuid</c>), else by SMBIOS UUID
    /// and host name. An agent in no VM we know becomes a computer of its own ("discovered"); one in a known VM stays a VM's
    /// agent unless it was added by hand.
    /// </summary>
    internal static async Task BindAsync(AppDbContext db, AgentEntity agent, AgentHostInfo host, bool inKnownVm, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ComputerEntity? computer = null;
        if (agent.ComputerId is { } id)
        {
            computer = await db.Computers.FirstOrDefaultAsync(c => c.Id == id, cancellationToken).ConfigureAwait(false);
        }

        if (computer is null && !string.IsNullOrEmpty(agent.MachineGuid))
        {
            computer = await db.Computers.FirstOrDefaultAsync(c => c.MachineGuid == agent.MachineGuid, cancellationToken).ConfigureAwait(false);
        }

        if (computer is null && !string.IsNullOrEmpty(agent.SmbiosUuid))
        {
            computer = await db.Computers.FirstOrDefaultAsync(c => c.MachineGuid == null && c.SmbiosUuid == agent.SmbiosUuid && c.Name == agent.HostName, cancellationToken).ConfigureAwait(false);
        }

        if (computer is null)
        {
            if (inKnownVm)
            {
                return;
            }

            computer = Create(agent, "discovered", now);
            db.Computers.Add(computer);
        }

        // A re-installed agent takes the computer over from its old row.
        if (computer.AgentId is { } previous && previous != agent.Id)
        {
            await db.Agents.Where(a => a.Id == previous).ExecuteUpdateAsync(u => u.SetProperty(a => a.ComputerId, (Guid?)null), cancellationToken).ConfigureAwait(false);
        }

        computer.AgentId = agent.Id;
        computer.Name = string.IsNullOrWhiteSpace(agent.HostName) ? computer.Name : agent.HostName;
        computer.MachineGuid ??= agent.MachineGuid;
        computer.SmbiosUuid = agent.SmbiosUuid ?? computer.SmbiosUuid;
        computer.BiosSerial = agent.BiosSerial ?? computer.BiosSerial;
        computer.OsName = agent.OsName ?? computer.OsName;
        computer.ProductType = agent.DomainRole is 4 or 5 ? "domain-controller" : agent.DomainRole is 2 or 3 ? "server" : agent.DomainRole is 0 or 1 ? "workstation" : computer.ProductType;
        agent.ComputerId = computer.Id;
    }

    private static ComputerEntity Create(AgentEntity agent, string origin, DateTimeOffset now)
    {
        var id = Guid.CreateVersion7();
        return new ComputerEntity
        {
            Id = id,
            NativeId = ComputerEntity.NativeIdOf(id),
            Name = agent.HostName,
            AgentId = agent.Id,
            MachineGuid = agent.MachineGuid,
            SmbiosUuid = agent.SmbiosUuid,
            BiosSerial = agent.BiosSerial,
            OsName = agent.OsName,
            Origin = origin,
            AddedUtc = now,
        };
    }
}
