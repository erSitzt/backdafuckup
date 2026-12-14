using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Backdafuckup.Agent.Protocol;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Server.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Backdafuckup.Server.Agents;

/// <summary>Enrollment, authentication and bookkeeping of the agents (catalog table <c>agents</c>).</summary>
public sealed class AgentService(
    IDbContextFactory<AppDbContext> dbFactory,
    AgentSettingsStore settings,
    AgentRegistry registry,
    IOptions<AgentOptions> options,
    TimeProvider time,
    ILogger<AgentService> logger)
{
    private static readonly TimeSpan KeyCacheTime = TimeSpan.FromMinutes(1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (Guid AgentId, DateTimeOffset Until)> _keyCache = new(StringComparer.Ordinal);

    public AgentOptions Options => options.Value;

    /// <summary>
    /// <see cref="AuthenticateAsync"/> with a short cache, for the many requests of a file restore (one per file). A
    /// removed agent keeps access for at most a minute.
    /// </summary>
    public async Task<Guid?> AuthenticateCachedAsync(string? key, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 256)
        {
            return null;
        }

        var hash = Hash(key.Trim());
        var now = time.GetUtcNow();
        if (_keyCache.TryGetValue(hash, out var cached) && cached.Until > now)
        {
            return cached.AgentId;
        }

        var agentId = await AuthenticateAsync(key, cancellationToken).ConfigureAwait(false);
        if (agentId is { } id)
        {
            _keyCache[hash] = (id, now + KeyCacheTime);
        }
        else
        {
            _keyCache.TryRemove(hash, out _);
        }

        return agentId;
    }

    public bool IsOnline(Guid agentId) => registry.IsOnline(agentId, options.Value.OnlineWindow);

    /// <summary>Whether the agent announced <paramref name="capability"/> when it last checked in.</summary>
    public bool HasCapability(Guid agentId, string capability) => registry.HasCapability(agentId, capability);

    /// <summary>How long a computer's agent may take to accept a backup (<see cref="AgentOptions.MachineAcceptTimeout"/>).</summary>
    public TimeSpan MachineAcceptTimeout => options.Value.MachineAcceptTimeout;

    /// <summary>Exchanges the enrollment secret for a new agent key. Returns null if the secret is wrong.</summary>
    public async Task<AgentEnrollResponse?> EnrollAsync(AgentEnrollRequest request, string? remoteAddress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var expected = await settings.GetEnrollmentSecretAsync(cancellationToken).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(request.EnrollmentSecret ?? string.Empty), Encoding.UTF8.GetBytes(expected)))
        {
            logger.LogWarning("Agent enrollment from {Address} ({Host}) rejected: wrong enrollment secret.", remoteAddress, request.Host?.HostName);
            return null;
        }

        var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var now = time.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var agent = new AgentEntity { KeyHash = Hash(key), HostName = request.Host?.HostName ?? "unknown", EnrolledUtc = now, LastContactUtc = now };
        await ApplyHostInfoAsync(db, agent, request.Host ?? new AgentHostInfo(), remoteAddress, cancellationToken).ConfigureAwait(false);

        // A re-installed agent replaces its earlier entry for the same VM or host instead of piling up stale rows.
        var stale = await db.Agents.Where(a => (agent.VmNativeId != null && a.VmNativeId == agent.VmNativeId)
            || (agent.VmNativeId == null && a.VmNativeId == null && a.HostName == agent.HostName)).ToListAsync(cancellationToken).ConfigureAwait(false);
        db.Agents.RemoveRange(stale);
        db.Agents.Add(agent);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        registry.Touch(agent.Id);
        logger.LogInformation("Agent {AgentId} enrolled: host {Host} ({Address}), VM {Vm}, build {Build} {Version}.", agent.Id, agent.HostName, remoteAddress, agent.VmNativeId ?? "not matched", agent.Build, agent.AgentVersion);
        return new AgentEnrollResponse { AgentId = agent.Id, AgentKey = key };
    }

    /// <summary>The agent that owns this key, or null.</summary>
    public async Task<Guid?> AuthenticateAsync(string? key, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 256)
        {
            return null;
        }

        var hash = Hash(key.Trim());
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Agents.Where(a => a.KeyHash == hash).Select(a => (Guid?)a.Id).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Records a poll: host info, address and last contact.</summary>
    public async Task UpdateAsync(Guid agentId, AgentHostInfo host, string? remoteAddress, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var agent = await db.Agents.FirstOrDefaultAsync(a => a.Id == agentId, cancellationToken).ConfigureAwait(false);
        if (agent is null)
        {
            return;
        }

        agent.LastContactUtc = time.GetUtcNow();
        await ApplyHostInfoAsync(db, agent, host, remoteAddress, cancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        registry.Touch(agentId);
    }

    /// <summary>The agent running in this VM, if one is enrolled.</summary>
    public async Task<AgentEntity?> FindForVmAsync(string vmNativeId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Agents.AsNoTracking().Where(a => a.VmNativeId == vmNativeId).OrderByDescending(a => a.LastContactUtc)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The agent of a job object: a computer's (<c>computer-…</c>) through the computer, a VM's through the VM it runs in.
    /// </summary>
    public async Task<AgentEntity?> FindForObjectAsync(string nativeId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(nativeId);
        if (!nativeId.StartsWith(ComputerEntity.NativeIdPrefix, StringComparison.Ordinal))
        {
            return await FindForVmAsync(nativeId, cancellationToken).ConfigureAwait(false);
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await (from c in db.Computers.AsNoTracking()
                      join a in db.Agents.AsNoTracking() on c.AgentId equals a.Id
                      where c.NativeId == nativeId
                      select a).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits until an agent that enrolled or reported after <paramref name="since"/> answers to the host name, its DNS name or
    /// the address it connects from (after a push installation onto a computer).
    /// </summary>
    public async Task<AgentEntity?> WaitForHostAsync(string host, DateTimeOffset since, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var name = host.Trim();
        var shortName = name.Split('.')[0];
        var deadline = time.GetUtcNow() + timeout;
        while (true)
        {
            await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
            {
                var recent = await db.Agents.AsNoTracking().Where(a => a.LastContactUtc >= since).ToListAsync(cancellationToken).ConfigureAwait(false);
                var agent = recent.Where(a => string.Equals(a.HostName, shortName, StringComparison.OrdinalIgnoreCase) || string.Equals(a.DnsName, name, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(a.RemoteAddress, name, StringComparison.OrdinalIgnoreCase) || (a.IpAddresses ?? string.Empty).Split(", ").Contains(name, StringComparer.OrdinalIgnoreCase))
                    .OrderByDescending(a => a.LastContactUtc).FirstOrDefault();
                if (agent is not null && IsOnline(agent.Id))
                {
                    return agent;
                }
            }

            if (time.GetUtcNow() >= deadline)
            {
                return null;
            }

            await Task.Delay(TimeSpan.FromSeconds(2), time, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Waits until an agent of this VM is online (after a push installation).</summary>
    public async Task<AgentEntity?> WaitForVmAsync(string vmNativeId, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = time.GetUtcNow() + timeout;
        while (true)
        {
            var agent = await FindForVmAsync(vmNativeId, cancellationToken).ConfigureAwait(false);
            if (agent is not null && IsOnline(agent.Id))
            {
                return agent;
            }

            if (time.GetUtcNow() >= deadline)
            {
                return null;
            }

            await Task.Delay(TimeSpan.FromSeconds(2), time, cancellationToken).ConfigureAwait(false);
        }
    }

    public static string Hash(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private static async Task ApplyHostInfoAsync(AppDbContext db, AgentEntity agent, AgentHostInfo host, string? remoteAddress, CancellationToken cancellationToken)
    {
        agent.HostName = string.IsNullOrWhiteSpace(host.HostName) ? agent.HostName : host.HostName;
        agent.DnsName = host.DnsName;
        agent.BiosSerial = host.BiosSerial;
        agent.SmbiosUuid = host.SmbiosUuid;
        agent.OsName = host.OsName;
        agent.OsVersion = host.OsVersion;
        agent.Build = host.Build ?? string.Empty;
        agent.AgentVersion = host.AgentVersion ?? string.Empty;
        agent.FilesHash = host.FilesHash ?? string.Empty;
        agent.VssProvider = host.VssProvider;
        agent.DomainRole = host.DomainRole ?? agent.DomainRole;
        agent.Domain = host.Domain ?? agent.Domain;
        agent.IpAddresses = host.IpAddresses is { Count: > 0 } ips ? string.Join(", ", ips) : null;
        agent.RemoteAddress = remoteAddress;
        agent.MachineGuid = string.IsNullOrWhiteSpace(host.MachineGuid) ? agent.MachineGuid : host.MachineGuid.Trim();

        var candidates = VmIdCandidates(host);
        string? knownVm = null;
        if (candidates.Count > 0)
        {
            // Prefer a VM the inventory knows; before the first inventory refresh, the BIOS serial number (on XCP-ng
            // exactly the VM UUID) is taken as it is.
            var known = await db.Inventory.AsNoTracking()
                .Where(i => i.Kind == InventoryKind.Vm && (candidates.Contains(i.NativeId) || (i.GuestUuid != null && candidates.Contains(i.GuestUuid))))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            knownVm = PickVm(known, candidates)?.NativeId;
            agent.VmNativeId = knownVm ?? (Guid.TryParse(host.BiosSerial?.Trim(), out var serial) ? serial.ToString("D", CultureInfo.InvariantCulture) : agent.VmNativeId);
        }

        // An agent in no VM we know is a computer of its own (backed up by itself); agents added by hand stay computers.
        await Computers.ComputerCatalog.BindAsync(db, agent, host, knownVm is not null, agent.LastContactUtc, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The VM an agent runs in among the inventory's VMs with its UUID: one whose id is the UUID first; then a running one, as
    /// a restore to the original location keeps the BIOS UUID and the replaced VM, switched off, has it too; then the latest
    /// seen.
    /// </summary>
    internal static InventoryEntry? PickVm(IReadOnlyList<InventoryEntry> known, IReadOnlyList<string> candidates) =>
        known.OrderBy(i => candidates.Contains(i.NativeId) ? 0 : 1)
            .ThenBy(i => i.Properties.TryGetValue("powerState", out var state) && Running(state) ? 0 : 1)
            .ThenByDescending(i => i.RefreshedUtc)
            .FirstOrDefault();

    /// <summary>vSphere's "poweredOn", XCP-ng's "Running", Hyper-V's "running".</summary>
    private static bool Running(string state) =>
        state.Equals("running", StringComparison.OrdinalIgnoreCase) || state.Equals("poweredOn", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// VM UUIDs the agent may run in: the BIOS serial number (XCP-ng puts the VM UUID there; vSphere puts its BIOS UUID
    /// there as "VMware-42 1a 2b … 7f-80 91 …") and the SMBIOS UUID, both as shown and with the first three groups
    /// byte-swapped (Windows reads them little-endian).
    /// </summary>
    public static IReadOnlyList<string> VmIdCandidates(AgentHostInfo host)
    {
        ArgumentNullException.ThrowIfNull(host);
        var result = new List<string>();
        foreach (var value in new[] { host.BiosSerial, host.SmbiosUuid })
        {
            if (Guid.TryParse(value?.Trim(), out var guid) || TryParseVmwareSerial(value, out guid))
            {
                result.Add(guid.ToString("D", CultureInfo.InvariantCulture));
                var bytes = guid.ToByteArray();
                var swapped = new Guid(bytes, bigEndian: true);
                result.Add(swapped.ToString("D", CultureInfo.InvariantCulture));
            }
        }

        return result.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// vSphere's BIOS serial number: "VMware-" and the BIOS UUID as 16 hex bytes in the order of its text form, with a
    /// dash after the eighth ("VMware-42 1a 2b 3c 4d 5e 6f 70-81 92 a3 b4 c5 d6 e7 f8" is 421a2b3c-4d5e-6f70-8192-a3b4c5d6e7f8).
    /// </summary>
    internal static bool TryParseVmwareSerial(string? value, out Guid uuid)
    {
        uuid = Guid.Empty;
        var text = value?.Trim();
        if (text is null || !text.StartsWith("VMware-", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var hex = text["VMware-".Length..].Replace(" ", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal);
        if (hex.Length != 32 || !hex.All(char.IsAsciiHexDigit))
        {
            return false;
        }

        return Guid.TryParseExact(hex, "N", out uuid);
    }
}
