using System.Globalization;
using System.Text.Json;
using Backdafuckup.Agent.Protocol;
using Backdafuckup.Core.DataMover;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Operations;
using Backdafuckup.Server.Agents;
using Backdafuckup.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Computers;

/// <summary>
/// The built-in "hypervisor" of the computers: its objects are computers, their "snapshots" the shadow copies their agents
/// take, and their disks are read by the agents themselves ("hash first").
/// </summary>
public sealed class ComputerProvider(IDbContextFactory<AppDbContext> dbFactory, AgentService agents, MachineBackups backups, TimeProvider time, MachineDirectPaths? direct = null) : IHypervisorProvider
{
    public HypervisorKind Kind => HypervisorKind.Computers;

    public Task<CertificateProbe> ProbeCertificateAsync(string address, int port, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The computers' connection is built in; it has no address to trust.");

    public Task<ConnectResult> TestConnectionAsync(ConnectionSettings settings, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The computers' connection is built in; it cannot be added or tested.");

    public Task<IHypervisorSession> OpenAsync(ConnectionSettings settings, CancellationToken cancellationToken) =>
        Task.FromResult<IHypervisorSession>(new ComputerHypervisorSession(settings.ConnectionId, dbFactory, agents, backups, time, direct));
}

public sealed class ComputerHypervisorSession(Guid connectionId, IDbContextFactory<AppDbContext> dbFactory, AgentService agents, MachineBackups backups, TimeProvider time, MachineDirectPaths? direct = null) : IHypervisorSession
{
    /// <summary>How long taking the shadow copies may take (VSS with every writer; a domain controller takes longer).</summary>
    public static readonly TimeSpan SnapshotTimeout = TimeSpan.FromMinutes(15);

    public PlatformInfo Platform { get; } = new(connectionId.ToString("D", CultureInfo.InvariantCulture), "Computers", "agents", "backdafuckup agents", "1");

    public async Task<Inventory> GetInventoryAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var computers = await db.Computers.AsNoTracking().OrderBy(c => c.Name).ToListAsync(cancellationToken).ConfigureAwait(false);
        return new Inventory(Platform, [.. computers.Select(c => new InventoryItem(InventoryKind.Computer, c.NativeId, c.Name, null, new Dictionary<string, string>
        {
            ["os"] = c.OsName ?? string.Empty,
            ["productType"] = c.ProductType ?? string.Empty,
            ["agentId"] = c.AgentId?.ToString() ?? string.Empty,
        }))]);
    }

    public Task<StorageState> GetStorageStateAsync(CancellationToken cancellationToken) => Task.FromResult(new StorageState([], [], 0, 0));

    public async Task<IReadOnlyList<string>> GetGuestAddressesAsync(string vmId, CancellationToken cancellationToken)
    {
        var agent = await agents.FindForObjectAsync(vmId, cancellationToken).ConfigureAwait(false);
        return agent?.IpAddresses?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
    }

    public async Task<IVmBackupSession> BeginBackupAsync(VmBackupRequest request, IOperationLog log, IArtifactLedger ledger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(log);
        ComputerEntity computer;
        ComputerBackupSettings settings;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            computer = await db.Computers.AsNoTracking().FirstOrDefaultAsync(c => c.NativeId == request.VmId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Computer {request.VmId} is not known (removed from Computers?).");
            settings = await db.Jobs.AsNoTracking().Where(j => j.Id == request.JobId).Select(j => j.Computer).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false)
                ?? new ComputerBackupSettings();
        }

        var agent = await WaitOnlineAsync(computer, settings, log, cancellationToken).ConfigureAwait(false);
        var folders = settings.Mode == "Folders" ? Api.ApiMapping.Lines(settings.Folders).ToList() : [];
        var known = settings.Mode == "Folders" ? Api.ApiMapping.Lines(settings.KnownFolders).ToList() : [];
        if (known.Count > 0 && !agents.HasCapability(agent.Id, MachineProtocol.KnownFoldersCapability))
        {
            // An agent from before would read an empty folder list as "the whole computer": never send it known folders alone.
            var version = agent.AgentVersion is { Length: > 0 } v ? v : "an older version";
            if (folders.Count == 0)
            {
                throw new InvalidOperationException($"{computer.Name}: its agent ({version}) cannot find the known folders ({string.Join(", ", known)}); update it.");
            }

            log.Warning($"Its agent ({version}) cannot find the known folders ({string.Join(", ", known)}); only the job's other folders are backed up. Update it.");
            known = [];
        }

        MachineOperation operation;
        try
        {
            operation = await backups.StartAsync(
                agent.Id,
                new MachineBackupRequest
                {
                    OperationId = request.RestorePointId,
                    ComputerId = computer.NativeId,
                    CompressionLevel = 3,
                    CopyOnly = settings.CopyOnly,
                    ExcludeUsbDisks = settings.ExcludeUsbDisks,
                    LowPriority = settings.LowPriority,
                    MaxBytesPerSecond = settings.MaxMbps * 125_000L,
                    Folders = folders,
                    KnownFolders = known,
                    ExcludeMasks = [.. Api.ApiMapping.Lines(settings.ExcludeMasks)],
                    AlwaysReadMasks = [.. Api.ApiMapping.Lines(settings.AlwaysReadMasks)],
                },
                agents.MachineAcceptTimeout,
                cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Online a moment ago (it reported within the online window), but it never fetched the command: switched off or
            // asleep since. Then it is due for the catch-up like any computer that was off.
            var where = $"{agent.HostName} ({agent.IpAddresses ?? agent.RemoteAddress ?? "address unknown"})";
            var waited = $"{agents.MachineAcceptTimeout.TotalSeconds:0} seconds";
            if (!agents.IsOnline(agent.Id))
            {
                throw new ComputerOfflineException($"{computer.Name} went offline: its agent on {where} did not take the backup within {waited} and has not reported since" + OfflineTail(settings));
            }

            throw new InvalidOperationException($"The agent on {computer.Name} ({where}) reports, but did not take the backup within {waited}; see the agent's log on the computer.");
        }
        try
        {
            var chosen = string.Join(", ", folders) + (known.Count == 0 ? string.Empty : $"{(folders.Count > 0 ? " and " : string.Empty)}the known folders {string.Join(", ", known)} of every profile");
            log.Info(settings.Mode == "Folders"
                ? $"The agent takes the shadow copies of the volumes of {chosen} (VSS, {(settings.CopyOnly ? "copy-only" : "full")}) and reads the folders file by file."
                : $"The agent takes the shadow copies of the computer's volumes (VSS, {(settings.CopyOnly ? "copy-only" : "full")}).");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(SnapshotTimeout);
            var report = await operation.SnapshotAsync(timeout.Token).ConfigureAwait(false);
            if (!report.Success || report.Descriptor is null)
            {
                throw new InvalidOperationException($"{computer.Name}: the shadow copies could not be taken: {(report.Error is { } error ? Backdafuckup.Agent.Protocol.VssErrorText.Annotate(error) : "no reason given")}");
            }

            foreach (var warning in report.Warnings)
            {
                log.Warning(char.ToUpperInvariant(warning[0]) + warning[1..]);
            }

            if (known.Count > 0)
            {
                LogKnownFolders(report.KnownFolders, log);
            }

            operation.TreeLeftOut = (key, leftOut) => log.Info(LeftOutLine(key, leftOut));

            await using (var db = await dbFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false))
            {
                var descriptor = JsonSerializer.Serialize(report.Descriptor, AgentJson.Options);
                await db.Computers.Where(c => c.Id == computer.Id).ExecuteUpdateAsync(
                    u => u.SetProperty(c => c.LastDescriptor, descriptor)
                          .SetProperty(c => c.Manufacturer, report.Descriptor.Hardware.Manufacturer)
                          .SetProperty(c => c.Model, report.Descriptor.Hardware.Model),
                    CancellationToken.None).ConfigureAwait(false);
            }

            // Folders go directly only from an agent that cuts their content into chunks itself (an older one sends it as pieces).
            var cutsTreeChunks = direct?.CutsTreeChunks(agent) ?? false;
            var session = new ComputerBackupSession(operation, computer, report, backups, log, operation.Addresses.Agent ?? agent.RemoteAddress, operation.Addresses.Server,
                cutsTreeChunks, agents.HasCapability(agent.Id, MachineProtocol.TreeStampsCapability));
            if (direct is not null && (report.Trees.Count == 0 || cutsTreeChunks))
            {
                DirectPaths(operation, session, agent, direct, log);
            }

            return session;
        }
        catch
        {
            backups.End(operation, "the backup failed before the disks were read");
            throw;
        }
    }

    private static string OfflineTail(ComputerBackupSettings settings) =>
        settings.CatchUp ? "; it is backed up when it is online again, until the next scheduled run." : "; the job does not catch up, so it is backed up at the next run.";

    /// <summary>The computer's agent once it is online; a computer that stays off for the job's wait fails the task.</summary>
    /// <summary>
    /// The agent sends each disk's chunks straight to the proxy that holds the repository when it can (spec
    /// 2026-12-03-1937); the log says which way the data goes, and why not directly.
    /// </summary>
    private static void DirectPaths(MachineOperation operation, ComputerBackupSession session, AgentEntity agent, MachineDirectPaths direct, IOperationLog log)
    {
        var said = 0;
        void Once(string line)
        {
            if (Interlocked.Exchange(ref said, 1) == 0)
            {
                log.Info(line);
            }
        }

        // A disk by its name; a volume of a folder backup (tree:<key>) by its drive.
        string Disk(string key) => key.StartsWith("tree:", StringComparison.Ordinal)
            ? $"volume {session.FileTrees.FirstOrDefault(t => t.Key == key[5..])?.Name ?? key[5..]}"
            : session.Disks.FirstOrDefault(d => d.SourceDiskId == key)?.Name is { Length: > 0 } name ? name : key;
        operation.DirectFor = (writer, ct) => direct.GrantAsync(agent, writer, log, Once, ct);
        operation.DirectReported = (key, report, grant) =>
        {
            if (report is { Endpoint: { Length: > 0 } endpoint, Failure: null })
            {
                log.Info($"{Capital(Disk(key))}: the agent sends the data directly to proxy {grant.Direct.ProxyName} at {endpoint}.");
            }
            else if (report.Endpoint is { Length: > 0 } lost)
            {
                log.Warning($"{Capital(Disk(key))}: the direct connection to proxy {grant.Direct.ProxyName} at {lost} failed ({report.Failure}); the rest goes through the backup server.");
            }
            else
            {
                log.Warning($"The agent could not reach proxy {grant.Direct.ProxyName} directly ({report.Failure ?? "no reason given"}); the data of {Disk(key)} goes through the backup server.");
            }
        };
    }

    /// <summary>Where each profile keeps its known folders: one line per profile, a warning for those left out (spec 2026-12-08-1222).</summary>
    private static void LogKnownFolders(IReadOnlyList<MachineProfileFolders> profiles, IOperationLog log)
    {
        if (profiles.Count == 0)
        {
            log.Warning("The computer has no user profile: no known folders are backed up.");
            return;
        }

        foreach (var profile in profiles)
        {
            if (profile.Note is { Length: > 0 } note)
            {
                log.Warning($"Profile {profile.User} ({profile.Profile}): {note}.");
            }

            var found = profile.Folders.Where(f => f.Place is KnownFolderPlaces.Local or KnownFolderPlaces.OneDrive)
                .Select(f => $"{f.Name} {f.Path}{(f.Place == KnownFolderPlaces.OneDrive ? " (OneDrive)" : string.Empty)}").ToList();
            var none = profile.Folders.Where(f => f.Place == KnownFolderPlaces.Missing).Select(f => f.Name).ToList();
            log.Info($"Known folders of {profile.User}: " +
                     (found.Count > 0 ? string.Join("; ", found) : "none here") +
                     (none.Count > 0 ? $"; {string.Join(", ", none)}: none" : string.Empty) + ".");
            foreach (var away in profile.Folders.Where(f => f.Place is KnownFolderPlaces.Share or KnownFolderPlaces.Unresolved))
            {
                log.Warning(away.Place == KnownFolderPlaces.Share
                    ? $"{away.Name} of {profile.User} is on a share ({away.Path}), not on this computer; it is left out."
                    : $"{away.Name} of {profile.User} cannot be found ({away.Note ?? "no reason given"}); it is left out.");
            }
        }
    }

    /// <summary>The log line for files a volume left out because their content is only online.</summary>
    internal static string LeftOutLine(string key, MachineTreeLeftOut leftOut)
    {
        var examples = leftOut.Examples.Count > 0 ? $" (for example {string.Join(", ", leftOut.Examples)})" : string.Empty;
        return $"Volume {key}: {leftOut.OnlineOnlyFiles:N0} file(s) ({Engine.VmBackupTask.Format(leftOut.OnlineOnlyBytes)}) only online in OneDrive or other cloud storage " +
               $"are left out{examples}; nothing is downloaded.";
    }

    private static string Capital(string what) => what.Length > 0 ? char.ToUpperInvariant(what[0]) + what[1..] : what;

    private async Task<AgentEntity> WaitOnlineAsync(ComputerEntity computer, ComputerBackupSettings settings, IOperationLog log, CancellationToken cancellationToken)
    {
        var deadline = time.GetUtcNow() + TimeSpan.FromMinutes(Math.Max(0, settings.WaitOnlineMinutes));
        var announced = false;
        while (true)
        {
            var agent = await agents.FindForObjectAsync(computer.NativeId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"{computer.Name} has no agent (install it under Computers, or enroll it again).");
            if (agents.IsOnline(agent.Id))
            {
                return agent;
            }

            if (time.GetUtcNow() >= deadline)
            {
                throw new ComputerOfflineException($"{computer.Name} is offline (its agent was last seen {agent.LastContactUtc.ToLocalTime():yyyy-MM-dd HH:mm})" + OfflineTail(settings));
            }

            if (!announced)
            {
                log.Info($"{computer.Name} is offline: waiting up to {settings.WaitOnlineMinutes} minutes for its agent.");
                announced = true;
            }

            await Task.Delay(TimeSpan.FromSeconds(10), time, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task<IVmRestoreSession> BeginRestoreAsync(VmRestorePlan plan, IOperationLog log, IArtifactLedger ledger, CancellationToken cancellationToken) =>
        throw new NotSupportedException("A computer is restored as files, as a VM on a hypervisor, or to bare metal, not onto the computers' connection.");

    public Task CleanupArtifactAsync(ProviderArtifact artifact, IOperationLog log, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task CommitArtifactAsync(ProviderArtifact artifact, IOperationLog log, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task ReleaseChangeTokensAsync(IEnumerable<ChangeToken> tokens, IOperationLog log, CancellationToken cancellationToken) => Task.CompletedTask;

    public async IAsyncEnumerable<ProviderArtifact> FindTaggedArtifactsAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        yield break;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>The computer was off for the job's whole wait: it is due for the catch-up, not broken.</summary>
public sealed class ComputerOfflineException(string message) : Exception(message);

/// <summary>The shadow copies of a computer, read disk by disk by its agent.</summary>
public sealed class ComputerBackupSession : IVmBackupSession, Engine.INetworkHostSession
{
    private readonly MachineOperation _operation;
    private readonly bool _cutsTreeChunks;
    private readonly bool _stampsTrees;
    private readonly MachineBackups _backups;
    private readonly IOperationLog _log;
    private bool _committed;

    internal ComputerBackupSession(
        MachineOperation operation, ComputerEntity computer, MachineSnapshotReport report, MachineBackups backups, IOperationLog log, string? remoteAddress = null, string? serverAddress = null,
        bool cutsTreeChunks = false, bool stampsTrees = false)
    {
        _operation = operation;
        _cutsTreeChunks = cutsTreeChunks;
        _stampsTrees = stampsTrees;
        _backups = backups;
        _log = log;
        var descriptor = report.Descriptor!;
        Vm = new VmDescriptor
        {
            VmId = computer.NativeId,
            Name = string.IsNullOrWhiteSpace(descriptor.HostName) ? computer.Name : descriptor.HostName,
            Description = $"{descriptor.Hardware.Manufacturer} {descriptor.Hardware.Model}".Trim(),
            VCpus = descriptor.LogicalProcessors,
            MemoryBytes = descriptor.MemoryBytes,
            Firmware = descriptor.Firmware,
            SecureBoot = descriptor.SecureBoot,
            OsName = descriptor.Os.Name,
            Nics = [.. descriptor.Nics.Select((n, i) => new VmNic(i.ToString(CultureInfo.InvariantCulture), n.Mac ?? string.Empty, string.Empty, n.Name ?? string.Empty, 1500))],
        };
        // A folder backup reads files, no disks.
        var backedUp = report.Trees.Count > 0 ? [] : descriptor.Disks.Where(d => d.Skipped is null).ToList();
        // Named by the drive letter alone ("C"; messages say "Volume C:"); the file browser shows it as C:\.
        FileTrees = [.. report.Trees.Select(t => new FileTreeSource(
            t.Key, t.Name.TrimEnd(':'), "volume", MachineProtocol.TreeReader, t.UsedBytes > 0 ? t.UsedBytes : null,
            $"{string.Join(", ", t.Folders)} on {(string.IsNullOrWhiteSpace(descriptor.HostName) ? computer.Name : descriptor.HostName)} (shadow copy of {t.Name})"))];
        Disks = [.. backedUp.Select((d, i) => new SnapshotDisk(
            $"disk{i}",
            d.Key,
            d.Key,
            $"#{d.Number} {d.Model ?? d.BusType ?? string.Empty}".Trim(),
            d.SizeBytes,
            d.IsBoot || d.IsSystem,
            string.Empty,
            d.BusType ?? string.Empty,
            new Dictionary<string, string>()))];
        foreach (var skipped in report.Trees.Count > 0 ? [] : descriptor.Disks.Where(d => d.Skipped is not null))
        {
            log.Info($"Disk #{skipped.Number}{(skipped.Model is { Length: > 0 } model ? $" ({model})" : string.Empty)} is not backed up: {skipped.Skipped}.");
        }

        // Its cards for the data path: those with addresses; a card with a gateway carries the default route.
        NetworkHost = new Engine.DataPathHost(
            [.. descriptor.Nics.Where(n => n.Addresses.Count > 0).Select(n => new Core.Proxies.HostInterface(n.Name ?? n.Mac ?? "network card", n.Addresses, n.SpeedBitsPerSecond, n.Gateways.Count > 0))],
            remoteAddress,
            serverAddress);
        Metadata = new VmMetadataBlob(MachineProtocol.DescriptorFormat, JsonSerializer.SerializeToUtf8Bytes(descriptor, AgentJson.Options));
        SnapshotId = report.SnapshotSetId ?? string.Empty;
        var failed = report.Writers.Where(w => w.Failure is not null || !string.Equals(w.State, "Stable", StringComparison.OrdinalIgnoreCase) && !w.State.StartsWith("Waiting", StringComparison.OrdinalIgnoreCase)).ToList();
        GuestFreeze = new GuestFreezeResult(
            failed.Count == 0,
            failed.Count == 0 ? null : "VSS writers failed: " + string.Join(", ", failed.Select(w => $"{w.Name} ({w.Failure ?? w.State})")),
            TimeSpan.FromMilliseconds(report.SnapshotMs),
            TimeSpan.Zero,
            [.. report.Writers.Select(w => new GuestWriterResult(w.Name, w.State, w.Failure))]);
    }

    public VmDescriptor Vm { get; }

    public Engine.DataPathHost? NetworkHost { get; }

    public IReadOnlyList<SnapshotDisk> Disks { get; }

    public VmMetadataBlob Metadata { get; }

    public string SnapshotId { get; }

    public GuestFreezeResult? GuestFreeze { get; }

    public Task<ChangedExtents> GetChangedExtentsAsync(SnapshotDisk disk, ChangeToken? since, IOperationLog log, CancellationToken cancellationToken) =>
        Task.FromResult(ChangedExtents.Full("every chunk in use is read and compared by its hash", FullReadReasons.HashCompare));

    public Task<IDiskSource> OpenReaderAsync(SnapshotDisk disk, DiskReaderOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(disk);
        return Task.FromResult<IDiskSource>(new AgentHashedDiskSource(_operation, disk.SourceDiskId, disk.CapacityBytes));
    }

    public ChangeToken? GetNewChangeToken(SnapshotDisk disk) => null;

    /// <summary>A folder backup: one tree per volume with chosen folders.</summary>
    public IReadOnlyList<FileTreeSource> FileTrees { get; }

    public Task<IFileTreeReader> OpenFileTreeAsync(FileTreeSource tree, IPreviousFileTree? previous, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tree);
        return Task.FromResult<IFileTreeReader>(new AgentTreeReader(_operation, tree, previous, _cutsTreeChunks, _stampsTrees));
    }

    public async Task CommitAsync(IOperationLog log, CancellationToken cancellationToken)
    {
        _operation.NoMoreDisks();
        var finish = await _operation.FinishAsync(cancellationToken).ConfigureAwait(false);
        _committed = true;
        if (!finish.Succeeded)
        {
            log.Warning($"{Vm.Name}: the agent could not complete the VSS backup: {finish.Error ?? "no reason given"}.");
        }

        foreach (var writer in finish.Writers.Where(w => w.Failure is not null))
        {
            if (FileTrees.Count > 0 && writer.Failure == "VSS_E_WRITERERROR_INCONSISTENTSNAPSHOT")
            {
                // A folder backup snapshots only its folders' volumes; a writer whose data is also on others says so.
                log.Info($"{Vm.Name}: VSS writer {writer.Name} has data on volumes this folder backup does not snapshot ({writer.Failure}); its files in the chosen folders are crash-consistent.");
                continue;
            }

            log.Warning($"{Vm.Name}: VSS writer {writer.Name} reports {writer.Failure} after the backup.");
        }

        _backups.End(_operation);
    }

    public ValueTask DisposeAsync()
    {
        if (!_committed)
        {
            // The run failed or stopped: the agent's next request gets 410 and it drops the shadow copies.
            _backups.End(_operation, "the backup run ended before the restore point was committed");
        }

        _operation.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// The folders of one volume of a computer, walked by its agent in the shadow copy: hands its tree stream over once. An agent
/// that cuts the content itself offers it to <see cref="Chunks"/> (spec 2026-12-03-1937).
/// </summary>
internal sealed class AgentTreeReader(MachineOperation operation, FileTreeSource tree, IPreviousFileTree? previous, bool cutsChunks, bool stamps = false)
    : IChunkingFileTreeReader, IDirectSendingSource
{
    public string TransportName => $"the agent, from the shadow copy of {(tree.Name.Length == 1 ? tree.Name + ":" : tree.Name)}";

    public bool CutsChunks => cutsChunks;

    public IPrehashedChunkSink? Chunks { get; set; }

    public Action<SourceDirectPath?>? DirectChanged { get; set; }

    public Task ReadAsync(Func<Stream, CancellationToken, Task> consume, CancellationToken cancellationToken) =>
        operation.ReadTreeAsync(tree.Key, previous, cutsChunks ? Chunks : null, DirectChanged, consume, cancellationToken, stamps);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
