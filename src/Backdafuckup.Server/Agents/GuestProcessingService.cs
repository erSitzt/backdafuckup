using Backdafuckup.Agent.Protocol;
using Backdafuckup.Core.Operations;
using Backdafuckup.Server.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Backdafuckup.Server.Agents;

/// <summary>How a VM is processed in the guest for one backup.</summary>
/// <param name="Quiescer">Freezes the guest around the snapshot; null if the backup will be crash-consistent.</param>
/// <param name="Reason">Why there is no quiescer (agent missing, offline, installation failed).</param>
/// <param name="Warning">Guest processing works, but not as the job asks (e.g. VSS because the SQL Server account is missing): the session warns.</param>
/// <param name="PlatformQuiesce">No agent: the platform's guest tools quiesce the snapshot instead (vSphere).</param>
public sealed record GuestPreparation(AgentQuiescer? Quiescer, string? Reason, bool Warning = false, bool PlatformQuiesce = false);

/// <summary>Installs the agent into a VM (push installation); implemented by the agent deployer.</summary>
public interface IAgentInstaller
{
    /// <summary>Installs or repairs the agent in the VM; throws with a description naming address and port on failure.</summary>
    Task InstallAsync(Guid connectionId, string vmNativeId, string vmName, Guid credentialId, IOperationLog log, CancellationToken cancellationToken);

    /// <summary>Installs or repairs the agent on a computer by host name or address (over SMB; no VM of a connection).</summary>
    Task InstallOnHostAsync(string host, Guid credentialId, IOperationLog log, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This installer installs into VMs only.");
}

/// <summary>
/// Decides for a backup with guest processing: use the online agent of the VM, install it first (if the job has Windows
/// credentials), or fall back to a crash-consistent backup with the reason.
/// </summary>
public sealed class GuestProcessingService(
    AgentService agents,
    AgentRegistry registry,
    IOptions<AgentOptions> options,
    IAgentInstaller? installer = null,
    Sql.SqlJobs? sqlJobs = null,
    IDbContextFactory<AppDbContext>? dbFactory = null,
    CredentialProtector? protector = null)
{
    /// <param name="settings">What applies to the VM in its job (<see cref="Engine.JobVmSettings.SettingsFor"/>).</param>
    /// <param name="backupName">The backup's name in SQL Server's msdb (SQL Server snapshot), e.g. with the restore point.</param>
    public async Task<GuestPreparation> PrepareAsync(BackupJob job, BackupJobObject vm, Contracts.EffectiveVmSettings settings, IOperationLog log, CancellationToken cancellationToken, string? backupName = null)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(vm);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(log);
        var agent = await agents.FindForVmAsync(vm.NativeId, cancellationToken).ConfigureAwait(false);
        SqlSnapshotSettings? sql = null;
        var warning = false;
        if (Engine.JobVmSettings.UsesSqlSnapshot(settings))
        {
            try
            {
                sql = await SqlSettingsAsync(settings, backupName ?? $"backdafuckup {job.Name}", cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                // VSS needs no account: better than a crash-consistent backup.
                log.Warning($"Guest processing: SQL Server snapshot: {ex.Message} VSS is used for VM {vm.CachedName}.");
                warning = true;
            }
        }

        if (agent is not null && agents.IsOnline(agent.Id))
        {
            return await UseAsync(settings, vm, agent, sql, warning, log, cancellationToken).ConfigureAwait(false);
        }

        var missing = agent is null
            ? $"no backdafuckup agent is installed in VM {vm.CachedName}"
            : $"the agent on {agent.HostName} ({agent.RemoteAddress ?? "address unknown"}) has not contacted the server since {agent.LastContactUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
        if (settings.GuestCredentialId is not { } credentialId || installer is null)
        {
            return new GuestPreparation(null, $"{Capitalize(missing)}. Install it under Guest agents, or give the job (or this VM in the job) Windows credentials for an automatic installation.", PlatformQuiesce: ToolsQuiesce(job));
        }

        log.Info($"Guest processing: {missing}; installing the agent with the {(vm.Settings.GuestCredentialId is null ? "job's" : "VM's own")} Windows credentials.");
        try
        {
            await installer.InstallAsync(job.ConnectionId, vm.NativeId, vm.CachedName, credentialId, log, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new GuestPreparation(null, $"{Capitalize(missing)}, and the automatic installation failed: {ex.Message}", PlatformQuiesce: ToolsQuiesce(job));
        }

        agent = await agents.WaitForVmAsync(vm.NativeId, options.Value.InstallWaitTimeout, cancellationToken).ConfigureAwait(false);
        return agent is null
            ? new GuestPreparation(null, $"The agent was installed in VM {vm.CachedName}, but did not report to the server within {options.Value.InstallWaitTimeout.TotalMinutes:0} minutes (check the address under Guest agents → Settings and port 9555 from the guest).", PlatformQuiesce: ToolsQuiesce(job))
            : await UseAsync(settings, vm, agent, sql, warning, log, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Without our agent, a vSphere VM's snapshot is quiesced by VMware Tools (VSS on Windows, fsfreeze on Linux), a Hyper-V
    /// VM's checkpoint by its backup integration service (VSS in the guest).
    /// </summary>
    private static bool ToolsQuiesce(BackupJob job) => job.Connection?.Kind is Backdafuckup.Core.Hypervisor.HypervisorKind.VSphere or Backdafuckup.Core.Hypervisor.HypervisorKind.HyperV;

    /// <summary>
    /// A domain controller gets a VSS full backup, so that AD records it (otherwise event 2089 and an unknown backup age).
    /// If the job also takes our SQL Server log backups of databases in this VM, it stays copy-only: SQL Server would
    /// record a VSS full as a full backup of every database.
    /// </summary>
    private async Task<GuestPreparation> UseAsync(Contracts.EffectiveVmSettings settings, BackupJobObject vm, AgentEntity agent, SqlSnapshotSettings? sql, bool warning, IOperationLog log, CancellationToken cancellationToken)
    {
        var name = $"agent on {agent.HostName} ({agent.RemoteAddress ?? agent.IpAddresses ?? "address unknown"})";
        var vssFull = false;
        if (agent.DomainRole is 4 or 5)
        {
            var domain = string.IsNullOrEmpty(agent.Domain) ? "its domain" : $"domain {agent.Domain}";
            if (settings.SqlLogBackup && await HasSqlDatabasesAsync(vm.NativeId, cancellationToken).ConfigureAwait(false))
            {
                log.Warning($"Guest processing: {agent.HostName} is a domain controller of {domain} and also runs SQL Server databases with the job's log backups, " +
                    "so the VSS backup stays copy-only and AD does not record it (event 2089). Back up this VM in a job without SQL log backups to record it.");
                warning = true;
            }
            else
            {
                vssFull = true;
                log.Info($"Guest processing: {agent.HostName} is a domain controller of {domain}; VSS full backup, so that AD records the backup.");
            }
        }

        return new(new AgentQuiescer(registry, options.Value, agent.Id, name, sql, vssFull, domainController: agent.DomainRole is 4 or 5), null, warning);
    }

    /// <summary>Whether the VM's latest restore point holds SQL Server databases (true if that cannot be checked).</summary>
    private async Task<bool> HasSqlDatabasesAsync(string vmNativeId, CancellationToken cancellationToken)
    {
        if (dbFactory is null)
        {
            return true;
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var count = await db.RestorePoints.AsNoTracking()
            .Where(r => r.VmNativeId == vmNativeId && r.SqlDatabaseCount != null)
            .OrderByDescending(r => r.CreatedUtc)
            .Select(r => r.SqlDatabaseCount)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return count > 0;
    }

    /// <summary>The VM's SQL account (decrypted only into this in-memory setting, which reaches the agent in the SQL job).</summary>
    private async Task<SqlSnapshotSettings> SqlSettingsAsync(Contracts.EffectiveVmSettings settings, string backupName, CancellationToken cancellationToken)
    {
        if (sqlJobs is null || dbFactory is null || protector is null)
        {
            throw new InvalidOperationException("this server cannot run SQL Server jobs.");
        }

        if (settings.SqlCredentialId is not { } credentialId)
        {
            throw new InvalidOperationException("neither the job nor the VM has a SQL Server account. Choose one under Advanced → Guest processing, or in the VM's settings in the job.");
        }

        var account = await Api.SqlEndpoints.AccountAsync(credentialId, dbFactory, protector, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"the SQL Server account {credentialId} no longer exists.");
        return new SqlSnapshotSettings(sqlJobs, account, backupName, settings.SqlSnapshotCopyOnly, settings.SqlLogBackup);
    }

    private static string Capitalize(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
}
