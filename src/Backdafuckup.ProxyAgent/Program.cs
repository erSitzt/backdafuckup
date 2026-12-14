using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Core.Arrays;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Proxies;
using Backdafuckup.Core.Tls;
using Backdafuckup.Proxy;
using Backdafuckup.Proxy.Windows;

namespace Backdafuckup.ProxyAgent;

/// <summary>
/// The backup proxy agent of backdafuckup, for Linux and Windows.
/// <list type="bullet">
/// <item><c>backdafuckup-proxy enroll --server URL --proxy ID --token TOKEN --pins SPKI</c>: exchanges the console's
/// one-time install token for the proxy's own key and writes agent.json (Linux: /etc/backdafuckup-proxy, mode 600;
/// Windows: %ProgramData%\backdafuckup-proxy, SYSTEM and Administrators only).</item>
/// <item><c>backdafuckup-proxy run [--console]</c> (the systemd or Windows service): connects to the server and carries
/// out its commands.</item>
/// <item><c>backdafuckup-proxy install --server URL --proxy ID --token TOKEN --pins SPKI</c> (Windows, as administrator):
/// copies itself to %ProgramFiles%\backdafuckup Proxy, enrolls, and installs and starts the service.</item>
/// <item><c>backdafuckup-proxy uninstall</c> (Windows): stops and removes the service, its key, log and program.</item>
/// <item><c>backdafuckup-proxy devices</c>: lists the disks it would report.</item>
/// <item><c>backdafuckup-proxy prepare-san [--dry-run]</c>: makes the settings SAN access needs (as root or
/// administrator), see <see cref="SanPreparation"/> and <see cref="WindowsSanPreparation"/>.</item>
/// <item><c>backdafuckup-proxy prepare-repository-disk --name N --target IQN --portals P[,P] --serial S --size BYTES [--dry-run]</c>
/// (Linux, as root): makes a blank LUN a repository disk, see <see cref="LinuxRepositoryDisks"/>. The agent runs it as a
/// transient systemd unit when the console asks for it.</item>
/// </list>
/// The agent trusts exactly the server's key (its SHA-256 pin).
/// </summary>
internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var version = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?";
        var configPath = Option(args, "--config") ?? Environment.GetEnvironmentVariable("BDFU_PROXY_CONFIG") ?? AgentPaths.Config;

        // Started by the Windows service manager: the service runs the same loop and stops it.
        if (OperatingSystem.IsWindows() && args.FirstOrDefault() is "run" or null && !Environment.UserInteractive && !args.Contains("--console"))
        {
            WindowsAgent.RunService(token => RunAsync(configPath, version, code =>
            {
                if (OperatingSystem.IsWindows())
                {
                    WindowsAgent.StopForUpdate(code);
                }
            }, token));
            return 0;
        }

        using var stop = new CancellationTokenSource();
        using var sigterm = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            stop.Cancel();
        });
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };

        try
        {
            switch (args.FirstOrDefault())
            {
                case "devices":
                    foreach (var device in await Devices().ListAsync(stop.Token).ConfigureAwait(false))
                    {
                        Console.WriteLine($"{device.Path}  {device.SizeBytes} bytes  serial {device.Serial ?? "-"}  {device.Model}");
                    }

                    return 0;
                case "enroll":
                    return await EnrollAsync(EnrollArguments(args), configPath, stop.Token).ConfigureAwait(false);
                case "prepare-san":
                    return OperatingSystem.IsWindows()
                        ? await new WindowsSanPreparation(PowerShell.Through(), Console.WriteLine).RunAsync(args.Contains("--dry-run"), stop.Token).ConfigureAwait(false)
                        : await new SanPreparation(Console.WriteLine).RunAsync(args.Contains("--dry-run"), stop.Token).ConfigureAwait(false);
                case "prepare-repository-disk" when !OperatingSystem.IsWindows():
                    return await PrepareRepositoryDiskAsync(args, stop.Token).ConfigureAwait(false);
                case "remove-repository-disk" when !OperatingSystem.IsWindows():
                {
                    var removed = await new LinuxRepositoryDisks(new LinuxBlockDevices())
                        .RemoveAsync(Option(args, "--name") ?? throw new ArgumentException("--name is missing."), args.Contains("--dry-run"), stop.Token).ConfigureAwait(false);
                    foreach (var line in removed.Output)
                    {
                        Console.WriteLine(line);
                    }

                    return removed.Succeeded ? 0 : 1;
                }

                case "remount-repository-disk" when !OperatingSystem.IsWindows():
                    foreach (var line in await new LinuxRepositoryDisks(new LinuxBlockDevices())
                                 .RemountAsync(Option(args, "--name") ?? throw new ArgumentException("--name is missing."), "backdafuckup-proxy.service", stop.Token).ConfigureAwait(false))
                    {
                        Console.WriteLine(line);
                    }

                    return 0;
                case "vmfs-check":
                    return await VmfsCheckAsync(stop.Token).ConfigureAwait(false);
                case "install" when OperatingSystem.IsWindows():
                    var install = EnrollArguments(args);
                    return await WindowsAgent.InstallAsync(token => EnrollAsync(install, AgentPaths.Config, token), stop.Token).ConfigureAwait(false);
                case "uninstall" when OperatingSystem.IsWindows():
                    return await WindowsAgent.UninstallAsync(stop.Token).ConfigureAwait(false);
                case "run" or null:
                    return await RunAsync(configPath, version, code => Environment.Exit(code), stop.Token).ConfigureAwait(false);
                default:
                    Console.Error.WriteLine("Usage: backdafuckup-proxy enroll --server URL --proxy ID --token TOKEN --pins SPKI | run [--console] | devices | prepare-san [--dry-run] | vmfs-check " +
                                            "| install --server URL --proxy ID --token TOKEN --pins SPKI (Windows) | uninstall (Windows) [--config FILE]");
                    return 2;
            }
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
    }

    /// <summary>
    /// Whether the VMFS reader works in this build: its native library is loaded (from the agent's resources) and asked to
    /// open an empty device, which it refuses as no VMFS volume.
    /// </summary>
    private static async Task<int> VmfsCheckAsync(CancellationToken cancellationToken)
    {
        NativeLibraries.Register(Console.WriteLine);
        try
        {
            await using var volume = await new Backdafuckup.Vmfs.OpenVmfsReader().OpenVolumeAsync(new EmptyDevice(), "an empty test device", cancellationToken).ConfigureAwait(false);
            Console.Error.WriteLine("VMFS reader: an empty device was taken for a VMFS volume.");
            return 1;
        }
        catch (VmfsRefusedException ex)
        {
            Console.WriteLine($"VMFS reader: OpenVmfs {Backdafuckup.Vmfs.OpenVmfsReader.LibraryVersion}, native library loaded ({ex.Kind}: {ex.Message}).");
            return 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            Console.Error.WriteLine($"VMFS reader: its native library does not load: {ex.Message}");
            return 1;
        }
    }

    /// <summary>16 MiB of zeros.</summary>
    private sealed class EmptyDevice : Backdafuckup.Core.DataMover.IDiskReader
    {
        public long Capacity => 16L << 20;

        public string TransportName => "test";

        public int MaxRequestBytes => 1 << 20;

        public int MaxConcurrentRequests => 1;

        public ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            destination.Span.Clear();
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>The arguments of enroll and install.</summary>
    /// <param name="PrepareSan">False: written into the settings, so the agent leaves the SAN policy alone (Hyper-V host agents).</param>
    private sealed record Enrollment(Uri Server, Guid ProxyId, string Token, string[] Pins, bool? PrepareSan = null);

    /// <summary>
    /// Enrolls with the enroll.json next to agent.json, if there is one: what the server copied there when it installed
    /// the agent itself (over SMB, on a Hyper-V host). The folder is protected first; the file is deleted after.
    /// </summary>
    private static async Task EnrollPushedAsync(string configPath, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(configPath))!;
        var pending = Path.Combine(directory, ProxyAgentProtocol.PushedEnrollmentFile);
        if (!File.Exists(pending))
        {
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            WindowsAgent.ProtectDirectory(directory);
        }

        var pushed = JsonSerializer.Deserialize<PushedEnrollment>(await File.ReadAllTextAsync(pending, cancellationToken).ConfigureAwait(false), ProxyAgentProtocol.Json)
                     ?? throw new ArgumentException($"{pending} is empty.");
        var refusal = string.Empty;
        var code = await EnrollAsync(new Enrollment(ServerUri(pushed.Server), pushed.ProxyId, pushed.Token, [.. pushed.Pins], pushed.PrepareSan), configPath, cancellationToken,
            message => refusal = message).ConfigureAwait(false);
        File.Delete(pending);
        if (code != 0)
        {
            throw new InvalidOperationException($"The enrollment the server left in {pending} was refused: {refusal} Install the agent again from the server.");
        }

        AgentLog.Write($"Enrolled with the install token the server left in {pending} (removed).");
    }

    private static Enrollment EnrollArguments(string[] args)
    {
        var server = ServerUri(Option(args, "--server") ?? throw new ArgumentException("--server is missing (the backup server's address, e.g. https://backup01.corp.example:9555/)."));
        var proxyId = Guid.TryParse(Option(args, "--proxy"), out var id) ? id : throw new ArgumentException("--proxy is missing or no proxy id.");
        var token = Option(args, "--token") ?? throw new ArgumentException("--token is missing (the install token the console showed).");
        var pins = (Option(args, "--pins") ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (server.Scheme == "https" && pins.Length == 0)
        {
            throw new ArgumentException("--pins is missing: the agent trusts only the server's key, so it needs its SHA-256 (the console's command has it).");
        }

        return new Enrollment(server, proxyId, token, pins);
    }

    private static async Task<int> EnrollAsync(Enrollment enrollment, string configPath, CancellationToken cancellationToken, Action<string>? error = null)
    {
        error ??= Console.Error.WriteLine;
        var (server, proxyId, token, pins, prepareSan) = enrollment;

        using var handler = new SocketsHttpHandler();
        if (pins.Length > 0)
        {
            handler.SslOptions.RemoteCertificateValidationCallback = CertificatePinning.CreateValidator(TlsTrustMode.Pinned, pins);
        }

        using var http = new HttpClient(handler) { BaseAddress = server, Timeout = TimeSpan.FromSeconds(60) };
        using var response = await http.PostAsJsonAsync(ProxyAgentProtocol.EnrollPath, new EnrollProxyRequestDto(proxyId, token, Environment.MachineName), cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            error($"{server} refused the enrollment: HTTP {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)}");
            return 1;
        }

        var enrolled = await response.Content.ReadFromJsonAsync<EnrollProxyResponseDto>(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("The server answered the enrollment without a key.");
        var config = new AgentConfig(server.ToString(), proxyId, enrolled.AgentKey, pins, prepareSan);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(configPath))!);
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            // On Windows the folder admits only SYSTEM and Administrators (the install protects it).
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        await using (var file = new FileStream(configPath, options))
        {
            await JsonSerializer.SerializeAsync(file, config, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        Console.WriteLine(OperatingSystem.IsWindows()
            ? $"Enrolled as proxy {proxyId} of {server}; settings in {configPath}."
            : $"Enrolled as proxy {proxyId} of {server}; settings in {configPath}. Start the service: systemctl enable --now backdafuckup-proxy");
        return 0;
    }

    /// <summary>
    /// The data port for other proxies (stage 5). On Windows the agent lets it through the firewall itself: one inbound rule
    /// for this program and port, added once.
    /// </summary>
    private static async Task<ProxyDataPort> OpenDataPortAsync(Backdafuckup.Storage.Remote.RepositoryHost host)
    {
        var port = int.TryParse(Environment.GetEnvironmentVariable("BDFU_PROXY_DATA_PORT"), out var configured) && configured is > 0 and < 65536 ? configured : ProxyDataPort.DefaultPort;
        var data = ProxyDataPort.Open(host, line => AgentLog.Write($"repository: {line}"), port);
        if (OperatingSystem.IsWindows() && Environment.ProcessPath is { } program)
        {
            var script =
                "$name = 'backdafuckup-proxy-data'; " +
                "if (-not (Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue)) { " +
                $"New-NetFirewallRule -Name $name -DisplayName 'backdafuckup proxy data port (TCP {port})' -Direction Inbound -Protocol TCP -LocalPort {port} " +
                $"-Program '{program.Replace("'", "''", StringComparison.Ordinal)}' -Action Allow -Profile Any | Out-Null; 'added' }}";
            var (code, output) = await PowerShell.Through()(script, CancellationToken.None).ConfigureAwait(false);
            if (code != 0)
            {
                AgentLog.Write($"repository: the firewall rule for the data port could not be added ({output.Trim()}); other proxies may not reach it.");
            }
            else if (output.Contains("added", StringComparison.Ordinal))
            {
                AgentLog.Write($"repository: firewall rule backdafuckup-proxy-data added (inbound TCP {port} for {program}).");
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            await OpenLinuxFirewallAsync(port).ConfigureAwait(false);
        }

        return data;
    }

    /// <summary>
    /// On Linux the data port is let through an active host firewall (ufw or firewalld) the same way, as root through
    /// systemd-run (the service's sandbox keeps /etc read-only). Without one nothing is done; what fails is logged with the
    /// command to run by hand.
    /// </summary>
    private static async Task OpenLinuxFirewallAsync(int port)
    {
        static Task<(int ExitCode, string Output)> Root(params string[] command) =>
            Commands.RunAsync("systemd-run", ["--wait", "--pipe", "--collect", "--quiet", .. command], CancellationToken.None);

        var rule = $"{port}/tcp";
        var (ufwCode, ufw) = await Root("ufw", "status").ConfigureAwait(false);
        if (ufwCode == 0 && ufw.Contains("Status: active", StringComparison.Ordinal))
        {
            if (ufw.Contains(rule, StringComparison.Ordinal))
            {
                return;
            }

            var (code, output) = await Root("ufw", "allow", rule, "comment", "backdafuckup proxy data port").ConfigureAwait(false);
            AgentLog.Write(code == 0
                ? $"repository: ufw lets the data port through now (inbound TCP {port})."
                : $"repository: ufw is active and the data port could not be let through ({output.Trim()}); other proxies and computers may not reach it. By hand: ufw allow {rule}");
            return;
        }

        var (stateCode, state) = await Root("firewall-cmd", "--state").ConfigureAwait(false);
        if (stateCode != 0 || !state.Contains("running", StringComparison.Ordinal) || (await Root("firewall-cmd", $"--query-port={rule}").ConfigureAwait(false)).ExitCode == 0)
        {
            return;
        }

        var (runtime, runtimeOutput) = await Root("firewall-cmd", $"--add-port={rule}").ConfigureAwait(false);
        var (permanent, permanentOutput) = await Root("firewall-cmd", "--permanent", $"--add-port={rule}").ConfigureAwait(false);
        AgentLog.Write(runtime == 0 && permanent == 0
            ? $"repository: firewalld lets the data port through now (inbound TCP {port})."
            : $"repository: firewalld is running and the data port could not be let through ({(runtimeOutput + " " + permanentOutput).Trim()}); other proxies and computers may not reach it. "
              + $"By hand: firewall-cmd --add-port={rule} && firewall-cmd --permanent --add-port={rule}");
    }

    /// <summary>The agent's loop; <paramref name="restart"/> ends the process for the service manager to start the updated program.</summary>
    private static async Task<int> RunAsync(string configPath, string version, Action<int> restart, CancellationToken cancellationToken)
    {
        await EnrollPushedAsync(configPath, cancellationToken).ConfigureAwait(false);
        if (!File.Exists(configPath))
        {
            throw new ArgumentException($"{configPath} does not exist: enroll the proxy first (backdafuckup-proxy enroll …, the command the console shows).");
        }

        var config = JsonSerializer.Deserialize<AgentConfig>(await File.ReadAllTextAsync(configPath, cancellationToken).ConfigureAwait(false))
            ?? throw new ArgumentException($"{configPath} is empty.");
        var server = ServerUri(config.ServerUrl);
        AgentLog.Write($"backdafuckup proxy {version} ({ProxyPlatforms.Current}), server {server}, proxy {config.ProxyId}");
        var program = Environment.ProcessPath;
        var hash = ProxySelfUpdate.RunningHash();
        if (hash is not null && program is not null)
        {
            ProxySelfUpdate.RemoveReplaced(program);
        }

        var prepare = config.PrepareSan is not false && Environment.GetEnvironmentVariable("BDFU_PROXY_PREPARE_SAN") != "0" && program is not null;
        Func<ProxyAgentMessage, Task>? update = hash is null || program is null ? null : offer => UpdateAsync(server, config, program, offer, restart);
        // Installed as a service (as for the update): its service manager starts it again after it ends.
        Action? restartAgent = update is null ? null : () => restart(OperatingSystem.IsWindows() ? WindowsAgent.RestartExitCode : 0);
        // The tape role (off until the console turns tape on for this proxy): the machine's tape drives and changers.
        // The tape drives the server opens here are known to the repository host too: an archive file of a tape job goes
        // from a repository on this proxy to its own drive (tape on the proxy).
        var tapeDevices = new Backdafuckup.Tape.Agent.LocalTapeDevices();
        await using var tape = new ProxyTapeRole(
            new Backdafuckup.Tape.Devices.LocalTapeHost($"proxy {Environment.MachineName}"),
            ct => ConnectAsync(new Uri(server, ProxyAgentProtocol.TapePath(config.ProxyId)), config.AgentKey, config.ServerPins, ct),
            server.ToString(), version, line => AgentLog.Write($"tape: {line}")) { Local = tapeDevices };
        // Repository disks (Linux): blank LUNs made into mounted file systems for repositories; a repository on one opens
        // only while it is mounted.
        var localDisks = OperatingSystem.IsWindows() || program is null ? null : new LinuxRepositoryDisks(new LinuxBlockDevices());
        IRepositoryDisks? disks = OperatingSystem.IsWindows()
            ? new WindowsRepositoryDisks(PowerShell.Through(), new Win32Disks(), Path.Combine(AgentPaths.DataDirectory, "repository-disks.json"), WindowsSetup.ServiceName)
            : localDisks is null ? null : new TransientUnitRepositoryDisks(localDisks, program!, restart);
        var watch = localDisks is null ? Task.CompletedTask : Task.Run(() => WatchRepositoryDisksAsync(localDisks, program!, cancellationToken), CancellationToken.None);

        // The repository role (spec 2026-11-24-1246): repositories on this machine, served to the server while it says so;
        // disks the server had this agent open are backed up into them right here (stage 3, direct).
        ProxyAgentClient? agentClient = null;
        // Stage 4: also disks on array snapshot LUNs open here (LVHD, VMFS) and the hypervisor's NBD exports.
        NativeLibraries.Register(line => AgentLog.Write(line));
        var direct = new ProxyDirectDiskBackup(handle => agentClient?.Device(handle), line => AgentLog.Write($"repository: {line}"), new Backdafuckup.Vmfs.OpenVmfsReader());
        // Stage 5: disks read here go into another proxy's repository through its data port, and this proxy opens one while it
        // holds repositories (port BDFU_PROXY_DATA_PORT, 9556 by default).
        await using var repositories = new ProxyRepositoryRole(
            new Backdafuckup.Storage.Remote.RepositoryHost(
                log: line => AgentLog.Write($"repository: {line}"), checkPath: disks is null ? null : disks.PathRefusal, direct: direct, connectData: ProxyDataPort.ConnectAsync,
                tapeArchives: new ProxyTapeArchives(tapeDevices, line => AgentLog.Write($"tape: {line}")),
                objectStores: Backdafuckup.Storage.S3.S3ObjectStore.FromArgs, objectStoreCache: AgentPaths.ObjectStoreCache),
            (session, lane, lanes, ct) => ConnectAsync(new Uri(server, ProxyAgentProtocol.RepositoryPath(config.ProxyId, session, lane, lanes)), config.AgentKey, config.ServerPins, ct),
            line => AgentLog.Write(line),
            OpenDataPortAsync);
        ProxyAgentClient client;
        if (OperatingSystem.IsWindows())
        {
            // A physical Windows server with SAN access: no HotAdd; the server's existing iSCSI sessions; disks by WWN, read-only.
            var powershell = PowerShell.Through();
            var (uuid, serial) = await WindowsHostFacts.ReadAsync(powershell, cancellationToken).ConfigureAwait(false);

            // A Hyper-V host (the role's management service is there): its VMs, checkpoints and disks for the server, and the
            // instant recoveries it presents (served again right away after a restart of the agent).
            var hyperV = File.Exists(Path.Combine(Environment.SystemDirectory, "vmms.exe"))
                ? new Backdafuckup.Proxy.HyperV.WindowsHyperVHost(powershell, new Backdafuckup.Proxy.HyperV.VirtualDiskApi(), AgentLog.Write)
                : null;
            var instant = hyperV is null ? null : new Backdafuckup.Proxy.HyperV.InstantRecoveries(
                hyperV, AgentPaths.DataDirectory,
                // A tunnel that ends waits a few seconds at most for the server's close: it may have closed its end already.
                async (stream, token, ct) => System.Net.WebSockets.WebSocketStream.Create(
                    await ConnectAsync(new Uri(server, ProxyAgentProtocol.TunnelPath(config.ProxyId, stream)), token, config.ServerPins, ct).ConfigureAwait(false),
                    System.Net.WebSockets.WebSocketMessageType.Binary, TimeSpan.FromSeconds(5)),
                line => AgentLog.Write($"instant recovery: {line}"));
            instant?.Resume();
            client = new ProxyAgentClient(
                new ProxyAgentSettings(server, config.ProxyId, config.AgentKey),
                new ProxyHostInfo(Environment.MachineName, uuid, serial, Addresses(), version, hash, ProxyPlatforms.Windows, HotAdd: false, Interfaces: HostInterfaces.Current(),
                    ReadNetwork: () => new ProxyHostNetwork(Addresses(), HostInterfaces.Current())),
                new WindowsBlockDevices(new Win32Disks(AgentLog.Write), powershell),
                (uri, bearer, ct) => ConnectAsync(uri, bearer, config.ServerPins, ct),
                AgentLog.Write,
                new WindowsIscsiInitiator(powershell),
                ct => WindowsSanCheck.CheckAsync(powershell, ct),
                update,
                prepare ? ct => new WindowsSanPreparation(powershell, line => AgentLog.Write($"prepare-san: {line}")).RunAsync(dryRun: false, ct) : null,
                tape.SetAsync,
                repositories,
                disks,
                new UnsupportedTapeIscsi(),
                restartAgent,
                () => tapeDevices.Any ? "a tape drive is in use" : instant is { Count: > 0 } ? $"{instant.Count} instant recovery VM(s) run from this host's agent" : null,
                hyperV,
                instant);
        }
        else
        {
            client = new ProxyAgentClient(
                new ProxyAgentSettings(server, config.ProxyId, config.AgentKey),
                new ProxyHostInfo(Environment.MachineName, ReadDmi("product_uuid"), ReadDmi("product_serial"), Addresses(), version, hash, ProxyPlatforms.Linux, Interfaces: HostInterfaces.Current(),
                    ReadNetwork: () => new ProxyHostNetwork(Addresses(), HostInterfaces.Current())),
                new LinuxBlockDevices(),
                (uri, bearer, ct) => ConnectAsync(uri, bearer, config.ServerPins, ct),
                AgentLog.Write,
                new IscsiadmInitiator(),
                ct => SanSelfCheck.CheckAsync(null, ct),
                update,
                prepare ? ct => PrepareSanAsync(program!, ct) : null,
                tape.SetAsync,
                repositories,
                disks,
                new LinuxTapeIscsi(devicesOpen: () => tapeDevices.Any),
                restartAgent,
                () => tapeDevices.Any ? "a tape drive is in use" : null);
        }

        agentClient = client;
        await client.RunAsync(cancellationToken).ConfigureAwait(false);
        await watch.ConfigureAwait(false);
        AgentLog.Write("Stopped.");
        return 0;
    }

    /// <summary>
    /// Keeps the repository disks usable without anyone on the proxy: their targets get the longer iSCSI timeout, and a
    /// disk whose XFS shut down after a long path loss is mounted again (a transient unit stops the agent, remounts, and
    /// starts it) once its LUN answers, at most every <see cref="LinuxRepositoryDisks.RemountPause"/> per disk.
    /// </summary>
    private static async Task WatchRepositoryDisksAsync(LinuxRepositoryDisks disks, string program, CancellationToken cancellationToken)
    {
        var timeoutsChecked = DateTimeOffset.MinValue;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    if (DateTimeOffset.UtcNow - timeoutsChecked > TimeSpan.FromMinutes(10))
                    {
                        await disks.EnsureTimeoutsAsync(cancellationToken).ConfigureAwait(false);
                        timeoutsChecked = DateTimeOffset.UtcNow;
                    }

                    foreach (var name in disks.NeedingRemount())
                    {
                        if (disks.LastRemount(name) is { } last && DateTimeOffset.UtcNow - last < LinuxRepositoryDisks.RemountPause)
                        {
                            continue;
                        }

                        AgentLog.Write($"Repository disk {name}: its file system was shut down after I/O errors and the LUN answers again; mounting it again (the agent restarts).");
                        var (code, output) = await Commands.RunAsync("systemd-run",
                            ["--no-block", "--collect", "--quiet", "--unit", $"backdafuckup-proxy-remount-{name}", program, "remount-repository-disk", "--name", name], cancellationToken)
                            .ConfigureAwait(false);
                        if (code != 0)
                        {
                            AgentLog.Write($"Repository disk {name}: systemd-run for the remount failed ({code}): {output.Trim()}");
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    AgentLog.Write($"Repository disks: {ex.Message}");
                }

                await Task.Delay(TimeSpan.FromMinutes(1), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The agent stops.
        }
    }

    /// <summary>The disks of this platform.</summary>
    private static IBlockDevices Devices() =>
        OperatingSystem.IsWindows() ? new WindowsBlockDevices(new Win32Disks(), PowerShell.Through()) : new LinuxBlockDevices();

    /// <summary>
    /// Downloads the server's program file (with the agent key, the server's certificate pinned), swaps it in and ends
    /// the process: systemd (exit 0, Restart=always) or the Windows service recovery (exit code 3) starts the new one.
    /// </summary>
    private static async Task UpdateAsync(Uri server, AgentConfig config, string program, ProxyAgentMessage offer, Action<int> restart)
    {
        try
        {
            var handler = new SocketsHttpHandler();
            if (config.ServerPins.Count > 0)
            {
                handler.SslOptions.RemoteCertificateValidationCallback = CertificatePinning.CreateValidator(TlsTrustMode.Pinned, config.ServerPins);
            }

            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
            http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", config.AgentKey);
            await ProxySelfUpdate.InstallAsync(http, new Uri(server, offer.Path!), program, offer.SizeBytes!.Value, offer.Sha256!, CancellationToken.None).ConfigureAwait(false);
            AgentLog.Write($"Agent updated to version {offer.AgentVersion} ({program}); restarting.");
            restart(OperatingSystem.IsWindows() ? WindowsAgent.RestartExitCode : 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or InvalidDataException or TaskCanceledException)
        {
            AgentLog.Write($"Agent update to version {offer.AgentVersion} from {server} failed: {ex.Message}. The agent keeps running; the update is offered again at the next connection.");
        }
    }

    private static async Task<WebSocket> ConnectAsync(Uri uri, string bearer, IReadOnlyList<string> pins, CancellationToken cancellationToken)
    {
        var target = new UriBuilder(uri) { Scheme = uri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws" }.Uri;
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + bearer);
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(60);
        if (pins.Count > 0)
        {
            socket.Options.RemoteCertificateValidationCallback = CertificatePinning.CreateValidator(TlsTrustMode.Pinned, pins);
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await socket.ConnectAsync(target, timeout.Token).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static Uri ServerUri(string url) =>
        Uri.TryCreate(url.EndsWith('/') ? url : url + "/", UriKind.Absolute, out var server) && server.Scheme is "https" or "http"
            ? server
            : throw new ArgumentException($"The server address is not an https:// address: {url}");

    /// <summary>The machine's SMBIOS fields (root only), which name the proxy's VM in the hypervisor.</summary>
    private static string? ReadDmi(string name)
    {
        try
        {
            return File.ReadAllText(Path.Combine("/sys/class/dmi/id", name)).Trim() is { Length: > 0 } value ? value : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static List<string> Addresses() =>
        [.. NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork || (a.Address.AddressFamily == AddressFamily.InterNetworkV6 && !a.Address.IsIPv6LinkLocal))
            .Select(a => a.Address.ToString())];

    private static string? Option(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    /// <summary>agent.json (<see cref="AgentPaths.Config"/>).</summary>
    /// <param name="PrepareSan">False: the agent leaves the machine's settings alone (an admin runs prepare-san, or sets them).</param>
    private sealed record AgentConfig(string ServerUrl, Guid ProxyId, string AgentKey, IReadOnlyList<string> ServerPins, bool? PrepareSan = null);

    /// <summary>prepare-repository-disk: the preparation itself, as root (the agent starts it through systemd-run).</summary>
    private static async Task<int> PrepareRepositoryDiskAsync(string[] args, CancellationToken cancellationToken)
    {
        if (!args.Contains("--dry-run") && !Environment.IsPrivilegedProcess)
        {
            Console.Error.WriteLine("prepare-repository-disk partitions, formats and mounts a LUN: run it as root.");
            return 2;
        }

        var request = new RepositoryDiskRequest(
            Option(args, "--name") ?? throw new ArgumentException("--name is missing."),
            (Option(args, "--portals") ?? throw new ArgumentException("--portals is missing.")).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            Option(args, "--target") ?? throw new ArgumentException("--target is missing."),
            Option(args, "--serial") ?? throw new ArgumentException("--serial is missing."),
            long.TryParse(Option(args, "--size"), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var size) ? size : throw new ArgumentException("--size is missing or no number of bytes."));
        var result = await new LinuxRepositoryDisks(new LinuxBlockDevices()).PrepareAsync(request, args.Contains("--dry-run"), cancellationToken).ConfigureAwait(false);
        foreach (var line in result.Output)
        {
            Console.WriteLine(line);
        }

        return result.Succeeded ? 0 : 1;
    }

    /// <summary>
    /// The agent's repository disks: scanning, listing and the path check in the agent; the preparation as root in a
    /// transient systemd unit (the service's sandbox keeps /etc/systemd and the devices' file systems out of reach),
    /// after which the agent restarts so that its service may write to the new mount.
    /// </summary>
    private sealed class TransientUnitRepositoryDisks(LinuxRepositoryDisks local, string program, Action<int> restart) : IRepositoryDisks
    {
        public IReadOnlyList<ProxyRepositoryDisk> List() => local.List();

        public string? PathRefusal(string path) => local.PathRefusal(path);

        public Task<IReadOnlyList<ProxyDiskCandidate>> ScanAsync(IReadOnlyList<string> portals, string targetIqn, CancellationToken cancellationToken) =>
            local.ScanAsync(portals, targetIqn, cancellationToken);

        public async Task<RepositoryDiskResult> PrepareAsync(RepositoryDiskRequest request, bool dryRun, CancellationToken cancellationToken)
        {
            if (dryRun)
            {
                return await local.PrepareAsync(request, dryRun: true, cancellationToken).ConfigureAwait(false);
            }

            if (LinuxRepositoryDisks.NameRefusal(request.Name) is { } refusal)
            {
                return new RepositoryDiskResult(false, [$"Refused: {refusal}"], null);
            }

            var (code, output) = await Commands.RunAsync("systemd-run",
            [
                "--wait", "--pipe", "--collect", "--quiet", "--unit", $"backdafuckup-proxy-repository-disk-{request.Name}", program, "prepare-repository-disk",
                "--name", request.Name, "--target", request.TargetIqn, "--portals", string.Join(',', request.Portals), "--serial", request.Serial,
                "--size", request.SizeBytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ], cancellationToken).ConfigureAwait(false);
            var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            if (code == Commands.NotFound)
            {
                lines.Add("Failed: systemd-run is missing: the agent can prepare repository disks only on a machine with systemd.");
            }

            var disk = local.List().FirstOrDefault(d => d.Name == request.Name);
            var succeeded = code == 0 && disk is not null;
            if (succeeded)
            {
                lines.Add("The agent restarts in a few seconds, so that its service may write to the new disk.");
                _ = Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(3), CancellationToken.None).ConfigureAwait(false);
                    AgentLog.Write($"Restarting for repository disk {request.Name}.");
                    restart(0);
                }, CancellationToken.None);
            }
            else if (code != 0 && !lines.Any(l => l.StartsWith("Refused:", StringComparison.Ordinal) || l.StartsWith("Failed:", StringComparison.Ordinal)))
            {
                lines.Add($"Failed: prepare-repository-disk ended with exit code {code}.");
            }

            return new RepositoryDiskResult(succeeded, lines, disk);
        }

        public async Task<RepositoryDiskResult> RemoveAsync(string name, bool dryRun, CancellationToken cancellationToken)
        {
            if (dryRun)
            {
                return await local.RemoveAsync(name, dryRun: true, cancellationToken).ConfigureAwait(false);
            }

            if (LinuxRepositoryDisks.NameRefusal(name) is { } refusal)
            {
                return new RepositoryDiskResult(false, [$"Refused: {refusal}"], null);
            }

            var (code, output) = await Commands.RunAsync("systemd-run",
                ["--wait", "--pipe", "--collect", "--quiet", "--unit", $"backdafuckup-proxy-repository-disk-{name}", program, "remove-repository-disk", "--name", name],
                cancellationToken).ConfigureAwait(false);
            var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            var succeeded = code == 0 && local.List().All(d => d.Name != name);
            if (succeeded)
            {
                lines.Add("The agent restarts in a few seconds, without the disk.");
                _ = Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(3), CancellationToken.None).ConfigureAwait(false);
                    AgentLog.Write($"Restarting after removing repository disk {name}.");
                    restart(0);
                }, CancellationToken.None);
            }
            else if (code != 0 && !lines.Any(l => l.StartsWith("Refused:", StringComparison.Ordinal) || l.StartsWith("Failed:", StringComparison.Ordinal)))
            {
                lines.Add($"Failed: remove-repository-disk ended with exit code {code}.");
            }

            return new RepositoryDiskResult(succeeded, lines, null);
        }
    }

    /// <summary>
    /// Runs prepare-san as a transient systemd unit: the service's own sandbox (ProtectSystem=strict) keeps /etc/lvm
    /// read-only, a transient unit started by systemd does not. Its output goes into the agent's log. Without
    /// systemd-run, prepare-san runs in the agent and leaves what it cannot write to the admin.
    /// </summary>
    private static async Task PrepareSanAsync(string program, CancellationToken cancellationToken)
    {
        var (code, output) = await Commands.RunAsync(
            "systemd-run", ["--wait", "--pipe", "--collect", "--quiet", "--unit", "backdafuckup-proxy-prepare-san", program, "prepare-san"], cancellationToken).ConfigureAwait(false);
        if (code == Commands.NotFound)
        {
            await new SanPreparation(line => AgentLog.Write($"prepare-san: {line.Trim()}")).RunAsync(dryRun: false, cancellationToken).ConfigureAwait(false);
            return;
        }

        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            AgentLog.Write($"prepare-san: {line}");
        }
    }
}
