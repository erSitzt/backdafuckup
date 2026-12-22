using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Backdafuckup.Agent.Protocol;

namespace Backdafuckup.Agent.Core;

/// <summary>
/// The authoritative restore on a domain controller. AD DS stops, the backup's database takes the place of the DC's own,
/// marked as restored from a backup, ntdsutil raises the version numbers of the chosen objects, AD DS starts again. The
/// other DCs then bring back everything else that changed since the backup and take over the chosen objects.
/// <para>
/// Until AD DS has run with the backup's database the old one goes back when anything fails, also after a crash or a
/// reboot (journal <c>ad-authoritative.json</c>). Afterwards the old one is never used again: its USNs would repeat.
/// </para>
/// </summary>
public sealed class AdAuthoritative
{
    internal const string StageName = "bdfu-restore";
    internal const string PreviousName = "bdfu-previous";
    private const string DitName = "ntds.dit";

    private readonly IAdEnvironment _env;
    private readonly AgentLog _log;
    private readonly string _journalFile;
    private readonly string _resultFile;
    private readonly Func<DateTime> _now;
    private readonly Action<TimeSpan> _wait;
    private readonly object _lock = new object();
    private readonly SemaphoreSlim _delivery = new SemaphoreSlim(1, 1);
    private bool _running;
    private DateTime _nextCleanup;

    public AdAuthoritative(IAdEnvironment env, AgentLog log, string journalDirectory, Func<DateTime>? now = null, Action<TimeSpan>? wait = null)
    {
        _env = env;
        _log = log;
        _journalFile = Path.Combine(journalDirectory, "ad-authoritative.json");
        _resultFile = Path.Combine(journalDirectory, "ad-authoritative-result.json");
        _now = now ?? (() => DateTime.UtcNow);
        _wait = wait ?? Thread.Sleep;
    }

    /// <summary>How long the restore waits for changes of this DC to reach another one before it refuses.</summary>
    public TimeSpan ReplicationWait { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>How long AD DS may take until it answers and has synchronized.</summary>
    public TimeSpan StartWait { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>How long the restore waits until another DC has the objects (another site may replicate later).</summary>
    public TimeSpan ArrivalWait { get; set; } = TimeSpan.FromMinutes(10);

    public bool Running
    {
        get
        {
            lock (_lock)
            {
                return _running;
            }
        }
    }

    internal AdAuthoritativeReport Check(AdJobRequest request, AdMountInfo info, IAdDirectory backup, IAdDirectory live)
    {
        var checks = new AdAuthoritativeChecks(_env, backup, live, info, request, _now());
        checks.Run(final: false);
        return checks.Report;
    }

    internal AdAuthoritativeReport Run(AdJobRequest request, AdMountInfo info, IAdDirectory backup, IAdDirectory live, Action<string> log)
    {
        var database = _env.Database ?? throw new InvalidOperationException($"The agent does not know the directory database of {_env.HostName}.");
        lock (_lock)
        {
            if (_running || ReadJournal() is not null)
            {
                throw new InvalidOperationException($"An authoritative restore on {_env.HostName} is not finished yet (its previous database is still in {Previous(database)}, until replication works in both directions).");
            }

            _running = true;
        }

        try
        {
            return RunLocked(request, info, backup, live, database, log);
        }
        finally
        {
            lock (_lock)
            {
                _running = false;
            }
        }
    }

    private AdAuthoritativeReport RunLocked(AdJobRequest request, AdMountInfo info, IAdDirectory backup, IAdDirectory live, IAdDatabase database, Action<string> log)
    {
        var staged = _env.Join(_env.Join(_env.WorkRoot, request.StagedId.ToString("D")), DitName);
        if (!_env.FileExists(staged))
        {
            throw new InvalidOperationException($"{staged} is missing on {_env.HostName}: the transfer of the backup's directory did not complete. Nothing was changed.");
        }

        if (!database.IsClean(staged))
        {
            throw new InvalidOperationException($"The database copied to {staged} is not in the state \"Clean Shutdown\". Nothing was changed.");
        }

        var checks = Final(request, info, backup, live, log);
        var report = checks.Report;
        if (checks.Refused)
        {
            throw new InvalidOperationException($"Not restored, nothing was changed: {checks.Refusals}");
        }

        var stage = _env.Join(database.Folders[0], StageName);
        var journal = new Journal
        {
            JobId = request.JobId,
            Objects = report.Objects,
            OldInvocation = checks.InvocationId,
            VersionIncrease = checks.VersionIncrease,
        };
        Save(journal, Phases.Staging);
        try
        {
            // On the database's own volume while AD DS still runs, so that the exchange itself is only a rename.
            if (_env.FolderExists(stage))
            {
                database.DeleteFolder(stage);
            }

            database.CreateFolder(stage);
            database.Copy(staged, _env.Join(stage, DitName));
            foreach (var folder in database.Folders)
            {
                database.CreateFolder(_env.Join(folder, PreviousName));
            }
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            CleanFolders(database);
            DeleteJournal();
            throw new InvalidOperationException($"Preparing the exchange in {stage} on {_env.HostName} failed, nothing was changed: {ex.Message}", ex);
        }

        var watch = Stopwatch.StartNew();
        try
        {
            Exchange(database, journal, stage, log);
        }
        catch (Exception ex) when (!(ex is OutOfMemoryException))
        {
            log($"Error: {ex.Message}");
            var back = PutBack(database, journal, log);
            report.OutageSeconds = watch.Elapsed.TotalSeconds;
            throw new InvalidOperationException($"Nothing was restored: {ex.Message.TrimEnd('.')}. {back}", ex);
        }

        report.Restored = true;
        report.OutageSeconds = watch.Elapsed.TotalSeconds;
        log($"AD DS runs again on {_env.HostName} with the backup's database, {report.OutageSeconds:0} s after it was stopped.");
        foreach (var problem in database.StartDependents(journal.Services))
        {
            Warn(report, log, $"A service that depends on AD DS does not run on {_env.HostName}: {problem}.");
        }

        Follow(request.Account, checks.Selected, journal, report, log);
        return report;
    }

    /// <summary>The checks again, right before the restore; changes that are not on another DC yet get some time.</summary>
    private AdAuthoritativeChecks Final(AdJobRequest request, AdMountInfo info, IAdDirectory backup, IAdDirectory live, Action<string> log)
    {
        var until = _now() + ReplicationWait;
        for (var waited = false; ; waited = true)
        {
            var checks = new AdAuthoritativeChecks(_env, backup, live, info, request, _now());
            checks.Run(final: true);
            var refused = checks.Report.Checks.Where(c => c.State == AdCheckStates.Refused).ToList();
            if (refused.Count != 1 || refused[0].Id != "unreplicated" || _now() >= until)
            {
                foreach (var check in checks.Report.Checks)
                {
                    log($"Check \"{check.Title}\": {check.State}. {check.Text}");
                }

                return checks;
            }

            if (!waited)
            {
                log($"Waiting up to {ReplicationWait.TotalMinutes:0} minutes for the replication: {refused[0].Text}");
            }

            _wait(TimeSpan.FromSeconds(5));
        }
    }

    private void Exchange(IAdDatabase database, Journal journal, string stage, Action<string> log)
    {
        Save(journal, Phases.Stopping);
        journal.Services = database.Stop().ToList();
        log($"AD DS stopped on {_env.HostName}{(journal.Services.Count > 0 ? $", with {string.Join(", ", journal.Services)}" : string.Empty)}.");
        if (!database.IsClean(database.File))
        {
            throw new InvalidOperationException($"{database.File} was not shut down cleanly, so it could not go back if needed.");
        }

        // The mark first: whatever starts from here on, the old database or the backup's, takes a new invocation ID.
        Save(journal, Phases.Exchanging);
        database.MarkedRestored = true;
        foreach (var folder in database.Folders)
        {
            foreach (var file in database.Files(folder).Where(database.IsEngineFile))
            {
                database.Move(file, _env.Join(_env.Join(folder, PreviousName), FileName(file)));
            }
        }

        database.Replace(_env.Join(stage, DitName), database.File, Old(database));
        Save(journal, Phases.Exchanged);
        log($"{database.File} is the backup's database now; the previous one is kept in {Previous(database)}.");

        var commands = new List<string> { "popups off", "activate instance ntds", "authoritative restore" };
        var increase = journal.VersionIncrease == 100000 ? string.Empty : $" verinc {journal.VersionIncrease}";
        // By objectGUID: ntdsutil garbles names with characters beyond ASCII.
        commands.AddRange(journal.Objects.Select(o => $"restore {(o.Tree ? "subtree" : "object")} \"<GUID={o.Guid:D}>\"{increase}"));
        commands.AddRange(new[] { "quit", "quit" });
        var result = database.Ntdsutil(commands, stage);

        // It ends with 0 even if it restored nothing; its lists name every object as "objectGUID;DN".
        var restored = new HashSet<Guid>(database.Files(stage).Where(f => FileName(f).EndsWith("_objects.txt", StringComparison.OrdinalIgnoreCase))
            .SelectMany(f => database.ReadText(f).Split('\n')).Select(l => Guid.TryParse(l.Split(';')[0].Trim(), out var id) ? id : (Guid?)null).OfType<Guid>());
        var missing = journal.Objects.Where(o => !restored.Contains(o.Guid)).ToList();
        if (missing.Count > 0)
        {
            throw new InvalidOperationException($"ntdsutil did not make {string.Join(", ", missing.Select(o => o.Dn))} authoritative (exit code {result.ExitCode}): {Tail(result.Output)}");
        }

        Save(journal, Phases.Authoritative);
        log($"{restored.Count} object(s) are authoritative (version numbers raised by {journal.VersionIncrease}).");
        database.Start();
        Save(journal, Phases.Started);
    }

    /// <summary>
    /// The DC's own database back in place, AD DS started; says how it ended. Only while AD DS has not run with the
    /// backup's database, or did not start with it.
    /// </summary>
    private string PutBack(IAdDatabase database, Journal journal, Action<string> log)
    {
        try
        {
            var touched = database.Folders.Any(f => database.Files(_env.Join(f, PreviousName)).Count > 0);
            if (database.Running && touched)
            {
                database.Stop();
            }

            if (!database.Running)
            {
                database.MarkedRestored = true;
            }

            if (_env.FileExists(Old(database)))
            {
                // The backup's database and the logs it wrote go; the old database was shut down cleanly.
                foreach (var file in database.Folders.SelectMany(database.Files).Where(database.IsEngineFile).ToList())
                {
                    database.Delete(file);
                }

                var failed = _env.Join(_env.Join(database.Folders[0], StageName), "failed.dit");
                if (_env.FileExists(failed))
                {
                    database.Delete(failed);
                }

                database.Replace(Old(database), database.File, failed);
            }

            foreach (var folder in database.Folders)
            {
                foreach (var file in database.Files(_env.Join(folder, PreviousName)))
                {
                    var target = _env.Join(folder, FileName(file));
                    if (_env.FileExists(target))
                    {
                        database.Delete(target);
                    }

                    database.Move(file, target);
                }
            }

            if (!database.Running)
            {
                database.Start();
            }

            var problems = database.StartDependents(journal.Services);
            CleanFolders(database);
            DeleteJournal();
            var text = $"{_env.HostName} runs with its own database again" + (problems.Count > 0 ? $", but not every service: {string.Join("; ", problems)}." : ".");
            log(text);
            return text;
        }
        catch (Exception ex) when (!(ex is OutOfMemoryException))
        {
            // The journal stays: the next start of the agent tries again.
            var text = $"Putting the database of {_env.HostName} back failed too: {ex.Message.TrimEnd('.')}. AD DS does not run there. The database is {Old(database)}; " +
                "restart the agent's service to try again, or restore the domain controller's VM.";
            log($"Error: {text}");
            return text;
        }
    }

    /// <summary>After AD DS runs: the objects here and on another DC, their memberships, then the old database goes.</summary>
    private void Follow(AdAccount? account, IReadOnlyDictionary<Guid, AdRecord>? selected, Journal journal, AdAuthoritativeReport report, Action<string> log)
    {
        try
        {
            using (var live = Answering(account))
            {
                var root = live.RootDse();
                var domain = root.Text("defaultNamingContext") ?? string.Empty;
                var (others, own) = AdAuthoritativeChecks.DomainControllers(live, root.Text("configurationNamingContext") ?? string.Empty, domain, root.Text("dsServiceName") ?? string.Empty);
                var invocation = own?.Bytes("invocationId") is { Length: 16 } bytes ? new Guid(bytes) : Guid.Empty;
                if (invocation == journal.OldInvocation)
                {
                    Warn(report, log, $"{_env.HostName} kept its invocation ID {invocation}: other domain controllers may ignore its changes (USN rollback). Check the event log Directory Service.");
                }

                foreach (var item in report.Objects)
                {
                    item.Restored = Raised(live, domain, item.Guid, journal.VersionIncrease);
                    if (!item.Restored)
                    {
                        Warn(report, log, $"{item.Dn} is not authoritative on {_env.HostName}: its version numbers are not raised.");
                    }
                }

                Arrive(account, others, domain, selected, journal, report, log);
                Save(journal, Phases.Cleaning);

                // The objects arrive while the replication still runs; its success is noted only at its end.
                var until = _now() + ReplicationWait;
                bool healthy;
                while (!(healthy = Healthy(live, account, others, own?.Guid ?? Guid.Empty, journal.StartedUtc)) && _now() < until)
                {
                    _wait(TimeSpan.FromSeconds(5));
                }

                if (!healthy)
                {
                    Warn(report, log, $"Replication with the other domain controllers is not confirmed in both directions yet. The previous database stays in {Previous(_env.Database!)} until it is; the agent checks again by itself.");
                    return;
                }
            }

            CleanFolders(_env.Database!);
            DeleteJournal();
            log("Replication works in both directions; the previous database and the copy of the backup's are deleted.");
        }
        catch (Exception ex) when (ex is AdDirectoryException || ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException)
        {
            Save(journal, Phases.Cleaning);
            Warn(report, log, $"The backup's database is in place and AD DS runs, but the checks after it did not finish: {ex.Message}");
        }
    }

    /// <summary>LDAP to this DC, once it answers and has synchronized after its start.</summary>
    private IAdDirectory Answering(AdAccount? account)
    {
        var until = _now() + StartWait;
        while (true)
        {
            var last = "it has not synchronized with another domain controller yet";
            try
            {
                var live = _env.ConnectTo(_env.HostName, account);
                try
                {
                    if (live.RootDse().Flag("isSynchronized"))
                    {
                        return live;
                    }
                }
                catch
                {
                    live.Dispose();
                    throw;
                }

                live.Dispose();
            }
            catch (AdDirectoryException ex)
            {
                last = ex.Message;
            }

            if (_now() >= until)
            {
                throw new InvalidOperationException($"AD DS on {_env.HostName} was not ready within {StartWait.TotalMinutes:0} minutes: {last}");
            }

            _wait(TimeSpan.FromSeconds(3));
        }
    }

    private static bool Raised(IAdDirectory directory, string domain, Guid guid, long increase) =>
        directory.Search(domain, AdText.GuidFilter(guid), AdScope.Subtree, new[] { AdReplication.AttributeMetaData, "isDeleted" }, 1, null).Records.FirstOrDefault() is { } record
        && !record.Flag("isDeleted") && AdReplication.Changes(record).Any(c => c.Version > increase);

    /// <summary>Waits until another DC has the objects, and adds the memberships there: it knows the groups as they are now.</summary>
    private void Arrive(AdAccount? account, List<string> others, string domain, IReadOnlyDictionary<Guid, AdRecord>? selected, Journal journal, AdAuthoritativeReport report, Action<string> log)
    {
        var until = _now() + ArrivalWait;
        var reasons = new List<string>();
        while (true)
        {
            reasons.Clear();
            foreach (var other in others)
            {
                try
                {
                    using (var partner = _env.ConnectTo(other, account))
                    {
                        var waiting = report.Objects.Where(o => !Raised(partner, domain, o.Guid, journal.VersionIncrease)).ToList();
                        if (waiting.Count == 0 && (selected is null || selected.Keys.All(k => partner.Search(domain, AdText.GuidFilter(k), AdScope.Subtree, new[] { "objectGUID" }, 1, null).Records.Count > 0)))
                        {
                            foreach (var item in report.Objects)
                            {
                                item.Replicated = true;
                            }

                            log($"{other} has the restored objects.");
                            Memberships(partner, other, domain, selected, report, log);
                            return;
                        }

                        reasons.Add($"{other} does not have them yet");
                    }
                }
                catch (AdDirectoryException ex)
                {
                    reasons.Add($"{other}: {ex.Message.TrimEnd('.')}");
                }
            }

            if (_now() >= until)
            {
                Warn(report, log, $"No other domain controller had the restored objects within {ArrivalWait.TotalMinutes:0} minutes ({string.Join("; ", reasons)}). They follow with the next replication. " +
                    "Group memberships were not added back; run the ordinary restore for the same objects to do that.");
                return;
            }

            _wait(TimeSpan.FromSeconds(5));
        }
    }

    private static void Memberships(IAdDirectory partner, string name, string domain, IReadOnlyDictionary<Guid, AdRecord>? selected, AdAuthoritativeReport report, Action<string> log)
    {
        if (selected is null)
        {
            Warn(report, log, "The agent restarted during the restore, so group memberships were not compared. Run the ordinary restore for the same objects to add missing ones.");
            return;
        }

        var added = 0;
        foreach (var (group, member) in AdAuthoritativeChecks.MissingMemberships(partner, domain, selected, assumeThere: false))
        {
            try
            {
                partner.Modify(group.Dn, new[] { new AdModification(AdModificationKind.Add, "member", member.Dn) });
                added++;
                log($"{member.Dn} is a member of {group.Dn} again (written on {name}).");
            }
            catch (AdDirectoryException ex) when (ex.ResultCode == 20)
            {
                // A member already.
            }
            catch (AdDirectoryException ex)
            {
                Warn(report, log, $"{member.Dn} was not added back to {group.Dn}: {ex.Message}");
            }
        }

        report.Memberships = added;
    }

    /// <summary>Every partition came in without an error since the start, and another DC has fetched from this one since.</summary>
    private bool Healthy(IAdDirectory live, AdAccount? account, List<string> others, Guid settingsId, DateTime since)
    {
        var partitions = live.RootDse().Values("namingContexts").OfType<string>().ToList();
        if (partitions.Any(p => (AdReplication.Inbound(live, p) ?? new List<AdReplication.Neighbor>()).Any(n => n.LastResult != 0)))
        {
            return false;
        }

        var domain = live.RootDse().Text("defaultNamingContext") ?? string.Empty;
        foreach (var other in others)
        {
            try
            {
                using (var partner = _env.ConnectTo(other, account))
                {
                    // A minute of tolerance for the clocks.
                    if ((AdReplication.Inbound(partner, domain) ?? new List<AdReplication.Neighbor>())
                        .Any(n => n.SourceId == settingsId && n.LastResult == 0 && n.LastSuccessUtc > since.AddMinutes(-1)))
                    {
                        return true;
                    }
                }
            }
            catch (AdDirectoryException)
            {
                // The next one.
            }
        }

        return false;
    }

    /// <summary>At agent start: finishes or takes back a restore that a crash, a restart of the agent or a reboot interrupted.</summary>
    public void Recover()
    {
        if (_env.Database is not { } database || ReadJournal() is not { } journal)
        {
            return;
        }

        if (journal.Phase == Phases.Cleaning)
        {
            return;
        }

        var lines = new List<string>();
        void Log(string line)
        {
            _log.Write($"AD job {journal.JobId}: {line}");
            lines.Add(line);
        }

        var result = new AdJobResult { JobId = journal.JobId, Log = lines };
        Log($"The agent restarted during the authoritative restore on {_env.HostName} (step: {journal.Phase}).");
        if (database.BootedUtc > journal.UpdatedUtc)
        {
            // Windows starts AD DS itself.
            var until = _now() + StartWait;
            while (!database.Running && _now() < until)
            {
                _wait(TimeSpan.FromSeconds(3));
            }
        }

        var exchanged = _env.FileExists(Old(database));
        if (!database.Running)
        {
            database.EndNtdsutil(journal.UpdatedUtc);
            result.Error = $"Nothing was restored: the agent restarted during the authoritative restore. {PutBack(database, journal, Log)}";
        }
        else if (!exchanged)
        {
            var services = database.StartDependents(journal.Services);
            CleanFolders(database);
            DeleteJournal();
            result.Error = $"Nothing was restored: the agent restarted before the databases were exchanged. {_env.HostName} runs with its own database" +
                (services.Count > 0 ? $", but not every service: {string.Join("; ", services)}." : ".");
        }
        else
        {
            var report = new AdAuthoritativeReport { Host = _env.HostName, Objects = journal.Objects, Restored = journal.Phase is Phases.Authoritative or Phases.Started };
            result.Authoritative = report;
            journal.StartedUtc = journal.StartedUtc == default ? journal.UpdatedUtc : journal.StartedUtc;
            foreach (var problem in database.StartDependents(journal.Services))
            {
                Warn(report, Log, $"A service that depends on AD DS does not run on {_env.HostName}: {problem}.");
            }

            if (report.Restored)
            {
                Follow(null, null, journal, report, Log);
                result.Success = true;
            }
            else
            {
                Save(journal, Phases.Cleaning);
                result.Error = $"Nothing was restored: {_env.HostName} restarted with the backup's database before the objects were authoritative. The other domain controllers bring it up to date again; then start the restore again.";
                Log(result.Error);
            }
        }

        Keep(result);
    }

    /// <summary>Tries again to delete a previous database that was kept because replication was not confirmed.</summary>
    public void SweepCleanup()
    {
        if (Running || _now() < _nextCleanup || _env.Database is not { } database || ReadJournal() is not { Phase: Phases.Cleaning } journal)
        {
            return;
        }

        _nextCleanup = _now().AddMinutes(5);
        try
        {
            using (var live = _env.ConnectTo(_env.HostName, null))
            {
                var root = live.RootDse();
                var (others, own) = AdAuthoritativeChecks.DomainControllers(live, root.Text("configurationNamingContext") ?? string.Empty, root.Text("defaultNamingContext") ?? string.Empty, root.Text("dsServiceName") ?? string.Empty);
                if (!Healthy(live, null, others, own?.Guid ?? Guid.Empty, journal.StartedUtc))
                {
                    return;
                }
            }

            CleanFolders(database);
            DeleteJournal();
            _log.Write($"Replication of {_env.HostName} works in both directions after the authoritative restore; the previous database is deleted.");
        }
        catch (Exception ex) when (ex is AdDirectoryException || ex is IOException || ex is UnauthorizedAccessException)
        {
            _log.Write($"The previous database of the authoritative restore stays in {Previous(database)} for now: {ex.Message}");
        }
    }

    /// <summary>A result is kept until the server took it: DNS on this DC, and with it the way to the server, may be gone for a while.</summary>
    public void Keep(AdJobResult result) => WriteFile(_resultFile, JsonSerializer.Serialize(result, AgentJson.Options));

    public AdJobResult? Kept => Read<AdJobResult>(_resultFile);

    /// <summary>Posts a kept result. It stays kept when the server cannot be reached or has an error; then the exception goes to the caller.</summary>
    public async Task DeliverAsync(HttpClient http, CancellationToken stop)
    {
        await _delivery.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            if (Running || Kept is not { } result)
            {
                return;
            }

            using (var content = new StringContent(JsonSerializer.Serialize(result, AgentJson.Options), Encoding.UTF8, "application/json"))
            using (var response = await http.PostAsync($"{AgentProtocol.AdJobsPath}/{result.JobId:D}/result", content, stop).ConfigureAwait(false))
            {
                if ((int)response.StatusCode >= 500)
                {
                    return;
                }

                if (!response.IsSuccessStatusCode)
                {
                    _log.Write($"AD job {result.JobId}: the server no longer waits for the result of the authoritative restore ({(int)response.StatusCode}); it is in this log.");
                }
            }

            File.Delete(_resultFile);
        }
        finally
        {
            _delivery.Release();
        }
    }

    private static void Warn(AdAuthoritativeReport report, Action<string> log, string text)
    {
        report.Warnings.Add(text);
        log("Warning: " + text);
    }

    private static string Tail(string text)
    {
        var lines = text.Replace("\r", string.Empty).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        return lines.Count == 0 ? "no output" : string.Join(" ", lines.Skip(Math.Max(0, lines.Count - 5)));
    }

    /// <summary>The name of a file by its Windows or local path.</summary>
    private static string FileName(string path) => path.Split('\\', '/').Last();

    private string Previous(IAdDatabase database) => _env.Join(database.Folders[0], PreviousName);

    private string Old(IAdDatabase database) => _env.Join(Previous(database), DitName);

    private void CleanFolders(IAdDatabase database)
    {
        foreach (var folder in database.Folders.Select(f => _env.Join(f, PreviousName)).Concat(new[] { _env.Join(database.Folders[0], StageName) }))
        {
            if (_env.FolderExists(folder))
            {
                database.DeleteFolder(folder);
            }
        }
    }

    private void Save(Journal journal, string phase)
    {
        journal.Phase = phase;
        journal.UpdatedUtc = _now();
        if (phase == Phases.Started)
        {
            journal.StartedUtc = journal.UpdatedUtc;
        }

        WriteFile(_journalFile, JsonSerializer.Serialize(journal, AgentJson.Options));
    }

    private Journal? ReadJournal() => Read<Journal>(_journalFile);

    private void DeleteJournal()
    {
        if (File.Exists(_journalFile))
        {
            File.Delete(_journalFile);
        }
    }

    private static T? Read<T>(string file)
        where T : class
    {
        foreach (var candidate in new[] { file, file + ".tmp" })
        {
            try
            {
                if (File.Exists(candidate))
                {
                    return JsonSerializer.Deserialize<T>(File.ReadAllText(candidate), AgentJson.Options);
                }
            }
            catch (JsonException)
            {
                // Cut off while it was written: the other one is whole.
            }
        }

        return null;
    }

    /// <summary>Written through to the disk before the next step: a power loss must not leave an older step behind.</summary>
    private static void WriteFile(string file, string content)
    {
        var temporary = file + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var bytes = Encoding.UTF8.GetBytes(content);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(true);
        }

        if (File.Exists(file))
        {
            File.Replace(temporary, file, null);
        }
        else
        {
            File.Move(temporary, file);
        }
    }

    private static class Phases
    {
        public const string Staging = "staging";
        public const string Stopping = "stopping";
        public const string Exchanging = "exchanging";
        public const string Exchanged = "exchanged";
        public const string Authoritative = "authoritative";
        public const string Started = "started";
        public const string Cleaning = "cleaning";
    }

    /// <summary>No account and no password: a recovery works as this computer.</summary>
    private sealed class Journal
    {
        public Guid JobId { get; set; }

        public string Phase { get; set; } = string.Empty;

        public DateTime UpdatedUtc { get; set; }

        public DateTime StartedUtc { get; set; }

        public List<AdAuthoritativeObject> Objects { get; set; } = new List<AdAuthoritativeObject>();

        public List<string> Services { get; set; } = new List<string>();

        public Guid OldInvocation { get; set; }

        public long VersionIncrease { get; set; }
    }
}
