using System.Text.Json;
using Backdafuckup.Agent.Protocol;
using Backdafuckup.Contracts;
using Backdafuckup.Core.Operations;
using Backdafuckup.FileLevel;
using Backdafuckup.FileLevel.Restore;
using Backdafuckup.Server.Api;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;
using Backdafuckup.Server.FileRestore;
using Backdafuckup.Server.Sql;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Ad;

/// <summary>
/// Authoritative restore of objects: a fresh copy of the restore point's database goes to the domain controller, whose
/// agent exchanges it for its own while AD DS is stopped. The other domain controllers take over the chosen objects and
/// bring everything else back up to date.
/// </summary>
public sealed partial class AdExplores
{
    /// <summary>A large database takes ntdsutil a while, and the agent waits for the first synchronization and the replication.</summary>
    private static readonly TimeSpan AuthoritativeLimit = TimeSpan.FromHours(3);

    /// <summary>Whether the objects can be restored authoritatively, and what the user has to know first. Changes nothing.</summary>
    public async Task<AdAuthoritativeCheckResultDto> CheckAuthoritativeAsync(AdExplore explore, AdAuthoritativeRequestDto request, CancellationToken cancellationToken)
    {
        RequireAuthoritative(explore, request);
        var result = await QueryAsync(explore, AuthoritativeJob(explore, request, AdJobKinds.AuthoritativeCheck), cancellationToken).ConfigureAwait(false);
        var report = result.Authoritative ?? throw new InvalidOperationException($"The agent on {explore.Host} returned no checks.");
        List<AdAuthoritativeCheckDto> checks = [.. report.Checks.Select(c => new AdAuthoritativeCheckDto(c.Id, c.Title, c.State, c.Text, c.Hint)),
            .. await ServerChecksAsync(explore, cancellationToken).ConfigureAwait(false)];
        return new AdAuthoritativeCheckResultDto(
            report.Host, checks.All(c => c.State != AdCheckStates.Refused), report.OnlyDc, checks,
            [.. report.Objects.Select(o => new AdAuthoritativeObjectDto(o.Guid, o.Dn, o.ObjectClass, o.Tree, o.Count))], report.Partners, report.Roles,
            report.Users, report.Groups, report.Computers, report.Others, report.PasswordsBack, report.ComputersBroken, report.ComputersBrokenNames,
            report.Newer, report.NewerNames, report.Memberships, report.MembershipNames);
    }

    /// <summary>Starts the restore (session kind AdRestore). Every check runs again, on the server now and on the agent right before AD DS stops.</summary>
    public async Task<Guid> RestoreAuthoritativelyAsync(AdExplore explore, AdAuthoritativeRequestDto request, string user, CancellationToken cancellationToken)
    {
        RequireAuthoritative(explore, request);
        var host = explore.Mount?.LiveHost ?? explore.Agent.HostName;
        var typed = request.ConfirmHost?.Trim();
        if (!string.Equals(typed, host, StringComparison.OrdinalIgnoreCase) && !string.Equals(typed, host.Split('.')[0], StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Type the name of the domain controller ({host.Split('.')[0]}) to confirm that AD DS stops there.");
        }

        if (explore.State != AdExploreStates.Ready)
        {
            throw new InvalidOperationException(explore.State == AdExploreStates.Opening ? "The directory is still being opened." : explore.Error ?? "This explore session is closed. Open it again.");
        }

        if ((await ServerChecksAsync(explore, cancellationToken).ConfigureAwait(false)).FirstOrDefault(c => c.State == AdCheckStates.Refused) is { } refused)
        {
            throw new InvalidOperationException($"{refused.Text} {refused.Hint}".Trim());
        }

        Guid sessionId;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            var now = time.GetUtcNow();
            var session = new SessionEntity
            {
                Kind = SessionKind.AdRestore,
                RepositoryId = explore.Point.RepositoryId,
                Name = $"Authoritative restore of AD objects of {explore.Point.VmName} ({explore.Point.CreatedUtc.ToLocalTime():g}) on {explore.Agent.HostName}",
                TriggeredBy = user,
                State = SessionState.Running,
                CreatedUtc = now,
                StartedUtc = now,
                ServerInstanceId = engine.Value.ServerInstanceId,
                Parameters = JsonSerializer.Serialize(new { ExploreSessionId = explore.SessionId, explore.Point.Id, AgentId = explore.Agent.Id, Authoritative = true, request.Objects }),
            };
            db.Sessions.Add(session);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await notifier.SessionUpdatedAsync(session.ToDto()).ConfigureAwait(false);
            sessionId = session.Id;
        }

        explore.Log.Info($"{user} started an authoritative restore of {request.Objects.Count} object(s) on {explore.Host} (session {sessionId}).");
        Interlocked.Increment(ref explore.Queries);
        Interlocked.Increment(ref explore.Restores);
        _ = Task.Run(async () =>
        {
            try
            {
                await RunAuthoritativeAsync(explore, request, sessionId, user).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref explore.Restores);
                Interlocked.Decrement(ref explore.Queries);
                explore.LastUsedUtc = time.GetUtcNow();
            }
        }, CancellationToken.None);
        return sessionId;
    }

    private async Task RunAuthoritativeAsync(AdExplore explore, AdAuthoritativeRequestDto request, Guid sessionId, string user)
    {
        var log = events.CreateLog(sessionId, null);
        var point = explore.Point;
        log.Info($"Authoritative restore of {request.Objects.Count} chosen object(s) of {point.VmName} from the restore point of {point.CreatedUtc.ToLocalTime():g} on {explore.Host}, " +
            $"started by {user}, as {explore.Account.UserName}. AD DS stops on {explore.Host} for a short time.");
        var state = SessionState.Failed;
        string summary;
        var staged = Guid.NewGuid();
        var prepared = false;
        try
        {
            // A fresh copy: dsamain works on the explore session's own.
            await StageDatabaseAsync(explore, staged, () => prepared = true, log).ConfigureAwait(false);
            using var reservation = await FileRestoreSessionRunner.ReserveAgentAsync(
                registry, explore.Agent.Id, explore.Host, log, agentOptions.Value.WorkWaitLimit, time, CancellationToken.None).ConfigureAwait(false);
            if ((await ServerChecksAsync(explore, CancellationToken.None, sessionId).ConfigureAwait(false)).FirstOrDefault(c => c.State == AdCheckStates.Refused) is { } refused)
            {
                throw new InvalidOperationException(refused.Text);
            }

            var job = AuthoritativeJob(explore, request, AdJobKinds.Authoritative);
            job.Account = explore.Account;
            job.MountId = explore.Id;
            job.StagedId = staged;
            log.Info($"{explore.Host} checks the conditions again, then exchanges its database. It may not reach this server while its DNS service is stopped; the result follows then.");
            var result = await jobs.RunAsync(explore.Agent.Id, job, AuthoritativeLimit, CancellationToken.None).ConfigureAwait(false);
            foreach (var line in result.Log)
            {
                if (line.StartsWith("Warning: ", StringComparison.Ordinal))
                {
                    log.Warning(line["Warning: ".Length..]);
                }
                else
                {
                    log.Info(line);
                }
            }

            if (!result.Success || result.Authoritative is not { } report)
            {
                throw new InvalidOperationException(result.Error ?? $"The agent on {explore.Host} reported no details.");
            }

            foreach (var item in report.Objects)
            {
                var task = await tracker.AddTaskAsync(sessionId, item.Guid.ToString("D"), item.Dn, CancellationToken.None).ConfigureAwait(false);
                var problem = !item.Restored ? $"Not authoritative on {explore.Host}." : !item.Replicated ? "Not on another domain controller yet." : null;
                events.CreateLog(sessionId, task.Id).Info($"{item.Dn} ({item.ObjectClass}{(item.Tree ? $", {item.Count} object(s)" : string.Empty)}): {problem ?? "restored as in the backup, with its passwords."}");
                await tracker.UpdateTaskAsync(task.Id, t =>
                {
                    t.State = problem is null ? SessionState.Succeeded : SessionState.Warning;
                    t.Error = problem;
                    t.Progress = 100;
                    t.StartedUtc = time.GetUtcNow();
                    t.EndedUtc = time.GetUtcNow();
                }, CancellationToken.None).ConfigureAwait(false);
            }

            var count = report.Objects.Sum(o => o.Count);
            state = report.Warnings.Count > 0 || report.Objects.Any(o => !o.Restored || !o.Replicated) ? SessionState.Warning : SessionState.Succeeded;
            summary = $"{count} object(s) restored authoritatively on {explore.Agent.HostName}" + (report.Memberships > 0 ? $", {report.Memberships} group membership(s) added" : string.Empty) +
                (report.OutageSeconds is { } outage ? $"; AD DS was stopped for {outage:0} s" : string.Empty) + (report.Warnings.Count > 0 ? $"; {report.Warnings.Count} warning(s)" : string.Empty) + ".";
            log.Info(summary);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or IOException)
        {
            summary = $"The authoritative restore failed: {ex.Message}";
            log.Error(summary);
        }

        if (prepared)
        {
            await UnmountAsync(explore.Agent, explore.Host, staged, null, log, true).ConfigureAwait(false);
        }

        explore.Log.Info($"Restore session {sessionId}: {summary}");
        await events.FlushAsync().ConfigureAwait(false);
        await tracker.UpdateSessionAsync(sessionId, s =>
        {
            s.State = state;
            s.Summary = summary;
            s.EndedUtc = time.GetUtcNow();
            s.Progress = 100;
        }, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>The consistent copy of the database from the restore point into its own protected work folder on the DC.</summary>
    private async Task StageDatabaseAsync(AdExplore explore, Guid staged, Action prepared, IOperationLog log)
    {
        await using var opened = await access.OpenRestorePointAsync(explore.Point, CancellationToken.None).ConfigureAwait(false);
        var disks = await FileRestoreMounts.OpenDisksAsync(opened.Reader, cache, CancellationToken.None).ConfigureAwait(false);
        var stored = await StoredGuestMetadata.ReadAsync(opened.Reader, CancellationToken.None).ConfigureAwait(false);
        AdDatabaseFile? database = null;
        await FileLevelWorkers.RunDedicated(
            () =>
            {
                using var image = GuestImage.Open(disks);
                database = AdCatalog.Locate(image, stored, []).FirstOrDefault(f => string.Equals(f.Name, "ntds.dit", StringComparison.OrdinalIgnoreCase));
            },
            "ad-authoritative-locate").ConfigureAwait(false);
        var file = database ?? throw new InvalidOperationException("The restore point holds no ntds.dit.");
        var prepare = await jobs.RunAsync(explore.Agent.Id, new AdJobRequest { Kind = AdJobKinds.Prepare, MountId = staged, RequiredBytes = file.Size }, TimeSpan.FromMinutes(2), CancellationToken.None)
            .ConfigureAwait(false);
        if (!prepare.Success || prepare.Prepare is not { } work)
        {
            throw new InvalidOperationException(prepare.Error ?? $"The agent on {explore.Host} did not prepare a work folder.");
        }

        prepared();
        AgentTransferPlan? plan = null;
        await FileLevelWorkers.RunDedicated(
            () =>
            {
                using var image = GuestImage.Open(disks, describe: false);
                plan = AgentFilePlan.Plan([(file.Volume, image.OpenFileSystem(file.Volume), file.Path, work.Folder + "\\" + file.Name, file.WindowsPath)]);
            },
            "ad-authoritative-plan").ConfigureAwait(false);
        await TransferAsync(explore, disks, plan!, work.Folder, file.Volume, permissions: false, new Quiet(), CancellationToken.None).ConfigureAwait(false);
        log.Info($"Copied the directory database ({VmBackupTask.Format(plan!.Bytes)}) into {work.Folder} on {explore.Host}; checked with SHA-256.");
    }

    /// <summary>What only the server knows: which copy the restore point holds, and what else runs on the DC.</summary>
    private async Task<List<AdAuthoritativeCheckDto>> ServerChecksAsync(AdExplore explore, CancellationToken cancellationToken, Guid? except = null)
    {
        var checks = new List<AdAuthoritativeCheckDto>
        {
            explore.ConsistentCopy
                ? new("copy", "Copy of the database", AdCheckStates.Ok, "The restore point holds the consistent copy that Windows made of the directory (ntdsutil).", null)
                : new("copy", "Copy of the database", AdCheckStates.Refused, "The restore point holds only the database as it was in use, not the consistent copy Windows makes of it (ntdsutil).",
                    "Choose a restore point made with guest processing by the agent on this domain controller; the log of the backup says why the copy is missing."),
        };
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var vm = explore.Agent.VmNativeId;
        var agent = explore.Agent.Id.ToString("D");
        var active = await db.Sessions.AsNoTracking().Where(s => s.EndedUtc == null && s.Id != except && s.Id != explore.SessionId && s.State == SessionState.Running
                && ((s.Kind == SessionKind.AdRestore && s.Parameters != null && s.Parameters.Contains(agent))
                    || (vm != null && db.SessionTasks.Any(t => t.SessionId == s.Id && t.ObjectNativeId == vm && t.EndedUtc == null))))
            .Select(s => s.Name).ToListAsync(cancellationToken).ConfigureAwait(false);
        checks.Add(active.Count > 0
            ? new("other-work", "Other work on this domain controller", AdCheckStates.Refused, $"Still running: {string.Join(", ", active)}.", "Wait until it has finished.")
            : new("other-work", "Other work on this domain controller", AdCheckStates.Ok, "No backup and no other restore runs there.", null));
        return checks;
    }

    private static AdJobRequest AuthoritativeJob(AdExplore explore, AdAuthoritativeRequestDto request, string kind) => new()
    {
        Kind = kind,
        BackupUtc = explore.Point.CreatedUtc.UtcDateTime,
        RequiredBytes = explore.TotalBytes,
        Objects = [.. request.Objects.Distinct().Select(g => new AdRestoreObject { Guid = g })],
    };

    private void RequireAuthoritative(AdExplore explore, AdAuthoritativeRequestDto request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Objects is not { Count: > 0 and <= 1000 })
        {
            throw new ArgumentException("Choose 1 to 1,000 objects to restore.");
        }

        if (!registry.HasCapability(explore.Agent.Id, AgentProtocol.CapabilityAdAuthoritative))
        {
            throw new InvalidOperationException(
                $"The agent on {explore.Host} (version {explore.Agent.AgentVersion}) cannot restore authoritatively yet: it updates itself within a few minutes after a server update.");
        }
    }
}
