using System.Collections.Concurrent;
using System.Net.WebSockets;
using Backdafuckup.Nbd;

namespace Backdafuckup.Proxy;

/// <summary>Where the proxy agent connects to and as whom.</summary>
/// <param name="ServerUrl">The backup server, e.g. https://backup01.corp.example:9555/.</param>
public sealed record ProxyAgentSettings(Uri ServerUrl, Guid ProxyId, string AgentKey);

/// <summary>What the agent tells the server about the machine it runs on.</summary>
/// <param name="Platform">Where the agent runs (<see cref="Core.Proxies.ProxyPlatforms"/>); null: this process's.</param>
/// <param name="HotAdd">Whether it offers HotAdd: only the Linux agent, which may run in a VM.</param>
/// <param name="Interfaces">Its network interfaces (for the data path view); null: not reported.</param>
/// <param name="ReadNetwork">
/// Reads the addresses and interfaces as they are now, for each hello and each <see cref="ProxyMessageTypes.Network"/>
/// question (a card added while the agent runs); null: <paramref name="Addresses"/> and <paramref name="Interfaces"/> stay.
/// </param>
public sealed record ProxyHostInfo(
    string HostName, string? SmbiosUuid, string? BiosSerial, IReadOnlyList<string> Addresses, string AgentVersion, string? FilesHash, string? Platform = null, bool HotAdd = true,
    IReadOnlyList<Core.Proxies.HostInterface>? Interfaces = null, Func<ProxyHostNetwork>? ReadNetwork = null);

/// <summary>A machine's addresses and network interfaces at one moment.</summary>
public sealed record ProxyHostNetwork(IReadOnlyList<string> Addresses, IReadOnlyList<Core.Proxies.HostInterface>? Interfaces);

/// <summary>
/// The proxy agent's side of the control connection: connects out to the server (and again after a break), reports
/// itself and its devices, and carries out the server's commands. All decisions stay on the server.
/// </summary>
/// <param name="connect">Opens a WebSocket to a URL with a bearer token (TLS pinning is the caller's business).</param>
/// <param name="iscsi">The iSCSI initiator for SAN access; null: none.</param>
/// <param name="sanCheck">The SAN self-check (null: SAN access is offered only with an initiator and passes no check).</param>
/// <param name="update">Installs the server's program file (a self-update) and restarts the agent; null: the agent does not update itself.</param>
/// <param name="prepareSan">
/// Makes the settings SAN access needs (<see cref="SanPreparation"/>), so that a proxy works without anyone on it; run
/// once for each new set of missing settings, never while a disk is open. Null: the agent changes nothing.
/// </param>
/// <param name="tape">Turns the tape role on or off when the server says so (<see cref="ProxyTapeRole.SetAsync"/>); null: the agent has none.</param>
/// <param name="repositories">The repository role (<see cref="ProxyRepositoryRole"/>): its connection on or off as the server says, and whether it is busy (no self-update then); null: none.</param>
/// <param name="disks">The machine's repository disks (<see cref="IRepositoryDisks"/>); null: the agent prepares none.</param>
/// <param name="restart">Ends the agent for its service manager to start it again (<see cref="ProxyMessageTypes.Restart"/>); null: it cannot restart itself.</param>
/// <param name="otherWork">
/// Other work on the machine a restart or an update must not cut off (tape devices open, instant recoveries presented),
/// or null when there is none.
/// </param>
/// <param name="hyperV">The Hyper-V host this agent runs on; null: none.</param>
/// <param name="instant">The instant recoveries this Hyper-V host presents (the instant-* operations); null: none.</param>
public sealed class ProxyAgentClient(
    ProxyAgentSettings settings, ProxyHostInfo host, IBlockDevices devices, Func<Uri, string, CancellationToken, Task<WebSocket>> connect, Action<string> log,
    IIscsiInitiator? iscsi = null, Func<CancellationToken, Task<IReadOnlyList<string>>>? sanCheck = null, Func<ProxyAgentMessage, Task>? update = null,
    Func<CancellationToken, Task>? prepareSan = null, Func<bool, Task>? tape = null, ProxyRepositoryRole? repositories = null, IRepositoryDisks? disks = null,
    ITapeIscsi? tapeIscsi = null, Action? restart = null, Func<string?>? otherWork = null, HyperV.IHyperVHost? hyperV = null, HyperV.InstantRecoveries? instant = null)
{
    private readonly ConcurrentDictionary<string, OpenHandle> _handles = new(StringComparer.Ordinal);

    /// <summary>1 once a restart was accepted: no new command runs until the agent has ended.</summary>
    private int _restarting;

    /// <summary>The missing settings the last preparation ran for (or left behind): not tried again until they change.</summary>
    private string? _preparedFor;

    /// <summary>A device the server had this agent open, by its handle (a repository on this proxy backs it up directly); null if not open.</summary>
    public IOpenDevice? Device(string handle) => _handles.TryGetValue(handle, out var open) ? open.Device : null;

    /// <summary>Runs until cancelled; a lost connection is opened again after a growing pause (1 s to 30 s).</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var pause = TimeSpan.FromSeconds(1);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(cancellationToken).ConfigureAwait(false);
                pause = TimeSpan.FromSeconds(1);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or HttpRequestException or InvalidDataException or OperationCanceledException)
            {
                log($"Connection to {settings.ServerUrl} lost: {ex.Message}. Connecting again in {pause.TotalSeconds:0} s.");
            }

            try
            {
                await Task.Delay(pause, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            pause = TimeSpan.FromSeconds(Math.Min(30, pause.TotalSeconds * 2));
        }

        foreach (var handle in _handles.Keys.ToList())
        {
            await CloseAsync(handle, deleteDevice: false, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>One control connection, until the server or the network ends it.</summary>
    public async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        using var socket = await connect(new Uri(settings.ServerUrl, ProxyAgentProtocol.ControlPath(settings.ProxyId)), settings.AgentKey, cancellationToken).ConfigureAwait(false);
        using var send = new SemaphoreSlim(1, 1);
        using var session = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // The server waits 30 s for the hello: a step that takes long is named in the log.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var slow = new List<string>();
        void Took(string step)
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(2))
            {
                slow.Add($"{step} {clock.Elapsed.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} s");
            }

            clock.Restart();
        }

        var (initiator, sanRefusal) = await EnsureSanAsync(cancellationToken).ConfigureAwait(false);
        Took("SAN check");
        if (sanRefusal is not null && iscsi is not null)
        {
            log($"No SAN access: {sanRefusal.Replace("\n", "; ", StringComparison.Ordinal)}" +
                (prepareSan is null ? " (backdafuckup-proxy prepare-san makes these settings)." : " (left after the agent's own preparation; see above)."));
        }

        var network = Network();
        Took("network");
        var hyperVHost = await HyperVFactsAsync(cancellationToken).ConfigureAwait(false);
        Took("Hyper-V facts");
        var repositoryDisks = disks?.List();
        Took("repository disks");
        var deviceList = await devices.ListAsync(cancellationToken).ConfigureAwait(false);
        Took("disks");
        if (slow.Count > 0)
        {
            log($"The hello to the server took long: {string.Join(", ", slow)}.");
        }

        await ProxyAgentProtocol.SendAsync(socket, send, new ProxyAgentMessage
        {
            Type = ProxyMessageTypes.Hello,
            ProtocolVersion = ProxyAgentProtocol.Version,
            AgentVersion = host.AgentVersion,
            Platform = host.Platform ?? Core.Proxies.ProxyPlatforms.Current,
            FilesHash = host.FilesHash,
            HostName = host.HostName,
            SmbiosUuid = host.SmbiosUuid,
            BiosSerial = host.BiosSerial,
            Addresses = network.Addresses,
            Interfaces = network.Interfaces,
            Capabilities =
            [
                .. host.HotAdd ? [ProxyAgentProtocol.CapabilityHotAdd] : Array.Empty<string>(),
                ProxyAgentProtocol.CapabilityNbd,
                .. sanRefusal is null ? [ProxyAgentProtocol.CapabilitySan] : Array.Empty<string>(),
                .. tape is not null ? [ProxyAgentProtocol.CapabilityTape] : Array.Empty<string>(),
                .. repositories is not null ? [ProxyAgentProtocol.CapabilityRepository, ProxyAgentProtocol.CapabilityCopyLocal, ProxyAgentProtocol.CapabilityRepositoryEncryption, ProxyAgentProtocol.CapabilityRepositoryObjectLock] : Array.Empty<string>(),
                .. repositories?.Host.ReadsSources == true ? [ProxyAgentProtocol.CapabilityDirectSources] : Array.Empty<string>(),
                .. repositories?.Host.HoldsObjectStores == true ? [ProxyAgentProtocol.CapabilityRepositoryObjectStore] : Array.Empty<string>(),
                .. repositories is { Host.WritesElsewhere: true, CanListen: true } ? [ProxyAgentProtocol.CapabilityProxyToProxy, ProxyAgentProtocol.CapabilityCopyPush] : Array.Empty<string>(),
                .. repositories is { CanListen: true } ? [ProxyAgentProtocol.CapabilityAgentUpload] : Array.Empty<string>(),
                .. disks is not null ? [ProxyAgentProtocol.CapabilityRepositoryDisks] : Array.Empty<string>(),
                .. tape is not null && tapeIscsi is not null and not UnsupportedTapeIscsi ? [ProxyAgentProtocol.CapabilityTapeIscsi] : Array.Empty<string>(),
                .. hyperVHost is not null ? [ProxyAgentProtocol.CapabilityHyperV, ProxyAgentProtocol.CapabilityHyperVGuestState] : Array.Empty<string>(),
                // Its checkpoints' VHDX files, read here into a repository (this one's, or another proxy's through the data port).
                .. hyperVHost is not null && repositories?.Host.ReadsSources == true ? [ProxyAgentProtocol.CapabilityHyperVVhdx] : Array.Empty<string>(),
            ],
            HyperVHost = hyperVHost,
            RepositoryDisks = repositoryDisks,
            Devices = deviceList,
            InitiatorName = initiator,
            SanRefusal = sanRefusal,
            OpenHandles = _handles.IsEmpty ? null : [.. _handles.Keys],
        }, cancellationToken).ConfigureAwait(false);
        log($"Connected to {settings.ServerUrl} as proxy {settings.ProxyId}{(_handles.IsEmpty ? null : $" with {_handles.Count} disk(s) still open")}.");

        var running = new List<Task>();
        running.Add(Task.Run(() => WatchSanAsync(initiator, sanRefusal, session), CancellationToken.None));
        try
        {
            while (await ProxyAgentProtocol.ReceiveAsync(socket, session.Token).ConfigureAwait(false) is { } command)
            {
                running.RemoveAll(t => t.IsCompleted);
                running.Add(Task.Run(() => HandleAsync(socket, send, command, session.Token), CancellationToken.None));
            }
        }
        finally
        {
            await session.CancelAsync().ConfigureAwait(false);
            try
            {
                await Task.WhenAll(running).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException)
            {
                // The connection ended while commands ran.
            }
        }
    }

    /// <summary>How often the SAN state (initiator name, self-check) is read again while connected.</summary>
    internal static TimeSpan SanRecheckInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The SAN state, after the machine was prepared for SAN access if something is missing that no preparation has
    /// run for yet (an admin installed open-iscsi, say). Never while a disk is open.
    /// </summary>
    private async Task<(string? Initiator, string? Refusal)> EnsureSanAsync(CancellationToken cancellationToken)
    {
        var state = await SanStateAsync(cancellationToken).ConfigureAwait(false);
        if (state.Refusal is null || prepareSan is null || iscsi is null || state.Refusal == _preparedFor || !_handles.IsEmpty)
        {
            return state;
        }

        _preparedFor = state.Refusal;
        log($"No SAN access yet ({state.Refusal.Replace("\n", "; ", StringComparison.Ordinal)}): preparing this machine (prepare-san).");
        try
        {
            await prepareSan(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log($"prepare-san failed: {ex.Message}");
        }

        state = await SanStateAsync(cancellationToken).ConfigureAwait(false);
        _preparedFor = state.Refusal;
        return state;
    }

    /// <summary>The initiator name and every reason why the proxy offers no SAN access, one per line (null: it does).</summary>
    private async Task<(string? Initiator, string? Refusal)> SanStateAsync(CancellationToken cancellationToken)
    {
        if (iscsi is null)
        {
            return (null, "no iSCSI initiator (open-iscsi) is installed");
        }

        var problems = new List<string>();
        var initiator = await iscsi.InitiatorNameAsync(cancellationToken).ConfigureAwait(false);
        if (initiator is null)
        {
            problems.Add(await iscsi.InitiatorProblemAsync(cancellationToken).ConfigureAwait(false) ?? "no iSCSI initiator name");
        }

        if (sanCheck is not null)
        {
            problems.AddRange(await sanCheck(cancellationToken).ConfigureAwait(false));
        }

        return (initiator, problems.Count == 0 ? null : string.Join('\n', problems));
    }

    /// <summary>
    /// Reads the SAN state again every so often; when it changed (open-iscsi installed, the LVM settings made) and no disk
    /// is open, the connection is ended so that the next one tells the server (the console shows it within a minute).
    /// </summary>
    private async Task WatchSanAsync(string? initiator, string? refusal, CancellationTokenSource session)
    {
        try
        {
            while (!session.IsCancellationRequested)
            {
                await Task.Delay(SanRecheckInterval, session.Token).ConfigureAwait(false);
                var (now, nowRefusal) = await EnsureSanAsync(session.Token).ConfigureAwait(false);
                if ((now, nowRefusal) != (initiator, refusal) && _handles.IsEmpty)
                {
                    log($"SAN access changed ({nowRefusal?.Replace("\n", "; ", StringComparison.Ordinal) ?? $"available, initiator {now}"}); connecting again to tell the server.");
                    await session.CancelAsync().ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task HandleAsync(WebSocket socket, SemaphoreSlim send, ProxyAgentMessage command, CancellationToken cancellationToken)
    {
        ProxyAgentMessage reply;
        try
        {
            // A restart was accepted: nothing new starts that the exit would cut off.
            reply = Volatile.Read(ref _restarting) == 1 ? Error(command, $"{host.HostName}: the agent is restarting") : await RunCommandAsync(command, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or WebSocketException or HttpRequestException or TimeoutException)
        {
            reply = Error(command, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Anything else is answered too: without a reply the server would wait for its timeout and then only say so.
            log($"{command.Type} failed: {ex}");
            reply = Error(command, $"{ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            await ProxyAgentProtocol.SendAsync(socket, send, reply, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The server is gone; it repeats what it still needs after reconnecting.
        }
    }

    /// <summary>Repository connection on or off, as the server says.</summary>
    private async Task<ProxyAgentMessage> RepositoriesAsync(ProxyAgentMessage command)
    {
        await repositories!.SetAsync(command.TapeEnabled == true, command.Listen == true).ConfigureAwait(false);
        return repositories.DataPort is { } data ? Reply(command) with { DataPort = data.Port, DataKey = data.Pin } : Reply(command);
    }

    /// <summary>Tape on or off, as the server says: the role opens or closes its tape channel.</summary>
    private async Task<ProxyAgentMessage> TapeAsync(ProxyAgentMessage command)
    {
        await tape!(command.TapeEnabled == true).ConfigureAwait(false);
        return Reply(command);
    }

    /// <summary>Starts the self-update the server offered (when no disk is open) and replies at once; the update ends with a restart.</summary>
    /// <summary>The addresses and interfaces now; those of the start if they cannot be read (logged).</summary>
    private ProxyHostNetwork Network()
    {
        if (host.ReadNetwork is { } read)
        {
            try
            {
                return read();
            }
            catch (Exception ex) when (ex is System.Net.NetworkInformation.NetworkInformationException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                log($"Reading this machine's network interfaces failed: {ex.Message}; reporting those of the agent's start.");
            }
        }

        return new ProxyHostNetwork(host.Addresses, host.Interfaces);
    }

    private async Task<ProxyAgentMessage> RunCommandAsync(ProxyAgentMessage command, CancellationToken cancellationToken) => command.Type switch
    {
        ProxyMessageTypes.Rescan => await RescanAsync(command, cancellationToken).ConfigureAwait(false),
        ProxyMessageTypes.WaitDevice => await WaitDeviceAsync(command, cancellationToken).ConfigureAwait(false),
        ProxyMessageTypes.Open => await OpenAsync(command, cancellationToken).ConfigureAwait(false),
        ProxyMessageTypes.Tunnel => await TunnelAsync(command, cancellationToken).ConfigureAwait(false),
        ProxyMessageTypes.Release => await ReleaseAsync(command, cancellationToken).ConfigureAwait(false),
        ProxyMessageTypes.IscsiLogin => await IscsiLoginAsync(command, cancellationToken).ConfigureAwait(false),
        ProxyMessageTypes.IscsiProbe => iscsi is null
            ? Error(command, $"{host.HostName} has no iSCSI initiator")
            : Reply(command) with { PortalReach = await iscsi.ProbeAsync(command.Portals ?? [], cancellationToken).ConfigureAwait(false), Addresses = NetworkAddresses.Ipv4() },
        ProxyMessageTypes.HyperV when hyperV is not null => Reply(command) with
        {
            HyperVResult = await HyperV.HyperVModule.RunAsync(hyperV, command.HyperV ?? throw new InvalidOperationException("hyperv without a command"), cancellationToken, instant).ConfigureAwait(false),
        },
        ProxyMessageTypes.Update => Update(command),
        ProxyMessageTypes.Network => NetworkReply(command),
        ProxyMessageTypes.Restart => Restart(command),
        ProxyMessageTypes.Tape when tape is not null => await TapeAsync(command).ConfigureAwait(false),
        ProxyMessageTypes.Repositories when repositories is not null => await RepositoriesAsync(command).ConfigureAwait(false),
        ProxyMessageTypes.DiskList when disks is not null => Reply(command) with { RepositoryDisks = disks.List() },
        ProxyMessageTypes.DiskScan when disks is not null => Reply(command) with
        {
            DiskCandidates = await disks.ScanAsync(command.Portals ?? [], command.TargetIqn ?? string.Empty, cancellationToken).ConfigureAwait(false),
        },
        ProxyMessageTypes.DiskPrepare when disks is not null => await DiskPrepareAsync(disks, command, cancellationToken).ConfigureAwait(false),
        ProxyMessageTypes.DiskRemove when disks is not null => await DiskRemoveAsync(disks, command, cancellationToken).ConfigureAwait(false),
        ProxyMessageTypes.TapeIscsiDiscover when tapeIscsi is not null => Reply(command) with
        {
            TapeTargets = await tapeIscsi.DiscoverAsync(command.Portal ?? string.Empty, cancellationToken).ConfigureAwait(false),
        },
        ProxyMessageTypes.TapeIscsiConnect or ProxyMessageTypes.TapeIscsiDisconnect when tapeIscsi is not null => await TapeIscsiAsync(tapeIscsi, command, cancellationToken).ConfigureAwait(false),
        _ => Error(command, $"unknown command '{command.Type}'"),
    };

    private ProxyAgentMessage NetworkReply(ProxyAgentMessage command)
    {
        var now = Network();
        return Reply(command) with { Addresses = now.Addresses, Interfaces = now.Interfaces };
    }

    /// <summary>Restarts the agent if nothing on it is in use; the reply goes out first, the agent ends a moment later.</summary>
    private ProxyAgentMessage Restart(ProxyAgentMessage command)
    {
        if (restart is null)
        {
            return Error(command, $"{host.HostName}: this agent cannot restart itself (it does not run as a service)");
        }

        if (!_handles.IsEmpty)
        {
            return Error(command, $"{host.HostName}: {_handles.Count} disk(s) open for a session; restart it when the session has ended");
        }

        if (repositories is { Busy: true })
        {
            return Error(command, $"{host.HostName}: a repository on this proxy is in use; restart it when it is idle");
        }

        if (otherWork?.Invoke() is { } work)
        {
            return Error(command, $"{host.HostName}: {work}; restart it when that has ended");
        }

        Volatile.Write(ref _restarting, 1);
        log("Restarting the agent, as the server asked.");
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false); // the reply is on its way first
            restart();
        });
        return Reply(command);
    }

    private ProxyAgentMessage Update(ProxyAgentMessage command)
    {
        if (update is null)
        {
            return Error(command, $"{host.HostName}: this agent does not update itself (not installed as {ProxySelfUpdate.ProgramFile(host.Platform ?? Core.Proxies.ProxyPlatforms.Current)})");
        }

        if (!_handles.IsEmpty)
        {
            return Error(command, $"{host.HostName}: {_handles.Count} disk(s) open; the update waits for the next connection");
        }

        if (repositories is { Busy: true })
        {
            return Error(command, $"{host.HostName}: a repository on this proxy is in use; the update waits until it is idle");
        }

        if (instant is { Count: > 0 })
        {
            // The VMs' disks are served by this agent: an update would stop their I/O.
            return Error(command, $"{host.HostName}: {instant.Count} instant recovery VM(s) run from this agent; the update waits until they are moved or stopped");
        }

        if (command.Sha256 is not { Length: 64 } || command.Path is not { Length: > 0 } || command.SizeBytes is not > 0)
        {
            return Error(command, $"{host.HostName}: the update offer names no file, size and SHA-256");
        }

        log($"Updating the agent to version {command.AgentVersion} ({command.SizeBytes} bytes from {command.Path}).");
        _ = Task.Run(() => update(command));
        return Reply(command);
    }

    /// <summary>Logs in to the array's target (once) and asks its sessions for new LUNs; replies with the devices.</summary>
    private async Task<ProxyAgentMessage> IscsiLoginAsync(ProxyAgentMessage command, CancellationToken cancellationToken)
    {
        if (iscsi is null)
        {
            return Error(command, $"{host.HostName} has no iSCSI initiator");
        }

        await iscsi.LoginAsync(command.Portals ?? [], command.TargetIqn ?? throw new InvalidOperationException("iscsi-login without a target"), cancellationToken).ConfigureAwait(false);
        await iscsi.RescanAsync(cancellationToken).ConfigureAwait(false);
        log($"Logged in to {command.TargetIqn} at {string.Join(", ", command.Portals ?? [])}.");
        return Reply(command) with { Devices = await devices.ListAsync(cancellationToken).ConfigureAwait(false) };
    }

    private async Task<ProxyAgentMessage> RescanAsync(ProxyAgentMessage command, CancellationToken cancellationToken)
    {
        await devices.RescanAsync(cancellationToken).ConfigureAwait(false);
        return Reply(command) with { Devices = await devices.ListAsync(cancellationToken).ConfigureAwait(false) };
    }

    private async Task<ProxyAgentMessage> WaitDeviceAsync(ProxyAgentMessage command, CancellationToken cancellationToken)
    {
        var serial = DeviceSerials.Normalize(command.Serial ?? throw new InvalidOperationException("wait-device without a serial"));
        var deadline = DateTime.UtcNow.AddMilliseconds(command.TimeoutMs ?? 30_000);
        IReadOnlyList<ProxyDevice> seen = [];
        var rescanned = false;
        while (true)
        {
            seen = await devices.ListAsync(cancellationToken).ConfigureAwait(false);
            if (seen.FirstOrDefault(d => d.Serial == serial) is { } device)
            {
                if (command.SizeBytes is { } size && device.SizeBytes != size)
                {
                    return Error(command, $"device {device.Path} (serial {serial}) has {device.SizeBytes} bytes, not the expected {size}");
                }

                return Reply(command) with { Device = device };
            }

            if (DateTime.UtcNow >= deadline)
            {
                return Error(command,
                    $"no device with serial {serial} appeared within {(command.TimeoutMs ?? 30_000) / 1000} s on {host.HostName}; devices: " +
                    string.Join(", ", seen.Select(d => $"{d.Name} ({d.Serial ?? "no serial"})")) +
                    ". Is disk.EnableUUID=TRUE set in the proxy VM's configuration (it needs a power cycle)?");
            }

            if (!rescanned)
            {
                await devices.RescanAsync(cancellationToken).ConfigureAwait(false);
                rescanned = true;
                continue;
            }

            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<ProxyAgentMessage> OpenAsync(ProxyAgentMessage command, CancellationToken cancellationToken)
    {
        var handle = command.Handle ?? throw new InvalidOperationException("open without a handle");
        if (command.Format == VhdxFormat)
        {
            return await OpenFileAsync(command, handle, cancellationToken).ConfigureAwait(false);
        }

        var device = (await devices.ListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(d => d.Path == command.Path)
            ?? throw new InvalidOperationException($"no device {command.Path} on {host.HostName}");
        var opened = await devices.OpenAsync(device, command.Writable == true, cancellationToken).ConfigureAwait(false);
        if (!_handles.TryAdd(handle, new OpenHandle(opened)))
        {
            opened.Dispose();
            throw new InvalidOperationException($"handle {handle} is open already");
        }

        log($"Opened {device.Path} ({device.SizeBytes} bytes, serial {device.Serial}) {(command.Writable == true ? "writable" : "read-only")} as {handle}.");
        return Reply(command) with { Device = device };
    }

    /// <summary>The <see cref="ProxyAgentMessage.Format"/> of a VHDX file opened like a device (a Hyper-V host's disk).</summary>
    public const string VhdxFormat = "vhdx";

    /// <summary>
    /// Opens a VHDX of this Hyper-V host under a handle: a checkpoint's frozen file with its parents (read-only, while the
    /// VM runs) or a new file to write (a restore).
    /// </summary>
    private async Task<ProxyAgentMessage> OpenFileAsync(ProxyAgentMessage command, string handle, CancellationToken cancellationToken)
    {
        if (hyperV is null)
        {
            throw new InvalidOperationException($"{host.HostName} is no Hyper-V host: it opens no VHDX files");
        }

        var path = command.Path ?? throw new InvalidOperationException("open without a path");
        var update = command.Update == true;
        var opened = await HyperV.VhdxDevices.OpenAsync(path, command.Create, update, cancellationToken).ConfigureAwait(false);
        if (!_handles.TryAdd(handle, new OpenHandle(opened) { File = true }))
        {
            opened.Dispose();
            throw new InvalidOperationException($"handle {handle} is open already");
        }

        log($"Opened {path} ({opened.Size} bytes) {(update ? "to write into in place" : command.Create is null ? "read-only" : "as a new disk to write")} as {handle}.");
        return Reply(command) with { Device = opened.Device };
    }

    /// <summary>The Hyper-V host's facts for the hello; null without Hyper-V or when they cannot be read (logged).</summary>
    private async Task<Core.HyperV.HyperVHostFacts?> HyperVFactsAsync(CancellationToken cancellationToken)
    {
        if (hyperV is null)
        {
            return null;
        }

        try
        {
            return await hyperV.FactsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log($"Hyper-V is installed, but its state cannot be read ({ex.Message}): no Hyper-V capability for now.");
            return null;
        }
    }

    private async Task<ProxyAgentMessage> TunnelAsync(ProxyAgentMessage command, CancellationToken cancellationToken)
    {
        var handle = command.Handle is { } h && _handles.TryGetValue(h, out var open) ? open : throw new InvalidOperationException($"no open handle {command.Handle}");
        var socket = await connect(new Uri(settings.ServerUrl, ProxyAgentProtocol.TunnelPath(settings.ProxyId, command.StreamId ?? Guid.Empty)), command.Token ?? string.Empty, cancellationToken)
            .ConfigureAwait(false);
        handle.Streams.Add(Task.Run(
            async () =>
            {
                await using var stream = WebSocketStream.Create(socket, WebSocketMessageType.Binary, ownsWebSocket: true);
                try
                {
                    await NbdServer.ServeAsync(stream, handle.Device, new NbdServerOptions(), handle.Stop.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or WebSocketException or OperationCanceledException or NbdException or ObjectDisposedException)
                {
                    // The server closed the stream, or the handle was released.
                }
            },
            CancellationToken.None));
        return Reply(command);
    }

    private async Task<ProxyAgentMessage> ReleaseAsync(ProxyAgentMessage command, CancellationToken cancellationToken)
    {
        await CloseAsync(command.Handle ?? string.Empty, command.DeleteDevice == true, cancellationToken).ConfigureAwait(false);
        return Reply(command);
    }

    private async Task CloseAsync(string handle, bool deleteDevice, CancellationToken cancellationToken)
    {
        if (!_handles.TryRemove(handle, out var open))
        {
            return;
        }

        await open.Stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(open.Streams).ConfigureAwait(false);
        }
        finally
        {
            // A flush that fails (a disk taken away meanwhile) still closes the device: the error goes back to the server.
            try
            {
                if (!open.Device.ReadOnly)
                {
                    await open.Device.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                if (open.Device is HyperV.ICompletingDevice completing)
                {
                    await completing.CompleteAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                open.Device.Dispose();
                open.Stop.Dispose();
            }
        }

        if (deleteDevice && !open.File)
        {
            await devices.DeleteAsync(open.Device.Device, cancellationToken).ConfigureAwait(false);
        }

        log($"Released {open.Device.Device.Path} ({handle}){(deleteDevice ? " and removed it from the kernel" : string.Empty)}.");
    }

    /// <summary>Prepares a repository disk (or says what it would do); not while a disk is open or a repository in use.</summary>
    private async Task<ProxyAgentMessage> DiskPrepareAsync(IRepositoryDisks repositoryDisks, ProxyAgentMessage command, CancellationToken cancellationToken)
    {
        var dryRun = command.DryRun is true;
        if (!dryRun && !_handles.IsEmpty)
        {
            return Error(command, $"{host.HostName}: {_handles.Count} disk(s) open for a session; prepare the repository disk when it has finished");
        }

        if (!dryRun && repositories is { Busy: true })
        {
            return Error(command, $"{host.HostName}: a repository on this proxy is in use; prepare the repository disk when it is idle");
        }

        var request = new RepositoryDiskRequest(command.DiskName ?? string.Empty, command.Portals ?? [], command.TargetIqn ?? string.Empty, command.Serial ?? string.Empty, command.SizeBytes ?? 0);
        log($"Repository disk {request.Name}: {(dryRun ? "dry run" : "preparing")} LUN {request.Serial} of {request.TargetIqn}.");
        var result = await repositoryDisks.PrepareAsync(request, dryRun, cancellationToken).ConfigureAwait(false);
        foreach (var line in dryRun ? [] : result.Output)
        {
            log($"Repository disk {request.Name}: {line}");
        }

        return Reply(command) with { Succeeded = result.Succeeded, Output = result.Output, RepositoryDisks = result.Disk is { } disk ? [disk] : [] };
    }

    /// <summary>Takes a repository disk out of use (or says how); not while a disk is open or a repository in use.</summary>
    private async Task<ProxyAgentMessage> DiskRemoveAsync(IRepositoryDisks repositoryDisks, ProxyAgentMessage command, CancellationToken cancellationToken)
    {
        var dryRun = command.DryRun is true;
        if (!dryRun && !_handles.IsEmpty)
        {
            return Error(command, $"{host.HostName}: {_handles.Count} disk(s) open for a session; remove the repository disk when it has finished");
        }

        if (!dryRun && repositories is { Busy: true })
        {
            return Error(command, $"{host.HostName}: a repository on this proxy is in use; remove the repository disk when it is idle");
        }

        var name = command.DiskName ?? string.Empty;
        log($"Repository disk {name}: {(dryRun ? "dry run of removing it" : "removing it")}.");
        var result = await repositoryDisks.RemoveAsync(name, dryRun, cancellationToken).ConfigureAwait(false);
        foreach (var line in dryRun ? [] : result.Output)
        {
            log($"Repository disk {name}: {line}");
        }

        return Reply(command) with { Succeeded = result.Succeeded, Output = result.Output, RepositoryDisks = repositoryDisks.List() };
    }

    /// <summary>Connects or disconnects an iSCSI tape library's targets (or says how).</summary>
    private async Task<ProxyAgentMessage> TapeIscsiAsync(ITapeIscsi tapeIscsi, ProxyAgentMessage command, CancellationToken cancellationToken)
    {
        var dryRun = command.DryRun is true;
        var connect = command.Type == ProxyMessageTypes.TapeIscsiConnect;
        var portal = command.Portal ?? string.Empty;
        var targets = command.Targets ?? [];
        log($"iSCSI tape library at {portal}: {(dryRun ? "dry run of " : string.Empty)}{(connect ? "connecting" : "disconnecting")} {string.Join(", ", targets)}.");
        var result = connect
            ? await tapeIscsi.ConnectAsync(portal, targets, dryRun, cancellationToken).ConfigureAwait(false)
            : await tapeIscsi.DisconnectAsync(portal, targets, dryRun, cancellationToken).ConfigureAwait(false);
        foreach (var line in dryRun ? [] : result.Output)
        {
            log($"iSCSI tape library at {portal}: {line}");
        }

        return Reply(command) with { Succeeded = result.Succeeded, Output = result.Output, TapeTargets = result.Targets };
    }

    private static ProxyAgentMessage Reply(ProxyAgentMessage command) => new() { Type = ProxyMessageTypes.Reply, Id = command.Id };

    private static ProxyAgentMessage Error(ProxyAgentMessage command, string error) =>
        Reply(command) with { Error = error.Length > MaxErrorLength ? error[..MaxErrorLength] + "…" : error };

    /// <summary>An error message's longest length in a reply (a script's output can be long).</summary>
    private const int MaxErrorLength = 4000;

    private sealed class OpenHandle(IOpenDevice device)
    {
        public IOpenDevice Device { get; } = device;

        public ConcurrentBag<Task> Streams { get; } = [];

        public CancellationTokenSource Stop { get; } = new();

        /// <summary>A VHDX file of a Hyper-V host, not a kernel device: nothing to remove from the kernel.</summary>
        public bool File { get; init; }
    }
}
