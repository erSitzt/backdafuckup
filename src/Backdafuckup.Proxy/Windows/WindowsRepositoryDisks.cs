using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;

namespace Backdafuckup.Proxy.Windows;

/// <summary>The volume at a drive root as Windows sees it now: its volume name (<c>\\?\Volume{…}\</c>), size, free space, file system.</summary>
public sealed record WindowsVolumeState(string VolumeName, long TotalBytes, long FreeBytes, string FileSystem);

/// <summary>
/// Repository disks on Windows (spec 2026-11-24-1246, stage 2): an iSCSI LUN of the admin's target, blank (no partition
/// table, not the boot or system disk, first and last MiB zero), becomes one GPT partition with ReFS (64K clusters; NTFS
/// 64K before Windows Server 2019 and on client editions) under a free drive letter. The session to the target is made
/// persistent (reconnected at boot), the disk is set online and writable once (the SAN policy keeps new shared disks
/// offline; a disk brought online stays so), and the agent's service starts after the iSCSI initiator. A repository on
/// the disk opens only while that volume (by its volume name) has the drive letter: a missing disk leaves no path to
/// write to by mistake. The agent runs as LocalSystem and prepares the disk itself.
/// </summary>
public sealed class WindowsRepositoryDisks(
    PowerShellRunner powershell,
    IWindowsDisks disks,
    string registryPath,
    string serviceName,
    Func<string, WindowsVolumeState?>? volumeAt = null,
    Func<string, int, CancellationToken, Task>? connect = null)
    : IRepositoryDisks
{
    /// <summary>The cluster size: 64K, as for backup repositories on ReFS or NTFS generally recommended.</summary>
    public const int AllocationUnit = 65536;

    /// <summary>Windows Server 2019: from there ReFS is used (block cloning and integrity streams are mature).</summary>
    private const int ReFsMinimumBuild = 17763;

    private const int BlankBytes = 1 << 20;
    private readonly Func<string, WindowsVolumeState?> _volumeAt = volumeAt ?? (OperatingSystem.IsWindows() ? Win32Volumes.At : _ => null);

    public IReadOnlyList<ProxyRepositoryDisk> List() => [.. RepositoryDiskRegistry.Read(registryPath).Select(Describe)];

    public string? PathRefusal(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var normalized = path.Replace('/', '\\');
        foreach (var record in RepositoryDiskRegistry.Read(registryPath))
        {
            if (normalized.StartsWith(record.MountPath, StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, record.MountPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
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
        if (portals.Count == 0)
        {
            throw new InvalidOperationException("no portal: name the target's address (address or address:port)");
        }

        var reach = await IscsiPortals.ProbeAsync(portals, connect, cancellationToken).ConfigureAwait(false);
        if (reach.All(r => !r.Reachable))
        {
            throw new InvalidOperationException(IscsiPortals.NoneReachable(reach, NetworkAddresses.Ipv4()).Replace("the array's", "the target's", StringComparison.Ordinal));
        }

        var reachable = portals.Where((_, i) => reach[i].Reachable).Select(IscsiPortals.Split).ToList();
        var portalList = string.Join(", ", reachable.Select(p => $"@{{ a = {PowerShell.Quote(p.Host)}; p = {p.Port.ToString(CultureInfo.InvariantCulture)} }}"));
        var (code, output) = await powershell(
            $"$t = {PowerShell.Quote(targetIqn)}; $portals = @({portalList}); " +
            "foreach ($p in $portals) { if (-not (Get-IscsiTargetPortal -ErrorAction SilentlyContinue | Where-Object { $_.TargetPortalAddress -eq $p.a -and $_.TargetPortalPortNumber -eq $p.p })) " +
            "{ New-IscsiTargetPortal -TargetPortalAddress $p.a -TargetPortalPortNumber $p.p | Out-Null } }; " +
            "if (-not (Get-IscsiTarget | Where-Object { $_.NodeAddress -eq $t })) { Update-IscsiTarget | Out-Null }; " +
            "if (-not (Get-IscsiTarget | Where-Object { $_.NodeAddress -eq $t })) { throw \"the portal(s) do not list $t\" }; " +
            "if (-not (Get-IscsiSession -ErrorAction SilentlyContinue | Where-Object { $_.TargetNodeAddress -eq $t -and $_.IsConnected })) " +
            "{ Connect-IscsiTarget -NodeAddress $t -TargetPortalAddress $portals[0].a -TargetPortalPortNumber $portals[0].p | Out-Null }; " +
            "Update-HostStorageCache; " +
            "$d = @(Get-IscsiSession | Where-Object { $_.TargetNodeAddress -eq $t } | Get-Disk | Sort-Object Number -Unique | ForEach-Object { [pscustomobject]@{ " +
            "number = $_.Number; uniqueId = $_.UniqueId; size = $_.Size; style = [string]$_.PartitionStyle; partitions = $_.NumberOfPartitions; " +
            "boot = $_.IsBoot; system = $_.IsSystem; model = $_.FriendlyName } }); ConvertTo-Json -InputObject $d -Compress",
            cancellationToken).ConfigureAwait(false);
        if (code != 0)
        {
            throw new InvalidOperationException($"no login to {targetIqn}: {output}");
        }

        var records = RepositoryDiskRegistry.Read(registryPath);
        var windowsDisks = disks.List();
        var candidates = new List<ProxyDiskCandidate>();
        foreach (var lun in Luns(output))
        {
            var disk = windowsDisks.FirstOrDefault(d => d.Number == lun.Number);
            var serial = disk?.Naa ?? (lun.UniqueId is { Length: > 0 } id ? DeviceSerials.Normalize(id) : null);
            candidates.Add(new ProxyDiskCandidate($"disk {lun.Number}", serial, lun.Size, lun.Model, await RefusalAsync(lun, disk, serial, records, cancellationToken).ConfigureAwait(false)));
        }

        return candidates;
    }

    public async Task<RepositoryDiskResult> PrepareAsync(RepositoryDiskRequest request, bool dryRun, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var output = new List<string>();
        try
        {
            return new RepositoryDiskResult(true, output, await PrepareCoreAsync(request, dryRun, output, cancellationToken).ConfigureAwait(false));
        }
        catch (RefusedException ex)
        {
            output.Add($"Refused: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            output.Add($"Failed: {ex.Message}");
        }

        return new RepositoryDiskResult(false, output, null);
    }

    private async Task<ProxyRepositoryDisk?> PrepareCoreAsync(RepositoryDiskRequest request, bool dryRun, List<string> output, CancellationToken cancellationToken)
    {
        if (LinuxRepositoryDisks.NameRefusal(request.Name) is { } nameRefusal)
        {
            throw new RefusedException(nameRefusal);
        }

        var records = RepositoryDiskRegistry.Read(registryPath);
        var serial = DeviceSerials.Normalize(request.Serial ?? string.Empty);
        if (records.FirstOrDefault(r => r.Name == request.Name) is { } named)
        {
            throw new RefusedException($"there is a repository disk named {request.Name} already (LUN {named.Serial}, {named.MountPath})");
        }

        if (records.FirstOrDefault(r => r.Serial == serial) is { } same)
        {
            throw new RefusedException($"LUN {serial} is repository disk {same.Name} already ({same.MountPath})");
        }

        output.Add($"Looking for LUN {serial} of {request.TargetIqn} …");
        var candidates = await ScanAsync(request.Portals, request.TargetIqn, cancellationToken).ConfigureAwait(false);
        var lun = candidates.FirstOrDefault(c => c.Serial == serial)
            ?? throw new RefusedException(
                $"the target {request.TargetIqn} shows no LUN with serial {serial} to this proxy" +
                (candidates.Count == 0 ? " (it shows none: is this proxy's initiator allowed on the target?)" : $" (it shows {string.Join(", ", candidates.Select(c => c.Serial ?? c.Device))})"));
        if (lun.SizeBytes != request.SizeBytes)
        {
            throw new RefusedException($"LUN {serial} has {lun.SizeBytes} bytes now, not {request.SizeBytes} as when it was chosen: scan again");
        }

        if (lun.Refusal is { } refusal)
        {
            throw new RefusedException($"LUN {serial} ({lun.Device}): {refusal}");
        }

        var number = int.Parse(lun.Device["disk ".Length..], CultureInfo.InvariantCulture);
        var (letter, fileSystem) = await FactsAsync(cancellationToken).ConfigureAwait(false);
        var root = $"{letter}:\\";
        output.Add($"LUN {serial} is disk {number}, {lun.SizeBytes / (1024.0 * 1024 * 1024):0.#} GiB, blank; it gets drive letter {letter}: and {fileSystem} with 64K clusters.");

        async Task<string> StepAsync(string script)
        {
            if (dryRun)
            {
                output.Add($"would run: {script}");
                return string.Empty;
            }

            output.Add($"run: {script}");
            var (code, text) = await powershell(script, cancellationToken).ConfigureAwait(false);
            return code == 0 ? text : throw new InvalidOperationException($"{script} failed ({code}): {text}");
        }

        var target = PowerShell.Quote(request.TargetIqn);
        var service = PowerShell.Quote(serviceName);
        var n = number.ToString(CultureInfo.InvariantCulture);
        await StepAsync($"Get-IscsiSession | Where-Object {{ $_.TargetNodeAddress -eq {target} -and -not $_.IsPersistent }} | Register-IscsiSession").ConfigureAwait(false);
        await StepAsync($"$d = Get-Disk -Number {n}; if ([string]$d.PartitionStyle -ne 'RAW' -or $d.Size -ne {request.SizeBytes.ToString(CultureInfo.InvariantCulture)}) " +
                        $"{{ throw \"disk {n} is no longer the blank LUN that was chosen\" }}; Set-Disk -Number {n} -IsOffline $false; Set-Disk -Number {n} -IsReadOnly $false").ConfigureAwait(false);
        await StepAsync($"Initialize-Disk -Number {n} -PartitionStyle GPT").ConfigureAwait(false);
        await StepAsync($"New-Partition -DiskNumber {n} -UseMaximumSize -DriveLetter {letter} | Out-Null").ConfigureAwait(false);
        await StepAsync($"Format-Volume -DriveLetter {letter} -FileSystem {fileSystem} -AllocationUnitSize {AllocationUnit.ToString(CultureInfo.InvariantCulture)} " +
                        $"-NewFileSystemLabel {PowerShell.Quote(request.Name)} -Confirm:$false | Out-Null").ConfigureAwait(false);
        await StepAsync($"$s = Get-Service -Name {service}; $d = @(@($s.ServicesDependedOn | ForEach-Object Name) + 'MSiSCSI' | Select-Object -Unique); " +
                        $"sc.exe config {service} depend= ($d -join '/') | Out-Null; if ($LASTEXITCODE) {{ throw \"sc.exe config failed ($LASTEXITCODE)\" }}").ConfigureAwait(false);
        var volume = (await StepAsync($"(Get-Volume -DriveLetter {letter}).UniqueId").ConfigureAwait(false)).Trim();
        if (dryRun)
        {
            output.Add($"would record the disk in {registryPath}.");
            return null;
        }

        var record = new RepositoryDiskRecord(request.Name, serial, request.TargetIqn, request.Portals, root, volume, DateTimeOffset.UtcNow);
        var described = Describe(record);
        if (!described.Mounted)
        {
            throw new InvalidOperationException($"{root} is not usable after formatting: {described.Problem}");
        }

        RepositoryDiskRegistry.Write(registryPath, [.. records, record]);
        output.Add($"Repository disk {request.Name} is ready at {root} ({described.FileSystem}, {described.TotalBytes / (1024.0 * 1024 * 1024):0.#} GiB); recorded in {registryPath}.");
        return described;
    }

    public async Task<RepositoryDiskResult> RemoveAsync(string name, bool dryRun, CancellationToken cancellationToken)
    {
        var output = new List<string>();
        try
        {
            var records = RepositoryDiskRegistry.Read(registryPath);
            var record = records.FirstOrDefault(r => r.Name == name) ?? throw new RefusedException($"there is no repository disk named {name}");
            output.Add($"Repository disk {name}: LUN {record.Serial} of {record.TargetIqn}, at {record.MountPath}. Its data stays on the LUN.");

            async Task StepAsync(string script)
            {
                if (dryRun)
                {
                    output.Add($"would run: {script}");
                    return;
                }

                output.Add($"run: {script}");
                var (code, text) = await powershell(script, cancellationToken).ConfigureAwait(false);
                if (code != 0)
                {
                    throw new InvalidOperationException($"{script} failed ({code}): {text}");
                }
            }

            // The LUN offline (its drive letter goes with it); the target's session ends unless another repository disk uses it.
            await StepAsync($"$d = @(Get-Disk | Where-Object {{ ([string]$_.UniqueId -replace '[^0-9A-Fa-f]', '').ToLowerInvariant() -eq {PowerShell.Quote(record.Serial)} }}); " +
                            $"if ($d.Count -ne 1) {{ throw \"LUN {record.Serial} is not one disk here ($($d.Count))\" }}; Set-Disk -Number $d[0].Number -IsOffline $true").ConfigureAwait(false);
            if (records.Any(r => r.Name != name && r.TargetIqn == record.TargetIqn))
            {
                output.Add($"The target {record.TargetIqn} stays connected: another repository disk uses it.");
            }
            else
            {
                var target = PowerShell.Quote(record.TargetIqn);
                await StepAsync($"Get-IscsiSession | Where-Object {{ $_.TargetNodeAddress -eq {target} -and $_.IsPersistent }} | " +
                                "ForEach-Object { Unregister-IscsiSession -SessionIdentifier $_.SessionIdentifier }; " +
                                $"Disconnect-IscsiTarget -NodeAddress {target} -Confirm:$false -ErrorAction SilentlyContinue").ConfigureAwait(false);
            }

            if (dryRun)
            {
                output.Add($"would remove the disk from {registryPath}.");
            }
            else
            {
                RepositoryDiskRegistry.Write(registryPath, [.. records.Where(r => r.Name != name)]);
                output.Add($"Repository disk {name} is removed; LUN {record.Serial} keeps its data.");
            }

            return new RepositoryDiskResult(true, output, null);
        }
        catch (RefusedException ex)
        {
            output.Add($"Refused: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            output.Add($"Failed: {ex.Message}");
        }

        return new RepositoryDiskResult(false, output, null);
    }

    /// <summary>A free drive letter (Z downwards, not below F) and the file system for this Windows.</summary>
    private async Task<(char Letter, string FileSystem)> FactsAsync(CancellationToken cancellationToken)
    {
        var (code, output) = await powershell(
            "$l = @(@(Get-Volume | Where-Object { $_.DriveLetter } | ForEach-Object { [string]$_.DriveLetter }) + @(Get-PSDrive -PSProvider FileSystem | ForEach-Object Name)); " +
            "$o = Get-CimInstance Win32_OperatingSystem; [pscustomobject]@{ letters = ($l -join ''); product = [int]$o.ProductType; build = [int]$o.BuildNumber } | ConvertTo-Json -Compress",
            cancellationToken).ConfigureAwait(false);
        if (code != 0)
        {
            throw new InvalidOperationException($"the drive letters in use cannot be read: {output}");
        }

        using var json = JsonDocument.Parse(output);
        var used = (json.RootElement.GetProperty("letters").GetString() ?? string.Empty).ToUpperInvariant();
        var free = Enumerable.Range('F', 'Z' - 'F' + 1).Reverse().Select(c => (char)c).Where(c => !used.Contains(c, StringComparison.Ordinal)).ToList();
        if (free.Count == 0)
        {
            throw new RefusedException("no drive letter from F: to Z: is free");
        }

        var server = json.RootElement.GetProperty("product").GetInt32() != 1;
        return (free[0], server && json.RootElement.GetProperty("build").GetInt32() >= ReFsMinimumBuild ? "ReFS" : "NTFS");
    }

    private sealed record Lun(int Number, string? UniqueId, long Size, string Style, int Partitions, bool Boot, bool System, string? Model);

    private static IEnumerable<Lun> Luns(string json)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
        var items = document.RootElement.ValueKind == JsonValueKind.Array ? document.RootElement.EnumerateArray().ToList() : [document.RootElement];
        foreach (var item in items)
        {
            string? Text(string name) => item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            bool Flag(string name) => item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
            yield return new Lun(item.GetProperty("number").GetInt32(), Text("uniqueId"), item.GetProperty("size").GetInt64(), Text("style") ?? "?",
                item.TryGetProperty("partitions", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 0, Flag("boot"), Flag("system"), Text("model"));
        }
    }

    private async Task<string?> RefusalAsync(Lun lun, WindowsDisk? disk, string? serial, IReadOnlyList<RepositoryDiskRecord> records, CancellationToken cancellationToken)
    {
        await Task.Yield();
        if (serial is not { Length: > 0 })
        {
            return "it reports no WWN or serial to identify it by";
        }

        if (records.FirstOrDefault(r => r.Serial == serial) is { } record)
        {
            return $"it is repository disk {record.Name} already ({record.MountPath})";
        }

        if (lun.Boot || lun.System)
        {
            return "it is the boot or system disk";
        }

        if (!string.Equals(lun.Style, "RAW", StringComparison.OrdinalIgnoreCase))
        {
            return $"it carries a {lun.Style} partition table";
        }

        if (lun.Partitions > 0)
        {
            return "it has partitions";
        }

        if (disk is null)
        {
            return "it cannot be opened (Windows lists no physical drive with its number)";
        }

        try
        {
            using var handle = disks.OpenRead(disk);
            return Blank(handle, disk.SizeBytes > 0 ? disk.SizeBytes : RandomAccess.GetLength(handle), Math.Max(512, disk.SectorSize));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"it cannot be read: {ex.Message}";
        }
    }

    /// <summary>Why the disk is not blank (data in its first or last MiB), or null; reads through an aligned buffer (no cache).</summary>
    private static unsafe string? Blank(Microsoft.Win32.SafeHandles.SafeFileHandle handle, long length, int sector)
    {
        var buffer = (byte*)NativeMemory.AlignedAlloc(BlankBytes, 4096);
        try
        {
            var span = new Span<byte>(buffer, BlankBytes);
            foreach (var (offset, where) in new[] { (0L, "first"), (Math.Max(0, (length - BlankBytes) / sector * sector), "last") })
            {
                var read = RandomAccess.Read(handle, span, offset);
                if (span[..read].ContainsAnyExcept((byte)0))
                {
                    return $"it is not blank: its {where} MiB holds data";
                }
            }

            return null;
        }
        finally
        {
            NativeMemory.AlignedFree(buffer);
        }
    }

    private ProxyRepositoryDisk Describe(RepositoryDiskRecord record)
    {
        var state = _volumeAt(record.MountPath);
        string? problem = state is null
            ? $"the volume is not there (is the iSCSI session to {record.TargetIqn} connected, and disk online?)"
            : !string.Equals(state.VolumeName, record.FsUuid, StringComparison.OrdinalIgnoreCase)
                ? $"another volume ({state.VolumeName}) has the drive letter {record.MountPath}, not {record.FsUuid}"
                : null;
        return problem is null
            ? new ProxyRepositoryDisk(record.Name, record.Serial, record.TargetIqn, record.MountPath, state!.FileSystem, record.FsUuid, true, state.TotalBytes, state.FreeBytes, null, record.Portals)
            : new ProxyRepositoryDisk(record.Name, record.Serial, record.TargetIqn, record.MountPath, state?.FileSystem ?? "?", record.FsUuid, false, 0, 0, problem, record.Portals);
    }

    private sealed class RefusedException(string message) : InvalidOperationException(message);
}

/// <summary>The volume at a drive root through Win32.</summary>
[SupportedOSPlatform("windows")]
internal static partial class Win32Volumes
{
    public static WindowsVolumeState? At(string root)
    {
        var name = new char[64];
        if (!GetVolumeNameForVolumeMountPointW(root, name, name.Length))
        {
            return null;
        }

        try
        {
            var drive = new DriveInfo(root);
            return drive.IsReady ? new WindowsVolumeState(new string(name).TrimEnd('\0'), drive.TotalSize, drive.AvailableFreeSpace, drive.DriveFormat) : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeNameForVolumeMountPointW(string mountPoint, [Out] char[] volumeName, int length);
}
