using System.Net.Sockets;
using System.Text.Json;
using Backdafuckup.Agent.Protocol;
using Backdafuckup.Contracts;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;
using Backdafuckup.Smb;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Agents;

/// <summary>
/// Push installation of the agent over SMB 445: the files go to a fixed folder (C$\Program Files\backdafuckup Agent,
/// otherwise ADMIN$\backdafuckup Agent), then the service BackdafuckupAgent is created (Local System, automatic) and
/// started. The .NET 10 build is tried first; if it does not keep running, the .NET Framework 4.8 build replaces it.
/// The agent itself protects its folder, registers the VSS provider and enrolls with the server.
/// When the guest reports no address or none accepts SMB, a platform with guest operations (vSphere: VMware Tools) is
/// used instead: the files are copied through the ESXi host and sc.exe runs in the guest.
/// </summary>
public sealed class AgentDeployer(
    IDbContextFactory<AppDbContext> dbFactory,
    CredentialProtector protector,
    ConnectionManager connections,
    AgentPackages packages,
    AgentSettingsStore settings,
    IRemoteWindowsConnector connector,
    Microsoft.Extensions.Options.IOptions<AgentOptions> options) : IAgentInstaller
{
    private TimeSpan StableTime => options.Value.ServiceStableTime;

    private TimeSpan PollInterval => options.Value.ServicePollInterval;

    public async Task InstallOnHostAsync(string host, Guid credentialId, IOperationLog log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(log);
        var (user, password) = await CredentialAsync(credentialId, cancellationToken).ConfigureAwait(false);
        var builds = new[] { AgentProtocol.BuildNet10, AgentProtocol.BuildNet48 }.Select(packages.Get).OfType<AgentBuild>().ToList();
        if (builds.Count == 0)
        {
            throw new InvalidOperationException($"The backup server has no agent build in {packages.Root} (build it with scripts/build-agent.sh, or set Agent:PackageDirectory).");
        }

        var config = JsonSerializer.SerializeToUtf8Bytes(await settings.CreateAgentConfigAsync(cancellationToken).ConfigureAwait(false), AgentJson.Options);
        await Task.Run(() => Deploy([host.Trim()], user, password, $"the computer {host.Trim()}", builds, config, log, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private async Task<(string User, string Password)> CredentialAsync(Guid credentialId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var credential = await db.Credentials.AsNoTracking().FirstOrDefaultAsync(c => c.Id == credentialId && c.Kind == CredentialKind.Windows, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The Windows credentials no longer exist.");
        return (credential.Username, protector.Unprotect(credential.ProtectedSecret));
    }

    public async Task InstallAsync(Guid connectionId, string vmNativeId, string vmName, Guid credentialId, IOperationLog log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(log);
        var (user, password) = await CredentialAsync(credentialId, cancellationToken).ConfigureAwait(false);

        await using var hypervisor = await connections.OpenAsync(connectionId, cancellationToken).ConfigureAwait(false);
        var addresses = await hypervisor.GetGuestAddressesAsync(vmNativeId, cancellationToken).ConfigureAwait(false);
        var guest = hypervisor as IGuestOperations;
        if (addresses.Count == 0 && guest is null)
        {
            throw new InvalidOperationException($"VM {vmName} reports no IP address to its platform: are the guest tools (XCP-ng guest tools or VMware Tools) installed and the VM running?");
        }

        var builds = new[] { AgentProtocol.BuildNet10, AgentProtocol.BuildNet48 }.Select(packages.Get).OfType<AgentBuild>().ToList();
        if (builds.Count == 0)
        {
            throw new InvalidOperationException($"The backup server has no agent build in {packages.Root} (build it with scripts/build-agent.sh, or set Agent:PackageDirectory).");
        }

        var config = JsonSerializer.SerializeToUtf8Bytes(await settings.CreateAgentConfigAsync(cancellationToken).ConfigureAwait(false), AgentJson.Options);
        string why;
        if (addresses.Count == 0)
        {
            why = $"VM {vmName} reports no IP address to vCenter";
        }
        else
        {
            try
            {
                await Task.Run(() => Deploy(addresses, user, password, $"VM {vmName}", builds, config, log, cancellationToken), cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (SmbUnreachableException ex) when (guest is not null)
            {
                why = ex.Message.TrimEnd('.');
            }
        }

        if (await guest!.CheckGuestOperationsAsync(vmNativeId, cancellationToken).ConfigureAwait(false) is { } unavailable)
        {
            throw new InvalidOperationException($"{why}, and the installation through VMware Tools is not possible either: {unavailable}");
        }

        log.Info($"Agent installation in VM {vmName}: {why}; installing through VMware Tools (guest operations) as {user}.");
        await DeployThroughGuestAsync(guest, vmNativeId, vmName, new GuestLogin(user, password), builds, config, log, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The same steps as over SMB, through the platform's guest operations: copy, sc.exe create, start, watch.</summary>
    private async Task DeployThroughGuestAsync(
        IGuestOperations guest, string vmId, string vmName, GuestLogin login, List<AgentBuild> builds, byte[] config, IOperationLog log, CancellationToken cancellationToken)
    {
        const string folder = @"C:\Program Files\backdafuckup Agent";
        if (await RunInGuestAsync(guest, vmId, login, GuestSc, $"query {AgentProtocol.ServiceName}", cancellationToken).ConfigureAwait(false) == 0)
        {
            log.Info($"Replacing the existing agent service in VM {vmName}.");
            await RemoveInGuestAsync(guest, vmId, login, cancellationToken).ConfigureAwait(false);
        }

        await guest.CreateDirectoryAsync(vmId, login, folder, cancellationToken).ConfigureAwait(false);
        for (var i = 0; i < builds.Count; i++)
        {
            var build = builds[i];
            foreach (var file in build.Files)
            {
                var stream = File.OpenRead(Path.Combine(build.Directory, file.Name));
                await using (stream.ConfigureAwait(false))
                {
                    await guest.UploadFileAsync(vmId, login, $@"{folder}\{file.Name}", stream, stream.Length, cancellationToken).ConfigureAwait(false);
                }
            }

            // Last: the enrollment secret only lands next to complete program files.
            await guest.UploadFileAsync(vmId, login, $@"{folder}\{AgentProtocol.ConfigFile}", new MemoryStream(config), config.Length, cancellationToken).ConfigureAwait(false);
            log.Info($"Copied the agent ({build.Name}, {build.Version}, {build.Files.Count} file(s)) into VM {vmName} at {folder} through VMware Tools.");

            var created = await RunInGuestAsync(guest, vmId, login, GuestSc,
                $"create {AgentProtocol.ServiceName} binPath= \"\\\"{folder}\\{AgentProtocol.ExecutableName}\\\" run\" start= auto DisplayName= \"{AgentProtocol.ServiceDisplayName}\"",
                cancellationToken).ConfigureAwait(false);
            if (created != 0)
            {
                throw new InvalidOperationException(created == 5
                    ? $"sc.exe in VM {vmName} may not create the agent service as {login.UserName} (error 5, access denied). With User Account Control on, programs that VMware Tools " +
                      "start for an account other than the built-in Administrator may run without administrator rights: use that account, or install over SMB."
                    : $"sc.exe create {AgentProtocol.ServiceName} in VM {vmName} ended with exit code {created}.");
            }

            await RunInGuestAsync(guest, vmId, login, GuestSc, $"start {AgentProtocol.ServiceName}", cancellationToken).ConfigureAwait(false);
            var (running, status) = await WatchInGuestAsync(guest, vmId, login, cancellationToken).ConfigureAwait(false);
            if (running)
            {
                log.Info($"The agent service runs in VM {vmName} ({build.Name} build) in {folder}; it now registers with the backup server.");
                return;
            }

            var next = i + 1 < builds.Count ? $" Trying the {builds[i + 1].Name} build." : string.Empty;
            log.Warning($"The {build.Name} build does not keep running in VM {vmName} ({status}).{next}");
            await RemoveInGuestAsync(guest, vmId, login, cancellationToken).ConfigureAwait(false);
        }

        throw new InvalidOperationException($"The agent does not start in VM {vmName}; see {folder}\\{AgentProtocol.LogFile} and the Windows event log there.");
    }

    private const string GuestSc = @"C:\Windows\System32\sc.exe";

    private const string GuestCmd = @"C:\Windows\System32\cmd.exe";

    /// <summary>0 running, 2 stopped, 1 anything else (pending, gone): one program run per look.</summary>
    private static string StateQuery => $"/c sc.exe query {AgentProtocol.ServiceName} | findstr /c:\"RUNNING\" >nul && exit 0 || " +
        $"(sc.exe query {AgentProtocol.ServiceName} | findstr /c:\"STOPPED\" >nul && exit 2 || exit 1)";

    private async Task<(bool Running, string Status)> WatchInGuestAsync(IGuestOperations guest, string vmId, GuestLogin login, CancellationToken cancellationToken)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var runningSince = TimeSpan.MinValue;
        while (watch.Elapsed < StableTime + TimeSpan.FromSeconds(20))
        {
            var state = await RunInGuestAsync(guest, vmId, login, GuestCmd, StateQuery, cancellationToken).ConfigureAwait(false);
            if (state == 2)
            {
                return (false, "the service stopped");
            }

            if (state == 0)
            {
                if (runningSince == TimeSpan.MinValue)
                {
                    runningSince = watch.Elapsed;
                }
                else if (watch.Elapsed - runningSince >= StableTime)
                {
                    return (true, "running");
                }
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }

        return (false, "did not reach a stable running state");
    }

    private async Task RemoveInGuestAsync(IGuestOperations guest, string vmId, GuestLogin login, CancellationToken cancellationToken)
    {
        await RunInGuestAsync(guest, vmId, login, GuestSc, $"stop {AgentProtocol.ServiceName}", cancellationToken).ConfigureAwait(false);
        for (var i = 0; i < 30 && await RunInGuestAsync(guest, vmId, login, GuestCmd, StateQuery, cancellationToken).ConfigureAwait(false) == 0; i++)
        {
            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }

        await RunInGuestAsync(guest, vmId, login, GuestSc, $"delete {AgentProtocol.ServiceName}", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs a program in the guest and waits for its exit code (at most two minutes).</summary>
    private async Task<int> RunInGuestAsync(IGuestOperations guest, string vmId, GuestLogin login, string program, string arguments, CancellationToken cancellationToken)
    {
        var pid = await guest.StartProgramAsync(vmId, login, program, arguments, cancellationToken).ConfigureAwait(false);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            if (await guest.GetExitCodeAsync(vmId, login, pid, cancellationToken).ConfigureAwait(false) is { } exitCode)
            {
                return exitCode;
            }

            if (watch.Elapsed > TimeSpan.FromMinutes(2))
            {
                throw new TimeoutException($"{Path.GetFileName(program)} {arguments} (process {pid}) did not end within two minutes in the guest.");
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>No address of the guest accepts SMB: the installation may go through guest operations instead.</summary>
    private sealed class SmbUnreachableException(string message) : InvalidOperationException(message);

    /// <param name="place">"VM name" or "the computer host", for the log.</param>
    private void Deploy(IReadOnlyList<string> addresses, string user, string password, string place, List<AgentBuild> builds, byte[] config, IOperationLog log, CancellationToken cancellationToken)
    {
        using var remote = Connect(addresses, user, password, log);
        log.Info($"Agent installation on {place}: connected to {remote.Target}:445 as {user}.");
        var (share, folder, local) = remote.HasShare("C$")
            ? ("C$", @"Program Files\backdafuckup Agent", @"C:\Program Files\backdafuckup Agent")
            : ("ADMIN$", "backdafuckup Agent", @"%SystemRoot%\backdafuckup Agent");
        using var services = remote.Services();
        if (services.Query(AgentProtocol.ServiceName) is not { } existing)
        {
            DeployFiles(remote, services, place, share, folder, local, builds, config, log, cancellationToken);
            return;
        }

        log.Info($"Replacing the existing agent service on {remote.Target} ({existing.StateName}).");
        Remove(services, cancellationToken);
        try
        {
            DeployFiles(remote, services, place, share, folder, local, builds, config, log, cancellationToken);
        }
        catch (IOException)
        {
            // The copy failed with the old agent's service already removed: it comes back with the files that are there,
            // so the computer is not left without an agent.
            try
            {
                if (services.Query(AgentProtocol.ServiceName) is null)
                {
                    services.Create(AgentProtocol.ServiceName, AgentProtocol.ServiceDisplayName, $"\"{local}\\{AgentProtocol.ExecutableName}\" run");
                }

                services.Start(AgentProtocol.ServiceName);
                log.Warning($"The agent service on {remote.Target} was created again with the files in {local} and started; it updates itself from this server.");
            }
            catch (Exception ex) when (ex is ScmException or IOException)
            {
                log.Warning($"The agent service on {remote.Target} could not be started again: {ex.Message}");
            }

            throw;
        }
    }

    private void DeployFiles(IRemoteWindows remote, IRemoteServices services, string place, string share, string folder, string local, List<AgentBuild> builds, byte[] config,
        IOperationLog log, CancellationToken cancellationToken)
    {
        remote.CreateDirectory(share, folder);
        for (var i = 0; i < builds.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var build = builds[i];
            foreach (var file in build.Files)
            {
                using var stream = File.OpenRead(Path.Combine(build.Directory, file.Name));
                remote.WriteFile(share, $@"{folder}\{file.Name}", stream);
            }

            // Last: the enrollment secret only lands next to complete program files.
            remote.WriteFile(share, $@"{folder}\{AgentProtocol.ConfigFile}", new MemoryStream(config));
            log.Info($"Copied the agent ({build.Name}, {build.Version}, {build.Files.Count} file(s)) to \\\\{remote.Target}\\{share}\\{folder}.");

            services.Create(AgentProtocol.ServiceName, AgentProtocol.ServiceDisplayName, $"\"{local}\\{AgentProtocol.ExecutableName}\" run");
            var (running, status) = StartAndWatch(services, cancellationToken);
            if (running)
            {
                log.Info($"The agent service runs on {remote.Target} ({build.Name} build) in {local}; it now registers with the backup server.");
                return;
            }

            var next = i + 1 < builds.Count ? $" Trying the {builds[i + 1].Name} build." : string.Empty;
            log.Warning($"The {build.Name} build does not keep running on {remote.Target} ({status}).{next}");
            Remove(services, cancellationToken);
        }

        throw new InvalidOperationException(
            $"The agent does not start on {place} ({remote.Target}); see {local}\\{AgentProtocol.LogFile} and the Windows event log there.");
    }

    private IRemoteWindows Connect(IReadOnlyList<string> addresses, string user, string password, IOperationLog log)
    {
        var errors = new List<string>();
        foreach (var address in addresses)
        {
            try
            {
                return connector.Connect(address, user, password, TimeSpan.FromSeconds(20));
            }
            catch (UnauthorizedAccessException ex)
            {
                // A logon failure is the same on every address of the VM.
                throw new InvalidOperationException(ex.Message, ex);
            }
            catch (Exception ex) when (ex is IOException or SocketException)
            {
                errors.Add(ex.Message);
                log.Info($"Agent installation: {ex.Message}");
            }
        }

        throw new SmbUnreachableException($"None of the guest's addresses ({string.Join(", ", addresses)}) accepted an SMB connection on port 445: {string.Join(" ", errors)}");
    }

    private (bool Running, string Status) StartAndWatch(IRemoteServices services, CancellationToken cancellationToken) =>
        RemoteServiceControl.StartAndWatch(services, AgentProtocol.ServiceName, StableTime, PollInterval, cancellationToken);

    private void Remove(IRemoteServices services, CancellationToken cancellationToken) =>
        RemoteServiceControl.Remove(services, AgentProtocol.ServiceName, PollInterval, cancellationToken);
}

/// <summary>Installs the agent into the VMs of a deployment session (one task per VM) and waits for each to report.</summary>
public sealed class AgentDeploymentRunner(
    IAgentInstaller installer,
    AgentService agents,
    SessionTracker tracker,
    SessionEventWriter events,
    TimeProvider time,
    Proxies.HostAgentDeployer hostAgents)
{
    public async Task<(SessionState State, string Summary)> RunAsync(SessionEntity session, CancellationToken cancellationToken)
    {
        var request = JsonSerializer.Deserialize<InstallAgentsDto>(session.Parameters ?? "null")
            ?? throw new InvalidOperationException("The deployment session has no parameters.");
        var failed = 0;
        var warnings = 0;
        var hostAgentTasks = 0;

        // Hyper-V hosts: the proxy agent as host agent; a cluster's other nodes follow, each as a task of its own.
        var hyperV = new Queue<string>((request.HyperVHosts ?? []).Select(h => h.Trim()).Where(h => h.Length > 0));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (hyperV.TryDequeue(out var host))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!seen.Add(host))
            {
                continue;
            }

            hostAgentTasks++;
            var task = await tracker.AddTaskAsync(session.Id, host, host, cancellationToken).ConfigureAwait(false);
            var log = events.CreateLog(session.Id, task.Id, host);
            await tracker.UpdateTaskAsync(task.Id, t => { t.State = SessionState.Running; t.StartedUtc = time.GetUtcNow(); t.Attempt = 1; }, CancellationToken.None).ConfigureAwait(false);
            var state = SessionState.Succeeded;
            string? error = null;
            try
            {
                var agent = await hostAgents.InstallAsync(host, request.CredentialId, log, cancellationToken).ConfigureAwait(false);
                if (hostAgents.NodesWithoutAgent(agent) is { Count: > 0 } nodes)
                {
                    log.Info($"The other nodes of {agent.Host.Cluster!.Name} without a host agent follow: {string.Join(", ", nodes)}.");
                    foreach (var node in nodes)
                    {
                        hyperV.Enqueue(node);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                state = SessionState.Failed;
                error = ex.Message;
                log.Error($"Host agent installation failed: {ex.Message}");
            }

            failed += state == SessionState.Failed ? 1 : 0;
            await tracker.UpdateTaskAsync(task.Id, t => { t.State = state; t.Error = error; t.EndedUtc = time.GetUtcNow(); t.Progress = 100; }, CancellationToken.None).ConfigureAwait(false);
        }

        var hosts = request.Hosts ?? [];
        foreach (var host in hosts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var task = await tracker.AddTaskAsync(session.Id, host, host, cancellationToken).ConfigureAwait(false);
            var log = events.CreateLog(session.Id, task.Id, host);
            var started = time.GetUtcNow();
            await tracker.UpdateTaskAsync(task.Id, t => { t.State = SessionState.Running; t.StartedUtc = started; t.Attempt = 1; }, CancellationToken.None).ConfigureAwait(false);
            SessionState state;
            string? error = null;
            try
            {
                await installer.InstallOnHostAsync(host, request.CredentialId, log, cancellationToken).ConfigureAwait(false);
                var agent = await agents.WaitForHostAsync(host, started, agents.Options.InstallWaitTimeout, cancellationToken).ConfigureAwait(false);
                if (agent is null)
                {
                    state = SessionState.Warning;
                    error = $"Installed, but the agent did not report within {agents.Options.InstallWaitTimeout.TotalMinutes:0} minutes (address under Guest agents → Settings, port 9555 from {host}).";
                    log.Warning(error);
                }
                else
                {
                    state = SessionState.Succeeded;
                    log.Info($"The agent on {agent.HostName} ({agent.RemoteAddress}) is online: {agent.OsName}, {agent.Build} build" +
                        (agent.ComputerId is not null ? "; it is listed under Computers." : agent.VmNativeId is not null ? "; it runs in a VM of a connected pool, so it is that VM's agent (add it under Computers to back it up as a computer)." : "."));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                state = SessionState.Failed;
                error = ex.Message;
                log.Error($"Agent installation failed: {ex.Message}");
            }

            failed += state == SessionState.Failed ? 1 : 0;
            warnings += state == SessionState.Warning ? 1 : 0;
            await tracker.UpdateTaskAsync(task.Id, t => { t.State = state; t.Error = error; t.EndedUtc = time.GetUtcNow(); t.Progress = 100; }, CancellationToken.None).ConfigureAwait(false);
        }

        foreach (var vm in request.Vms)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var task = await tracker.AddTaskAsync(session.Id, vm.NativeId, vm.Name, cancellationToken).ConfigureAwait(false);
            var log = events.CreateLog(session.Id, task.Id, vm.Name);
            await tracker.UpdateTaskAsync(task.Id, t => { t.State = SessionState.Running; t.StartedUtc = time.GetUtcNow(); t.Attempt = 1; }, CancellationToken.None).ConfigureAwait(false);
            SessionState state;
            string? error = null;
            try
            {
                await installer.InstallAsync(request.ConnectionId, vm.NativeId, vm.Name, request.CredentialId, log, cancellationToken).ConfigureAwait(false);
                var agent = await agents.WaitForVmAsync(vm.NativeId, agents.Options.InstallWaitTimeout, cancellationToken).ConfigureAwait(false);
                if (agent is null)
                {
                    state = SessionState.Warning;
                    error = $"Installed, but the agent did not report within {agents.Options.InstallWaitTimeout.TotalMinutes:0} minutes (address under Guest agents → Settings, port 9555 from the guest).";
                    log.Warning(error);
                }
                else
                {
                    state = SessionState.Succeeded;
                    log.Info($"The agent on {agent.HostName} ({agent.RemoteAddress}) is online: {agent.OsName}, {agent.Build} build, VSS provider {agent.VssProvider}.");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                state = SessionState.Failed;
                error = ex.Message;
                log.Error($"Agent installation failed: {ex.Message}");
            }

            failed += state == SessionState.Failed ? 1 : 0;
            warnings += state == SessionState.Warning ? 1 : 0;

            await tracker.UpdateTaskAsync(task.Id, t => { t.State = state; t.Error = error; t.EndedUtc = time.GetUtcNow(); t.Progress = 100; }, CancellationToken.None).ConfigureAwait(false);
        }

        var total = request.Vms.Count + hosts.Count + hostAgentTasks;
        var summary = $"{total - failed} of {total} agent(s) installed" + (warnings > 0 ? $", {warnings} not reporting yet." : ".");
        var result = failed == total ? SessionState.Failed : failed + warnings > 0 ? SessionState.Warning : SessionState.Succeeded;
        return (result, summary);
    }
}
