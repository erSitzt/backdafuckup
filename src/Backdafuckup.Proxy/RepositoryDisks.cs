using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Backdafuckup.Proxy;

/// <summary>A LUN of a target that could become a repository disk, as the agent found it; <see cref="Refusal"/> says why it cannot.</summary>
public sealed record ProxyDiskCandidate(string Device, string? Serial, long SizeBytes, string? Model, string? Refusal);

/// <summary>
/// A repository disk this proxy prepared (spec 2026-11-24-1246, stage 2): a LUN of the admin's target with one file system,
/// mounted where repositories can be created.
/// </summary>
/// <param name="Problem">Why it cannot be used now (not mounted, another file system there, the file system does not answer), or null.</param>
/// <param name="Portals">The portals of the target the agent logs in to (for the data path's interfaces); null from older agents.</param>
public sealed record ProxyRepositoryDisk(
    string Name, string Serial, string TargetIqn, string MountPath, string FileSystem, string FsUuid, bool Mounted, long TotalBytes, long FreeBytes, string? Problem,
    IReadOnlyList<string>? Portals = null);

/// <summary>What to make a repository disk of: the LUN of the target (by the serial and size the scan showed), and its name.</summary>
public sealed record RepositoryDiskRequest(string Name, IReadOnlyList<string> Portals, string TargetIqn, string Serial, long SizeBytes);

/// <summary>The outcome of preparing a repository disk (or of a dry run): what was done or would be, line by line.</summary>
public sealed record RepositoryDiskResult(bool Succeeded, IReadOnlyList<string> Output, ProxyRepositoryDisk? Disk);

/// <summary>The repository disks of this machine: finding blank LUNs of a target, preparing one, and what is prepared.</summary>
public interface IRepositoryDisks
{
    /// <summary>The prepared disks and their state now.</summary>
    IReadOnlyList<ProxyRepositoryDisk> List();

    /// <summary>Logs in to the target (no change to how it starts at boot) and lists its LUNs, each with why it cannot be used, if so.</summary>
    Task<IReadOnlyList<ProxyDiskCandidate>> ScanAsync(IReadOnlyList<string> portals, string targetIqn, CancellationToken cancellationToken);

    /// <summary>Prepares the LUN as a repository disk, or with <paramref name="dryRun"/> only says what it would do (and checks the LUN).</summary>
    Task<RepositoryDiskResult> PrepareAsync(RepositoryDiskRequest request, bool dryRun, CancellationToken cancellationToken);

    /// <summary>
    /// Why no repository may be opened or created at <paramref name="path"/> now: it lies on a repository disk that is not
    /// mounted (its empty mount point is on the system disk), or carries another file system. Null otherwise.
    /// </summary>
    string? PathRefusal(string path);

    /// <summary>
    /// Takes the repository disk out of use (or with <paramref name="dryRun"/> only says how): unmounted, no longer mounted at
    /// boot, out of the registry; the target's session ends when no other disk uses it. The data stays on the LUN.
    /// </summary>
    Task<RepositoryDiskResult> RemoveAsync(string name, bool dryRun, CancellationToken cancellationToken) =>
        Task.FromResult(new RepositoryDiskResult(false, ["Failed: this agent cannot remove repository disks; update it."], null));
}

/// <summary>A prepared repository disk as the registry keeps it (written as root by the preparation, read by the agent).</summary>
public sealed record RepositoryDiskRecord(string Name, string Serial, string TargetIqn, IReadOnlyList<string> Portals, string MountPath, string FsUuid, DateTimeOffset CreatedUtc);

/// <summary>The prepared repository disks of a machine, in a JSON file next to the agent's settings (written by the preparation only).</summary>
public static class RepositoryDiskRegistry
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static IReadOnlyList<RepositoryDiskRecord> Read(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<List<RepositoryDiskRecord>>(File.ReadAllText(path), Json) ?? [] : [];
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{path} cannot be read: {ex.Message}", ex);
        }
    }

    public static void Write(string path, IReadOnlyList<RepositoryDiskRecord> records)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".new";
        File.WriteAllText(temp, JsonSerializer.Serialize(records, Json));
        File.Move(temp, path, overwrite: true);
    }
}

/// <summary>
/// Repository disks on Linux: an iSCSI LUN of the admin's target, blank (no signature, no partitions, not in use, first
/// and last MiB zero), becomes one GPT partition with XFS, mounted by a systemd mount unit at
/// <c>/srv/backdafuckup/&lt;name&gt;</c> after the iSCSI login at boot (<c>node.startup=automatic</c> for that target
/// only). A drop-in lets the agent's service write there (it is <c>ProtectSystem=strict</c>) and start after the mount.
/// The empty mount point is immutable (<c>chattr +i</c>): while the disk is not mounted, nothing can be written into it
/// on the system disk. The preparation runs as root outside the agent's sandbox (<c>prepare-repository-disk</c> through
/// systemd-run); scanning, listing and the path check run in the agent.
/// </summary>
public sealed partial class LinuxRepositoryDisks(
    IBlockDevices devices,
    CommandRunner? run = null,
    string registryPath = LinuxRepositoryDisks.DefaultRegistry,
    string mountRoot = LinuxRepositoryDisks.DefaultMountRoot,
    string etcRoot = "/etc",
    string sysRoot = "/sys",
    string procRoot = "/proc",
    string devRoot = "/dev",
    Func<string, int, CancellationToken, Task>? connect = null,
    Action<string>? readDirectory = null)
    : IRepositoryDisks
{
    public const string DefaultRegistry = "/etc/backdafuckup-proxy/repository-disks.json";
    public const string DefaultMountRoot = "/srv/backdafuckup";

    /// <summary>
    /// How long the iSCSI layer holds I/O to a repository disk's target while the path is gone, before it fails it
    /// (open-iscsi's default is 120 s, after which XFS shuts down): a NAS reboot or update fits in, the backup only pauses.
    /// </summary>
    public const int ReplacementTimeoutSeconds = 600;

    /// <summary>The longest name: it is the XFS label too (12 characters at most).</summary>
    public const int MaxNameLength = 12;

    /// <summary>iscsiadm's exit code for "already logged in".</summary>
    private const int SessionExists = 15;

    /// <summary>blkid's exit code when it finds nothing.</summary>
    private const int BlkidNothing = 2;

    private const int BlankBytes = 1 << 20;
    private readonly CommandRunner _run = run ?? Commands.RunAsync;
    private readonly Action<string> _readDirectory = readDirectory ?? ReadFirstEntry;

    /// <summary>How long after a remount another is tried for the same disk (it restarts the agent).</summary>
    public static readonly TimeSpan RemountPause = TimeSpan.FromMinutes(10);

    private static void ReadFirstEntry(string path)
    {
        using var entries = Directory.EnumerateFileSystemEntries(path).GetEnumerator();
        entries.MoveNext();
    }

    /// <summary>When the disk was last mounted again by <see cref="RemountAsync"/>, or null.</summary>
    public DateTimeOffset? LastRemount(string name) =>
        File.Exists(RemountStamp(name)) ? new DateTimeOffset(File.GetLastWriteTimeUtc(RemountStamp(name)), TimeSpan.Zero) : null;

    private string RemountStamp(string name) => Path.Combine(Path.GetDirectoryName(registryPath)!, $"remount-{name}.last");

    /// <summary>Why <paramref name="name"/> cannot name a repository disk, or null.</summary>
    public static string? NameRefusal(string? name) =>
        name is not null && NameRule().IsMatch(name)
            ? null
            : $"\"{name}\" cannot name a repository disk: 1 to {MaxNameLength} characters, lower-case letters, digits and hyphens, starting with a letter or digit (it is also the file system's label)";

    /// <summary>The systemd mount unit for a mount point (systemd-escape --path --suffix=mount).</summary>
    public static string MountUnit(string mountPath)
    {
        ArgumentNullException.ThrowIfNull(mountPath);
        var unit = new StringBuilder();
        foreach (var (part, index) in mountPath.Trim('/').Split('/').Select((p, i) => (p, i)))
        {
            if (index > 0)
            {
                unit.Append('-');
            }

            for (var i = 0; i < part.Length; i++)
            {
                var c = part[i];
                unit.Append(char.IsAsciiLetterOrDigit(c) || c is '_' || (c is '.' && i > 0) ? c.ToString() : $"\\x{(int)c:x2}");
            }
        }

        return unit + ".mount";
    }

    public string MountPathOf(string name) => $"{mountRoot.TrimEnd('/')}/{name}";

    public IReadOnlyList<ProxyRepositoryDisk> List() => [.. ReadRegistry().Select(Describe)];

    public string? PathRefusal(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var full = Path.GetFullPath(path).TrimEnd('/');
        foreach (var record in ReadRegistry())
        {
            if (full == record.MountPath || full.StartsWith(record.MountPath + "/", StringComparison.Ordinal))
            {
                return Describe(record).Problem is { } problem ? $"repository disk {record.Name} ({record.MountPath}): {problem}" : null;
            }
        }

        return null;
    }

    public async Task<IReadOnlyList<ProxyDiskCandidate>> ScanAsync(IReadOnlyList<string> portals, string targetIqn, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(portals);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetIqn);
        await LoginAsync(portals, targetIqn, cancellationToken).ConfigureAwait(false);
        // Only the iSCSI sessions: a rescan of every SCSI host would also scan a VM's IDE ports, where the kernel can wait for
        // the ATA error handler for minutes (seen on a vSphere VM: writes to host0/scan blocked in ata_port_wait_eh).
        await _run("iscsiadm", ["-m", "session", "--rescan"], cancellationToken).ConfigureAwait(false);
        await _run("udevadm", ["settle", "--timeout=20"], cancellationToken).ConfigureAwait(false);
        var attached = await AttachedAsync(targetIqn, cancellationToken).ConfigureAwait(false);
        var records = ReadRegistry();
        var mounts = Mounts();
        var candidates = new List<ProxyDiskCandidate>();
        foreach (var device in (await devices.ListAsync(cancellationToken).ConfigureAwait(false)).Where(d => attached.Contains(d.Name)))
        {
            candidates.Add(new ProxyDiskCandidate(
                device.Name, device.Serial, device.SizeBytes, device.Model, await RefusalAsync(device, records, mounts, cancellationToken).ConfigureAwait(false)));
        }

        return candidates;
    }

    public async Task<RepositoryDiskResult> PrepareAsync(RepositoryDiskRequest request, bool dryRun, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var output = new List<string>();
        try
        {
            var disk = await PrepareCoreAsync(request, dryRun, output, cancellationToken).ConfigureAwait(false);
            return new RepositoryDiskResult(true, output, disk);
        }
        catch (RepositoryDiskException ex)
        {
            output.Add($"Refused: {ex.Message}");
            return new RepositoryDiskResult(false, output, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            output.Add($"Failed: {ex.Message}");
            return new RepositoryDiskResult(false, output, null);
        }
    }

    private async Task<ProxyRepositoryDisk?> PrepareCoreAsync(RepositoryDiskRequest request, bool dryRun, List<string> output, CancellationToken cancellationToken)
    {
        if (NameRefusal(request.Name) is { } nameRefusal)
        {
            throw new RepositoryDiskException(nameRefusal);
        }

        var records = ReadRegistry();
        var serial = DeviceSerials.Normalize(request.Serial ?? string.Empty);
        if (records.FirstOrDefault(r => r.Name == request.Name) is { } named)
        {
            throw new RepositoryDiskException($"there is a repository disk named {request.Name} already (LUN {named.Serial}, {named.MountPath})");
        }

        if (records.FirstOrDefault(r => r.Serial == serial) is { } same)
        {
            throw new RepositoryDiskException($"LUN {serial} is repository disk {same.Name} already ({same.MountPath})");
        }

        var mountPath = MountPathOf(request.Name);
        if (Mounts().Any(m => m.MountPoint == mountPath))
        {
            throw new RepositoryDiskException($"something is mounted at {mountPath} already");
        }

        if (Directory.Exists(mountPath) && Directory.EnumerateFileSystemEntries(mountPath).Any())
        {
            throw new RepositoryDiskException($"{mountPath} exists and is not empty");
        }

        // The LUN, checked again right before anything is written: the target's, by serial, the size the admin saw, blank.
        output.Add($"Looking for LUN {serial} of {request.TargetIqn} …");
        var candidates = await ScanAsync(request.Portals, request.TargetIqn, cancellationToken).ConfigureAwait(false);
        var lun = candidates.FirstOrDefault(c => c.Serial == serial)
            ?? throw new RepositoryDiskException(
                $"the target {request.TargetIqn} shows no LUN with serial {serial} to this proxy" +
                (candidates.Count == 0 ? " (it shows none: is this proxy's initiator allowed on the target?)" : $" (it shows {string.Join(", ", candidates.Select(c => c.Serial ?? c.Device))})"));
        if (lun.SizeBytes != request.SizeBytes)
        {
            throw new RepositoryDiskException($"LUN {serial} has {lun.SizeBytes} bytes now, not {request.SizeBytes} as when it was chosen: scan again");
        }

        if (lun.Refusal is { } refusal)
        {
            throw new RepositoryDiskException($"LUN {serial} ({Path.Combine(devRoot, lun.Device)}): {refusal}");
        }

        var device = Path.Combine(devRoot, lun.Device);
        var partition = device + (char.IsAsciiDigit(lun.Device[^1]) ? "p1" : "1");
        var unit = MountUnit(mountPath);
        var unitFile = Path.Combine(etcRoot, "systemd", "system", unit);
        var dropIn = Path.Combine(etcRoot, "systemd", "system", "backdafuckup-proxy.service.d", $"repository-disk-{request.Name}.conf");
        var iscsiService = await IscsiServiceAsync(cancellationToken).ConfigureAwait(false);
        output.Add($"LUN {serial} is {device}, {lun.SizeBytes / (1024.0 * 1024 * 1024):0.#} GiB, blank.");

        async Task StepAsync(string program, params string[] arguments)
        {
            var shown = $"{program} {string.Join(' ', arguments)}";
            if (dryRun)
            {
                output.Add($"would run: {shown}");
                return;
            }

            output.Add($"run: {shown}");
            var (code, text) = await _run(program, arguments, cancellationToken).ConfigureAwait(false);
            if (code != 0)
            {
                throw new InvalidOperationException($"{shown} failed ({code}): {text.Trim()}");
            }
        }

        async Task WriteAsync(string file, string content)
        {
            if (dryRun)
            {
                output.Add($"would write {file}:");
                output.AddRange(content.TrimEnd('\n').Split('\n').Select(l => "    " + l));
                return;
            }

            output.Add($"write {file}");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, content, cancellationToken).ConfigureAwait(false);
        }

        // 1. The target logs in at boot (this target only; others keep their setting), and rides out outages of minutes.
        foreach (var portal in request.Portals)
        {
            await StepAsync("iscsiadm", "-m", "node", "-T", request.TargetIqn, "-p", portal, "-o", "update", "-n", "node.startup", "-v", "automatic").ConfigureAwait(false);
            await StepAsync("iscsiadm", "-m", "node", "-T", request.TargetIqn, "-p", portal, "-o", "update", "-n", "node.session.timeo.replacement_timeout",
                "-v", ReplacementTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)).ConfigureAwait(false);
        }

        if (iscsiService is not null)
        {
            await StepAsync("systemctl", "enable", iscsiService).ConfigureAwait(false);
        }

        // 2. One partition, XFS (no discard: a new thin LUN is empty already, and discarding a large one takes long).
        await StepAsync("parted", "-s", "-a", "optimal", device, "mklabel", "gpt", "mkpart", $"bdfu-{request.Name}", "xfs", "1MiB", "100%").ConfigureAwait(false);
        await StepAsync("udevadm", "settle", "--timeout=20").ConfigureAwait(false);
        await StepAsync("mkfs.xfs", "-q", "-K", "-L", request.Name, partition).ConfigureAwait(false);
        var uuid = "<the new file system's UUID>";
        if (!dryRun)
        {
            await _run("udevadm", ["settle", "--timeout=20"], cancellationToken).ConfigureAwait(false);
            var (code, text) = await _run("blkid", ["-s", "UUID", "-o", "value", partition], cancellationToken).ConfigureAwait(false);
            uuid = text.Trim();
            if (code != 0 || !Guid.TryParse(uuid, out _))
            {
                throw new InvalidOperationException($"blkid shows no UUID for {partition} after mkfs.xfs ({code}): {text.Trim()}");
            }

            output.Add($"The file system's UUID is {uuid}.");
        }

        // 3. The mount point, immutable while empty: unmounted, nothing lands on the system disk.
        await StepAsync("mkdir", "-p", mountPath).ConfigureAwait(false);
        await StepAsync("chattr", "+i", mountPath).ConfigureAwait(false);
        var after = iscsiService is null ? "network-online.target iscsid.service" : $"network-online.target iscsid.service {iscsiService}";
        await WriteAsync(unitFile, $"""
            # Written by backdafuckup-proxy for repository disk {request.Name}: LUN {serial} of {request.TargetIqn}.
            [Unit]
            Description=backdafuckup repository disk {request.Name}
            After={after}
            Wants={after}

            [Mount]
            What=/dev/disk/by-uuid/{uuid}
            Where={mountPath}
            Type=xfs
            Options=_netdev,noatime,nofail
            TimeoutSec=120

            [Install]
            WantedBy=remote-fs.target

            """).ConfigureAwait(false);
        await WriteAsync(dropIn, $"""
            # Written by backdafuckup-proxy for repository disk {request.Name}: the agent may write to the repository disks
            # under {mountRoot.TrimEnd('/')} (not to the disk's own path: a file system XFS shut down answers stat with an I/O
            # error, and the agent could not start to mount it again), and starts after the disk is mounted (or failed to).
            [Unit]
            Wants={unit}
            After={unit}

            [Service]
            ReadWritePaths=-{mountRoot.TrimEnd('/')}

            """).ConfigureAwait(false);
        await StepAsync("systemctl", "daemon-reload").ConfigureAwait(false);
        await StepAsync("systemctl", "enable", "--now", unit).ConfigureAwait(false);
        if (dryRun)
        {
            output.Add($"would record the disk in {registryPath}; the agent then restarts, so that its service may write to {mountPath}.");
            return null;
        }

        var record = new RepositoryDiskRecord(request.Name, serial, request.TargetIqn, request.Portals, mountPath, uuid, DateTimeOffset.UtcNow);
        var described = Describe(record);
        if (!described.Mounted)
        {
            throw new InvalidOperationException($"{mountPath} is not mounted after systemctl enable --now {unit}: {described.Problem}");
        }

        WriteRegistry([.. records, record]);
        output.Add($"Repository disk {request.Name} is ready at {mountPath} ({described.TotalBytes / (1024.0 * 1024 * 1024):0.#} GiB); recorded in {registryPath}.");
        return described;
    }

    public async Task<RepositoryDiskResult> RemoveAsync(string name, bool dryRun, CancellationToken cancellationToken)
    {
        var output = new List<string>();
        try
        {
            await RemoveCoreAsync(name, dryRun, output, cancellationToken).ConfigureAwait(false);
            return new RepositoryDiskResult(true, output, null);
        }
        catch (RepositoryDiskException ex)
        {
            output.Add($"Refused: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            output.Add($"Failed: {ex.Message}");
        }

        return new RepositoryDiskResult(false, output, null);
    }

    private async Task RemoveCoreAsync(string name, bool dryRun, List<string> output, CancellationToken cancellationToken)
    {
        var records = ReadRegistry();
        var record = records.FirstOrDefault(r => r.Name == name) ?? throw new RepositoryDiskException($"there is no repository disk named {name}");
        var unit = MountUnit(record.MountPath);
        var unitFile = Path.Combine(etcRoot, "systemd", "system", unit);
        var dropIn = Path.Combine(etcRoot, "systemd", "system", "backdafuckup-proxy.service.d", $"repository-disk-{name}.conf");
        output.Add($"Repository disk {name}: LUN {record.Serial} of {record.TargetIqn}, at {record.MountPath}. Its data stays on the LUN.");

        async Task StepAsync(bool tolerate, string program, params string[] arguments)
        {
            var shown = $"{program} {string.Join(' ', arguments)}";
            if (dryRun)
            {
                output.Add($"would run: {shown}");
                return;
            }

            output.Add($"run: {shown}");
            var (code, text) = await _run(program, arguments, cancellationToken).ConfigureAwait(false);
            if (code != 0 && !tolerate)
            {
                throw new InvalidOperationException($"{shown} failed ({code}): {text.Trim()}");
            }
        }

        void Remove(string file)
        {
            output.Add($"{(dryRun ? "would remove" : "remove")} {file}");
            if (!dryRun)
            {
                File.Delete(file);
            }
        }

        // 1. Unmounted and no longer mounted at boot; the agent's service no longer waits for it.
        await StepAsync(false, "systemctl", "disable", "--now", unit).ConfigureAwait(false);
        if (!dryRun && Mounts().Any(m => m.MountPoint == record.MountPath))
        {
            throw new InvalidOperationException($"{record.MountPath} is still mounted after systemctl disable --now {unit} (is something using it?)");
        }

        Remove(unitFile);
        Remove(dropIn);
        await StepAsync(false, "systemctl", "daemon-reload").ConfigureAwait(false);

        // 2. The mount point goes (it was immutable, so that nothing lands on the system disk).
        await StepAsync(false, "chattr", "-i", record.MountPath).ConfigureAwait(false);
        await StepAsync(false, "rmdir", record.MountPath).ConfigureAwait(false);

        // 3. The target: no longer logged in at boot, and logged out now, unless another repository disk uses it.
        if (records.Any(r => r.Name != name && r.TargetIqn == record.TargetIqn))
        {
            output.Add($"The target {record.TargetIqn} stays logged in: another repository disk uses it.");
        }
        else
        {
            foreach (var portal in record.Portals)
            {
                await StepAsync(false, "iscsiadm", "-m", "node", "-T", record.TargetIqn, "-p", portal, "-o", "update", "-n", "node.startup", "-v", "manual").ConfigureAwait(false);
                await StepAsync(true, "iscsiadm", "-m", "node", "-T", record.TargetIqn, "-p", portal, "--logout").ConfigureAwait(false);
            }
        }

        if (dryRun)
        {
            output.Add($"would remove the disk from {registryPath}; the agent then restarts.");
            return;
        }

        WriteRegistry([.. records.Where(r => r.Name != name)]);
        output.Add($"Repository disk {name} is removed; LUN {record.Serial} keeps its data.");
    }

    /// <summary>Discovers the target at each portal (new records only) and logs in; the node's start at boot is left as it is.</summary>
    private async Task LoginAsync(IReadOnlyList<string> portals, string targetIqn, CancellationToken cancellationToken)
    {
        if (portals.Count == 0)
        {
            throw new RepositoryDiskException("no portal: name the target's address (address or address:port)");
        }

        var reach = await IscsiPortals.ProbeAsync(portals, connect, cancellationToken).ConfigureAwait(false);
        if (reach.All(r => !r.Reachable))
        {
            throw new RepositoryDiskException(IscsiPortals.NoneReachable(reach, NetworkAddresses.Ipv4()).Replace("the array's", "the target's", StringComparison.Ordinal));
        }

        var errors = reach.Where(r => !r.Reachable).Select(r => $"{r.Portal}: {r.Error}").ToList();
        var loggedIn = 0;
        foreach (var portal in portals.Where((_, i) => reach[i].Reachable))
        {
            var (discovered, discovery) = await BoundedAsync(["-m", "discovery", "-t", "sendtargets", "-p", portal, "-o", "new"], IscsiadmInitiator.DiscoveryTimeout, cancellationToken).ConfigureAwait(false);
            if (discovered != 0 || !discovery.Contains(targetIqn, StringComparison.Ordinal))
            {
                errors.Add($"{portal}: discovery {(discovered != 0 ? $"failed ({discovered}): {discovery.Trim()}" : $"did not list {targetIqn}")}");
                continue;
            }

            var (code, text) = await BoundedAsync(["-m", "node", "-T", targetIqn, "-p", portal, "--login"], IscsiadmInitiator.LoginTimeout, cancellationToken).ConfigureAwait(false);
            if (code is 0 or SessionExists)
            {
                loggedIn++;
            }
            else
            {
                errors.Add($"{portal}: login failed ({code}): {text.Trim()}");
            }
        }

        if (loggedIn == 0)
        {
            throw new RepositoryDiskException($"no login to {targetIqn}: {string.Join("; ", errors)}");
        }
    }

    private async Task<(int Code, string Output)> BoundedAsync(string[] arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            return await _run("iscsiadm", arguments, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (-1, $"no answer within {timeout.TotalSeconds:0} s");
        }
    }

    /// <summary>The disks attached through the sessions of the target (iscsiadm -m session -P 3).</summary>
    private async Task<HashSet<string>> AttachedAsync(string targetIqn, CancellationToken cancellationToken)
    {
        var (code, text) = await _run("iscsiadm", ["-m", "session", "-P", "3"], cancellationToken).ConfigureAwait(false);
        var attached = new HashSet<string>(StringComparer.Ordinal);
        if (code != 0)
        {
            return attached;
        }

        string? target = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("Target: ", StringComparison.Ordinal))
            {
                target = line["Target: ".Length..].Split(' ', 2)[0];
            }
            else if (target == targetIqn && AttachedDisk().Match(line) is { Success: true } match)
            {
                attached.Add(match.Groups[1].Value);
            }
        }

        return attached;
    }

    private async Task<string?> RefusalAsync(ProxyDevice device, IReadOnlyList<RepositoryDiskRecord> records, IReadOnlyList<Mount> mounts, CancellationToken cancellationToken)
    {
        if (device.Serial is not { Length: > 0 } serial)
        {
            return "it reports no WWN or serial to identify it by";
        }

        if (records.FirstOrDefault(r => r.Serial == serial) is { } record)
        {
            return $"it is repository disk {record.Name} already ({record.MountPath})";
        }

        var block = Path.Combine(sysRoot, "block", device.Name);
        if (Directory.Exists(block) && Directory.EnumerateDirectories(block, device.Name + "*").Any())
        {
            return "it has partitions";
        }

        var holders = Path.Combine(block, "holders");
        if (Directory.Exists(holders) && Directory.EnumerateFileSystemEntries(holders).Select(Path.GetFileName).ToList() is { Count: > 0 } held)
        {
            return $"it is in use by {string.Join(", ", held)} (LVM, multipath or RAID)";
        }

        if (mounts.FirstOrDefault(m => m.Source == device.Path || PartitionOf(device.Path).IsMatch(m.Source)) is { } mount)
        {
            return $"it is mounted at {mount.MountPoint}";
        }

        var (code, text) = await _run("blkid", ["-p", "-o", "export", device.Path], cancellationToken).ConfigureAwait(false);
        if (code == 0)
        {
            var values = text.Split('\n', StringSplitOptions.TrimEntries).Select(l => l.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1], StringComparer.Ordinal);
            return $"it carries a {values.GetValueOrDefault("TYPE") ?? values.GetValueOrDefault("PTTYPE") ?? "file system or partition"} signature";
        }

        if (code != BlkidNothing)
        {
            return $"blkid could not read it ({code}): {text.Trim()}";
        }

        try
        {
            using var handle = File.OpenHandle(device.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var length = device.SizeBytes > 0 ? device.SizeBytes : RandomAccess.GetLength(handle);
            var buffer = new byte[BlankBytes];
            foreach (var (offset, where) in new[] { (0L, "first"), (Math.Max(0, length - BlankBytes), "last") })
            {
                var read = await RandomAccess.ReadAsync(handle, buffer, offset, cancellationToken).ConfigureAwait(false);
                if (buffer.AsSpan(0, read).ContainsAnyExcept((byte)0))
                {
                    return $"it is not blank: its {where} MiB holds data";
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"it cannot be read: {ex.Message}";
        }

        return null;
    }

    /// <summary>The service that logs in to automatic targets at boot: open-iscsi (Debian, Ubuntu) or iscsi (RHEL); null if neither exists.</summary>
    private async Task<string?> IscsiServiceAsync(CancellationToken cancellationToken)
    {
        foreach (var service in new[] { "open-iscsi.service", "iscsi.service" })
        {
            var (code, _) = await _run("systemctl", ["cat", service], cancellationToken).ConfigureAwait(false);
            if (code == 0)
            {
                return service;
            }
        }

        return null;
    }

    private ProxyRepositoryDisk Describe(RepositoryDiskRecord record)
    {
        var (mounted, problem) = MountState(record);
        long total = 0, free = 0;
        if (mounted)
        {
            try
            {
                var drive = new DriveInfo(record.MountPath);
                (total, free) = (drive.TotalSize, drive.AvailableFreeSpace);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                (mounted, problem) = (false, $"its file system does not answer ({ex.Message}): the LUN may be gone; check the iSCSI session to {record.TargetIqn}");
            }
        }

        // statfs answers even from a file system XFS shut down after I/O errors; reading its root does not.
        if (mounted && FileSystemFailure(record) is { } failure)
        {
            (mounted, problem) = (false, $"its file system was shut down after I/O errors ({failure}): the LUN was unreachable for longer than the iSCSI timeout. " +
                                         "The agent mounts it again once the LUN answers.");
        }

        return new ProxyRepositoryDisk(record.Name, record.Serial, record.TargetIqn, record.MountPath, "xfs", record.FsUuid, mounted, total, free, problem, record.Portals);
    }

    /// <summary>Why the mounted file system cannot be read (an I/O error reading its root), or null.</summary>
    private string? FileSystemFailure(RepositoryDiskRecord record)
    {
        try
        {
            _readDirectory(record.MountPath);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// The repository disks to mount again: mounted, but their file system shut down after I/O errors, while the LUN
    /// answers again (its partition reads). Mounting again replays the XFS log.
    /// </summary>
    public IReadOnlyList<string> NeedingRemount()
    {
        var names = new List<string>();
        foreach (var record in ReadRegistry())
        {
            if (!MountState(record).Mounted || FileSystemFailure(record) is null)
            {
                continue;
            }

            try
            {
                using var handle = File.OpenHandle(Path.Combine(devRoot, "disk", "by-uuid", record.FsUuid), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                RandomAccess.Read(handle, new byte[4096], 0);
                names.Add(record.Name);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The LUN does not answer yet: nothing to mount again.
            }
        }

        return names;
    }

    /// <summary>
    /// Gives each repository disk's target the longer iSCSI timeout (<see cref="ReplacementTimeoutSeconds"/>): its node
    /// records for the next login, and its sessions now (recovery_tmo in sysfs). For disks prepared before it existed.
    /// </summary>
    public async Task EnsureTimeoutsAsync(CancellationToken cancellationToken)
    {
        var value = ReplacementTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        foreach (var record in ReadRegistry())
        {
            foreach (var portal in record.Portals)
            {
                await _run("iscsiadm", ["-m", "node", "-T", record.TargetIqn, "-p", portal, "-o", "update", "-n", "node.session.timeo.replacement_timeout", "-v", value], cancellationToken)
                    .ConfigureAwait(false);
            }

            var sessions = Path.Combine(sysRoot, "class", "iscsi_session");
            if (!Directory.Exists(sessions))
            {
                continue;
            }

            foreach (var session in Directory.EnumerateFileSystemEntries(sessions))
            {
                try
                {
                    var target = Path.Combine(session, "targetname");
                    var timeout = Path.Combine(session, "recovery_tmo");
                    if (File.Exists(target) && File.ReadAllText(target).Trim() == record.TargetIqn && File.Exists(timeout) && File.ReadAllText(timeout).Trim() != value)
                    {
                        await File.WriteAllTextAsync(timeout, value, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Left as it is; the node record applies at the next login.
                }
            }
        }
    }

    /// <summary>
    /// remount-repository-disk (as root, outside the agent): stops the agent (whose files keep the shut-down file system
    /// busy), mounts the disk again (XFS replays its log), and starts the agent again in any case.
    /// </summary>
    public async Task<IReadOnlyList<string>> RemountAsync(string name, string agentService, CancellationToken cancellationToken)
    {
        var output = new List<string>();
        var record = ReadRegistry().FirstOrDefault(r => r.Name == name) ?? throw new RepositoryDiskException($"there is no repository disk named {name}");
        var unit = MountUnit(record.MountPath);
        await File.WriteAllTextAsync(RemountStamp(name), DateTimeOffset.UtcNow.ToString("O"), cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var (program, arguments) in new (string, string[])[] { ("systemctl", ["stop", agentService]), ("systemctl", ["restart", unit]) })
            {
                var (code, text) = await _run(program, arguments, cancellationToken).ConfigureAwait(false);
                output.Add($"{program} {string.Join(' ', arguments)}: {(code == 0 ? "ok" : $"failed ({code}): {text.Trim()}")}");
            }

            var state = Describe(record);
            output.Add(state.Mounted ? $"Repository disk {name} is mounted again at {record.MountPath}." : $"Repository disk {name}: {state.Problem}");
        }
        finally
        {
            var (code, text) = await _run("systemctl", ["start", agentService], CancellationToken.None).ConfigureAwait(false);
            output.Add($"systemctl start {agentService}: {(code == 0 ? "ok" : $"failed ({code}): {text.Trim()}")}");
        }

        return output;
    }

    private (bool Mounted, string? Problem) MountState(RepositoryDiskRecord record)
    {
        if (Mounts().FirstOrDefault(m => m.MountPoint == record.MountPath) is not { } mount)
        {
            return (false, $"it is not mounted (is LUN {record.Serial} of {record.TargetIqn} logged in? systemctl status {MountUnit(record.MountPath)})");
        }

        if (DeviceNumber(Path.Combine(devRoot, "disk", "by-uuid", record.FsUuid)) is not { } expected)
        {
            return (false, $"no file system with UUID {record.FsUuid} is present (is LUN {record.Serial} of {record.TargetIqn} logged in?), but {mount.Source} is mounted there");
        }

        return expected == mount.Device ? (true, null) : (false, $"another file system ({mount.Source}) is mounted at {record.MountPath}, not {record.FsUuid}");
    }

    /// <summary>"major:minor" of the block device a /dev link points to, or null.</summary>
    private string? DeviceNumber(string link)
    {
        try
        {
            if (File.ResolveLinkTarget(link, returnFinalTarget: true) is not { } target)
            {
                return null;
            }

            var dev = Path.Combine(sysRoot, "class", "block", target.Name, "dev");
            return File.Exists(dev) ? File.ReadAllText(dev).Trim() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private sealed record Mount(string Device, string MountPoint, string FileSystem, string Source);

    /// <summary>The mounts this process sees (/proc/self/mountinfo).</summary>
    private List<Mount> Mounts()
    {
        var mounts = new List<Mount>();
        var file = Path.Combine(procRoot, "self", "mountinfo");
        if (!File.Exists(file))
        {
            return mounts;
        }

        foreach (var line in File.ReadAllLines(file))
        {
            // 36 35 98:0 /mnt1 /mnt/parent rw,noatime master:1 - ext3 /dev/root rw,errors=continue
            var dash = line.IndexOf(" - ", StringComparison.Ordinal);
            var fields = line.Split(' ');
            if (dash < 0 || fields.Length < 5)
            {
                continue;
            }

            var tail = line[(dash + 3)..].Split(' ');
            mounts.Add(new Mount(fields[2], Unescape(fields[4]), tail[0], tail.Length > 1 ? Unescape(tail[1]) : string.Empty));
        }

        return mounts;
    }

    private static string Unescape(string text) =>
        OctalEscape().Replace(text, m => ((char)Convert.ToInt32(m.Groups[1].Value, 8)).ToString());

    private IReadOnlyList<RepositoryDiskRecord> ReadRegistry() => RepositoryDiskRegistry.Read(registryPath);

    private void WriteRegistry(IReadOnlyList<RepositoryDiskRecord> records) => RepositoryDiskRegistry.Write(registryPath, records);

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,11}$")]
    private static partial Regex NameRule();

    private static Regex PartitionOf(string device) => new($"^{Regex.Escape(device)}p?[0-9]+$", RegexOptions.CultureInvariant);

    [GeneratedRegex(@"Attached scsi disk (\S+)")]
    private static partial Regex AttachedDisk();

    [GeneratedRegex(@"\\([0-7]{3})")]
    private static partial Regex OctalEscape();

    /// <summary>A refusal (the request or the LUN does not qualify): nothing was changed.</summary>
    private sealed class RepositoryDiskException(string message) : InvalidOperationException(message);

}
