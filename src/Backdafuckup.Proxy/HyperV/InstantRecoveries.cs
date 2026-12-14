using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Backdafuckup.Core.HyperV;
using Backdafuckup.Nbd;
using Backdafuckup.Vhdx;
using DiskAccessLibrary;

namespace Backdafuckup.Proxy.HyperV;

/// <summary>
/// The instant recoveries a Hyper-V host presents (spec 2026-12-13-2014, Task 8): per recovery, instant disks with their
/// overlays in the VM's folder, read from the backup server over tunnels, behind a loopback iSCSI target the host's own
/// initiator logs in to. A state file per recovery in the agent's data folder lets a restarted agent serve the overlays
/// again on the same port; the server then connects the disks to their sources again. The move to production copies the
/// disks into VHDX files while the VM runs and swaps them in after a clean shutdown.
/// </summary>
/// <param name="stateFolder">Where the state files go (the agent's data folder, SYSTEM and administrators only).</param>
/// <param name="tunnel">Opens the tunnel the server serves a disk on (stream id, token).</param>
public sealed class InstantRecoveries(IHyperVHost host, string stateFolder, Func<Guid, string, CancellationToken, Task<Stream>> tunnel, Action<string> log) : IAsyncDisposable
{
    private const int Piece = 1 << 20;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly ConcurrentDictionary<string, Presented> _presented = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>How many instant recoveries this host presents: while any, the agent neither updates nor restarts.</summary>
    public int Count => _presented.Count;

    /// <param name="MoveFiles">The VHDX files a move began (deleted when a move starts again or the recovery ends).</param>
    private sealed record State(string Id, string Folder, string TargetName, string SerialPrefix, int Port, IReadOnlyList<StateDisk> Disks, IReadOnlyList<string>? MoveFiles = null);

    private sealed record StateDisk(string Key, long SizeBytes, string File, int SectorSize = 512);

    private sealed class Presented(State state, IReadOnlyList<InstantDisk> disks, InstantTarget target)
    {
        public State State { get; set; } = state;

        public IReadOnlyList<InstantDisk> Disks { get; } = disks;

        public InstantTarget Target { get; } = target;

        public int?[] Numbers { get; } = new int?[disks.Count];

        public IInstantBase?[] Bases { get; } = new IInstantBase?[disks.Count];

        public MoveState? Move { get; set; }
    }

    private sealed class MoveState(IReadOnlyList<string> paths, IReadOnlyList<VhdxWriter> writers)
    {
        public IReadOnlyList<string> Paths { get; } = paths;

        public IReadOnlyList<VhdxWriter> Writers { get; } = writers;

        public long[] Copied { get; } = new long[paths.Count];

        public CancellationTokenSource Stop { get; } = new();

        public string Phase { get; set; } = "copying";

        public string? Error { get; set; }

        public Task? Copy { get; set; }
    }

    private string StatePath(string id) => Path.Combine(stateFolder, $"instant-{id}.json");

    /// <summary>At the agent's start: the overlays of every instant recovery it presented, served again on the same port (without sources until the server sends them).</summary>
    public void Resume()
    {
        if (!Directory.Exists(stateFolder))
        {
            return;
        }

        foreach (var file in Directory.GetFiles(stateFolder, "instant-*.json"))
        {
            try
            {
                var state = JsonSerializer.Deserialize<State>(File.ReadAllText(file), Json) ?? throw new InvalidDataException("empty");
                var disks = state.Disks.Select(d => InstantDisk.Open(state.Folder, d.File, d.SizeBytes, d.SectorSize)).ToList();
                var target = new InstantTarget(state.TargetName, disks, state.SerialPrefix, state.Port, (e, n) => host.AuthorizeInstant(e, n, state.Port), log);
                _presented[state.Id] = new Presented(state, disks, target);
                log($"Instant recovery {state.Id}: its {disks.Count} disk(s) in {state.Folder} are served again on 127.0.0.1:{state.Port}; they read from the backup server once it connects them.");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or System.Net.Sockets.SocketException)
            {
                log($"Instant recovery state {file} could not be served again: {ex.Message}");
            }
        }
    }

    public async Task<HyperVResult> RunAsync(HyperVCommand command, CancellationToken cancellationToken)
    {
        var instant = command.Instant ?? throw new InvalidOperationException($"{command.Op} needs the instant recovery.");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return new HyperVResult
            {
                Instant = command.Op switch
                {
                    HyperVOps.InstantPresent => await PresentAsync(instant, cancellationToken).ConfigureAwait(false),
                    HyperVOps.InstantStatus => Status(Find(instant.Id)),
                    HyperVOps.InstantMove => await StartMoveAsync(instant, cancellationToken).ConfigureAwait(false),
                    HyperVOps.InstantSwitch => await SwitchAsync(
                        instant.Id, command.VmId ?? throw new InvalidOperationException("instant-switch needs the VM."), instant.Clustered == true, cancellationToken).ConfigureAwait(false),
                    HyperVOps.InstantRemove => await RemoveAsync(instant.Id, cancellationToken).ConfigureAwait(false),
                    _ => throw new InvalidOperationException($"Unknown instant recovery operation {command.Op}."),
                },
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    private Presented Find(string id) =>
        _presented.TryGetValue(id, out var presented) ? presented : throw new InvalidOperationException($"This host presents no instant recovery {id} (any more).");

    private async Task<HyperVInstant> PresentAsync(HyperVInstant request, CancellationToken cancellationToken)
    {
        var wanted = request.Disks ?? [];
        if (!_presented.TryGetValue(request.Id, out var presented))
        {
            var folder = request.Folder ?? throw new InvalidOperationException("instant-present needs the folder of the overlays.");
            if (!Path.IsPathFullyQualified(folder) || wanted.Count == 0 || wanted.Any(d => d.SizeBytes <= 0 || d.SizeBytes % (d.SectorSize ?? 512) != 0))
            {
                throw new InvalidOperationException($"instant-present needs a full folder path and disks of whole sectors ({folder}, {wanted.Count} disk(s)).");
            }

            Directory.CreateDirectory(folder);
            var prefix = "BDFUIR" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4));
            var state = new State(request.Id, folder, $"iqn.2026-12.local.backdafuckup:instant-{prefix.ToLowerInvariant()}", prefix, 0,
                [.. wanted.Select((d, i) => new StateDisk(d.Key, d.SizeBytes, $"disk{i}", d.SectorSize ?? 512))]);
            var disks = new List<InstantDisk>();
            try
            {
                foreach (var disk in state.Disks)
                {
                    disks.Add(InstantDisk.Open(folder, disk.File, disk.SizeBytes, disk.SectorSize));
                }

                var port = 0;
                var target = new InstantTarget(state.TargetName, disks, prefix, 0, (e, n) => host.AuthorizeInstant(e, n, port), log);
                port = target.Port;
                state = state with { Port = port };
                Directory.CreateDirectory(stateFolder);
                await File.WriteAllTextAsync(StatePath(request.Id), JsonSerializer.Serialize(state, Json), cancellationToken).ConfigureAwait(false);
                presented = new Presented(state, disks, target);
                _presented[request.Id] = presented;
                log($"Instant recovery {request.Id}: {disks.Count} disk(s) with overlays in {folder}, iSCSI target {state.TargetName} on 127.0.0.1:{target.Port}.");
            }
            catch
            {
                foreach (var disk in disks)
                {
                    disk.Delete();
                }

                throw;
            }
        }

        // Sources: each disk reads the restore point the server serves on its tunnel.
        foreach (var source in wanted.Where(d => d.StreamId is not null))
        {
            var index = Index(presented, source.Key);
            var stream = await tunnel(source.StreamId!.Value, source.Token ?? string.Empty, cancellationToken).ConfigureAwait(false);
            NbdClient client;
            try
            {
                client = await NbdClient.ConnectAsync(stream, new NbdConnectOptions
                {
                    Host = "backup server", ExportName = source.Key, TlsMode = NbdTlsMode.Disabled, MaxInFlight = 8, ConnectTimeout = TimeSpan.FromSeconds(30),
                }, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            var old = presented.Bases[index];
            var next = new NbdInstantBase(client, stream);
            presented.Disks[index].SetBase(next);
            presented.Bases[index] = next;
            if (old is not null)
            {
                await old.DisposeAsync().ConfigureAwait(false);
            }
        }

        // The host's initiator logs in (again, after a reboot of the host) and the disks arrive offline.
        var serials = presented.Disks.Select((_, i) => InstantTarget.Serial(presented.State.SerialPrefix, i)).ToList();
        var numbers = await host.AttachInstantAsync(presented.Target.Port, presented.State.TargetName, serials, cancellationToken).ConfigureAwait(false);
        for (var i = 0; i < numbers.Count; i++)
        {
            presented.Numbers[i] = numbers[i];
        }

        return Status(presented);
    }

    /// <summary>The VM's folder on the target: the folder above "Virtual Hard Disks" (as the server makes it), else the files' folder.</summary>
    internal static string ConfigurationFolder(string vhdx)
    {
        var cut = vhdx.LastIndexOfAny(['\\', '/']);
        var folder = cut > 0 ? vhdx[..cut] : vhdx;
        var up = folder.LastIndexOfAny(['\\', '/']);
        return up > 0 && string.Equals(folder[(up + 1)..], "Virtual Hard Disks", StringComparison.OrdinalIgnoreCase) ? folder[..up] : folder;
    }

    private static int Index(Presented presented, string key)
    {
        for (var i = 0; i < presented.State.Disks.Count; i++)
        {
            if (string.Equals(presented.State.Disks[i].Key, key, StringComparison.Ordinal))
            {
                return i;
            }
        }

        throw new InvalidOperationException($"The instant recovery {presented.State.Id} has no disk {key}.");
    }

    private static HyperVInstant Status(Presented presented) => new(presented.State.Id)
    {
        Folder = presented.State.Folder,
        Move = presented.Move?.Phase,
        MoveError = presented.Move?.Error,
        Disks = [.. presented.State.Disks.Select((d, i) => new HyperVInstantDisk(d.Key, d.SizeBytes)
        {
            DiskNumber = presented.Numbers[i],
            Connected = presented.Disks[i].HasBase,
            FetchedBytes = presented.Disks[i].FetchedBytes,
            OverlayBytes = presented.Disks[i].OverlayBytes,
            Vhdx = presented.Move?.Paths[i],
            CopiedBytes = presented.Move is { } move ? Interlocked.Read(ref move.Copied[i]) : null,
        })],
    };

    /// <summary>
    /// Starts the copy into the VHDX files the server named (<see cref="HyperVInstantDisk.Vhdx"/>), of the areas it says hold
    /// data in the restore point (<see cref="HyperVInstantDisk.Allocated"/>) plus what the VM wrote. A copy that runs or is done
    /// is left alone; a failed one starts again.
    /// </summary>
    private async Task<HyperVInstant> StartMoveAsync(HyperVInstant request, CancellationToken cancellationToken)
    {
        var presented = Find(request.Id);
        if (presented.Move is { Phase: not "failed" })
        {
            return Status(presented);
        }

        if (presented.Move is { } failed)
        {
            DropMove(failed);
        }

        var wanted = request.Disks ?? [];
        var paths = new List<string>();
        var areas = new List<IReadOnlyList<HyperVRange>>();
        foreach (var disk in presented.State.Disks)
        {
            var ask = wanted.FirstOrDefault(d => d.Key == disk.Key) ?? throw new InvalidOperationException($"instant-move names no VHDX file for disk {disk.Key}.");
            var path = ask.Vhdx ?? throw new InvalidOperationException($"instant-move names no VHDX file for disk {disk.Key}.");
            if (!VhdxDevices.IsVirtualDisk(path) || !path.EndsWith(".vhdx", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"{path} is not a full path of a .vhdx file.");
            }

            paths.Add(path);
            areas.Add(ask.Allocated ?? [new HyperVRange(0, disk.SizeBytes)]);
        }

        // A file left by an earlier attempt of this move (the agent restarted meanwhile) goes; any other file is not ours.
        var ours = presented.State.MoveFiles ?? [];
        foreach (var path in paths.Where(File.Exists))
        {
            if (!ours.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"{path} exists already; the move of instant recovery {request.Id} does not overwrite it.");
            }

            File.Delete(path);
        }

        presented.State = presented.State with { MoveFiles = paths };
        await File.WriteAllTextAsync(StatePath(request.Id), JsonSerializer.Serialize(presented.State, Json), cancellationToken).ConfigureAwait(false);

        var writers = new List<VhdxWriter>();
        try
        {
            foreach (var (path, disk) in paths.Zip(presented.State.Disks))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                writers.Add(VhdxWriter.Create(FileVhdxTarget.Create(path), new VhdxCreateOptions(disk.SizeBytes, Guid.NewGuid())));
            }
        }
        catch
        {
            DropMove(new MoveState(paths, writers));
            throw;
        }

        var move = new MoveState(paths, writers);
        presented.Move = move;

        // What the VM writes from now on is copied again in the last pass.
        foreach (var disk in presented.Disks)
        {
            disk.Mark();
        }

        move.Copy = Task.Run(async () =>
        {
            try
            {
                for (var i = 0; i < presented.Disks.Count; i++)
                {
                    var overlay = presented.Disks[i].OverlayBlocks();
                    var ranges = Merge([.. areas[i], .. overlay.Select(b => new HyperVRange(b * InstantDisk.Block, InstantDisk.Block))], presented.State.Disks[i].SizeBytes);
                    await CopyAsync(presented.Disks[i], writers[i], ranges, n => Interlocked.Add(ref move.Copied[i], n), move.Stop.Token).ConfigureAwait(false);
                }

                move.Phase = "copied";
                log($"Instant recovery {request.Id}: its disks are copied into {string.Join(", ", paths)}; the switch can follow.");
            }
            catch (Exception ex)
            {
                move.Error = move.Stop.IsCancellationRequested ? "the move was cancelled" : ex.Message;
                move.Phase = "failed";
                log($"Instant recovery {request.Id}: copying its disks failed: {move.Error}");
            }
        });
        log($"Instant recovery {request.Id}: copying its disks into {string.Join(", ", paths)} while the VM runs.");
        return Status(presented);
    }

    private static List<HyperVRange> Merge(IEnumerable<HyperVRange> ranges, long size)
    {
        var merged = new List<HyperVRange>();
        foreach (var range in ranges.Where(r => r.Length > 0 && r.Offset < size).OrderBy(r => r.Offset))
        {
            var end = Math.Min(size, range.Offset + range.Length);
            if (merged.Count > 0 && range.Offset <= merged[^1].Offset + merged[^1].Length)
            {
                var last = merged[^1];
                merged[^1] = last with { Length = Math.Max(last.Offset + last.Length, end) - last.Offset };
            }
            else
            {
                merged.Add(new HyperVRange(range.Offset, end - range.Offset));
            }
        }

        return merged;
    }

    private static async Task CopyAsync(InstantDisk disk, VhdxWriter writer, IReadOnlyList<HyperVRange> ranges, Action<long> copied, CancellationToken cancellationToken)
    {
        var buffer = new byte[Piece];
        foreach (var range in ranges)
        {
            for (var offset = range.Offset; offset < range.Offset + range.Length; offset += Piece)
            {
                var length = (int)Math.Min(Piece, range.Offset + range.Length - offset);
                var piece = buffer.AsMemory(0, length);
                await disk.ReadAsync(offset, piece, cancellationToken).ConfigureAwait(false);
                await writer.WriteAsync(offset, piece, cancellationToken).ConfigureAwait(false);
                copied(length);
            }
        }
    }

    /// <summary>
    /// The end of a move: a clean shutdown of the VM (refused without the guest's shutdown service), the blocks it wrote
    /// since the copy began, the VHDX files completed, the host logged out of the target, the files in place of the
    /// pass-through disks, the VM started again if it ran; then the overlays go.
    /// </summary>
    private async Task<HyperVInstant> SwitchAsync(string id, string vmId, bool clustered, CancellationToken cancellationToken)
    {
        var presented = Find(id);
        if (presented.Move is not { Phase: "copied" } move)
        {
            throw new InvalidOperationException($"The disks of instant recovery {id} are not copied yet ({presented.Move?.Phase ?? "no move started"}).");
        }

        var vm = (await host.VmsAsync(vmId, cancellationToken).ConfigureAwait(false)).FirstOrDefault()
            ?? throw new InvalidOperationException($"The VM {vmId} of instant recovery {id} is not on this host.");
        var running = vm.State == "running";
        if (vm.State is "saved" or "paused")
        {
            throw new InvalidOperationException($"{vm.Name} is {vm.State}: start it, so that it can be shut down cleanly for the switch.");
        }

        if (vm.State != "off")
        {
            // A clean shutdown only: after a turn-off the copied disks may not boot (spike H4).
            await host.SetStateAsync(vmId, HyperVStates.Shutdown, cancellationToken).ConfigureAwait(false);
            vm = (await host.VmsAsync(vmId, cancellationToken).ConfigureAwait(false)).FirstOrDefault();
            if (vm is not { State: "off" })
            {
                throw new InvalidOperationException($"{vm?.Name ?? vmId} did not shut down cleanly ({vm?.State ?? "gone"}); the switch needs a clean shutdown through the guest's integration services.");
            }

            log($"Instant recovery {id}: {vm.Name} is shut down for the switch.");
        }

        IReadOnlyList<string> warnings;
        try
        {
            for (var i = 0; i < presented.Disks.Count; i++)
            {
                var size = presented.State.Disks[i].SizeBytes;
                var blocks = presented.Disks[i].TakeDirty();
                var ranges = Merge(blocks.Select(b => new HyperVRange(b * InstantDisk.Block, InstantDisk.Block)), size);
                await CopyAsync(presented.Disks[i], move.Writers[i], ranges, _ => { }, cancellationToken).ConfigureAwait(false);
                await move.Writers[i].CompleteAsync(cancellationToken).ConfigureAwait(false);
                await move.Writers[i].DisposeAsync().ConfigureAwait(false);
                log($"Instant recovery {id}: disk {presented.State.Disks[i].Key} complete in {move.Paths[i]} ({blocks.Count} block(s) written since the copy began).");
            }

            // The VM gets its files while it is off (the host's script puts the pass-through disks back if a step fails).
            var numbers = presented.Numbers.Select((n, i) => n ?? throw new InvalidOperationException($"The host's number of disk {presented.State.Disks[i].Key} is not known.")).ToList();
            warnings = await host.SwapToVhdxAsync(vmId, [.. numbers.Zip(move.Paths)], clustered, ConfigurationFolder(move.Paths[0]), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The copy is not usable any more (blocks taken, files completed): the move starts again; the VM runs on as it was.
            move.Error = ex.Message;
            move.Phase = "failed";
            log($"Instant recovery {id}: the switch of {vm.Name} failed ({ex.Message}); it keeps running from the instant disks, and a new move starts over.");
            if (running)
            {
                await host.SetStateAsync(vmId, HyperVStates.Start, CancellationToken.None).ConfigureAwait(false);
            }

            throw;
        }

        move.Phase = "switched";
        try
        {
            await host.DetachInstantAsync(presented.Target.Port, presented.State.TargetName, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            warnings = [.. warnings, $"Logging out of {presented.State.TargetName} failed ({ex.Message}); the session ends when the agent restarts."];
        }

        var result = Status(presented) with { Warnings = warnings };
        await EndAsync(presented, deleteMove: false).ConfigureAwait(false);
        if (running)
        {
            try
            {
                await host.SetStateAsync(vmId, HyperVStates.Start, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                result = result with { Warnings = [.. warnings, $"{vm.Name} runs from its VHDX files now, but did not start: {ex.Message}"] };
            }
        }

        log($"Instant recovery {id}: {vm.Name} runs from {string.Join(", ", move.Paths)} now; its overlays are deleted.");
        return result;
    }

    private async Task<HyperVInstant> RemoveAsync(string id, CancellationToken cancellationToken)
    {
        if (!_presented.TryGetValue(id, out var presented))
        {
            if (File.Exists(StatePath(id)))
            {
                File.Delete(StatePath(id));
            }

            return new HyperVInstant(id);
        }

        await host.DetachInstantAsync(presented.Target.Port, presented.State.TargetName, cancellationToken).ConfigureAwait(false);
        await EndAsync(presented, deleteMove: true).ConfigureAwait(false);
        log($"Instant recovery {id}: logged out of {presented.State.TargetName}, its overlays in {presented.State.Folder} are deleted.");
        return new HyperVInstant(id);
    }

    private async Task EndAsync(Presented presented, bool deleteMove)
    {
        _presented.TryRemove(presented.State.Id, out _);
        presented.Target.Dispose();
        if (presented.Move is { } move)
        {
            await move.Stop.CancelAsync().ConfigureAwait(false);
            if (move.Copy is { } copy)
            {
                await copy.ConfigureAwait(false);
            }

            if (deleteMove)
            {
                DropMove(move);
            }
        }

        foreach (var source in presented.Bases.OfType<IInstantBase>())
        {
            await source.DisposeAsync().ConfigureAwait(false);
        }

        foreach (var disk in presented.Disks)
        {
            disk.Delete();
        }

        File.Delete(StatePath(presented.State.Id));

        // The folder goes when nothing but empty folders is left (Hyper-V leaves the VM's configuration folder when the VM is
        // removed), and with it the instant recovery's folder above it once that is empty too.
        if (RemoveEmpty(presented.State.Folder) && Path.GetDirectoryName(presented.State.Folder) is { } parent
            && Path.GetFileName(parent).StartsWith("bdfu-ir-", StringComparison.OrdinalIgnoreCase))
        {
            RemoveEmpty(parent);
        }
    }

    /// <summary>Deletes <paramref name="folder"/> if it holds no file, however deep; true when it is gone.</summary>
    private bool RemoveEmpty(string folder)
    {
        try
        {
            if (!Directory.Exists(folder))
            {
                return true;
            }

            if (Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Any())
            {
                return false;
            }

            Directory.Delete(folder, recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log($"{folder} was not removed ({ex.Message}).");
            return false;
        }
    }

    /// <summary>A move that failed or was not finished: its writers closed and its files deleted (no VM uses them).</summary>
    private void DropMove(MoveState move)
    {
        move.Stop.Cancel();
        foreach (var writer in move.Writers)
        {
            try
            {
                writer.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch (IOException)
            {
                // Closed already.
            }
        }

        foreach (var path in move.Paths)
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException ex)
            {
                log($"{path}: the partial copy could not be deleted ({ex.Message}).");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var presented in _presented.Values)
        {
            presented.Target.Dispose();
            if (presented.Move is { } move)
            {
                await move.Stop.CancelAsync().ConfigureAwait(false);
            }

            foreach (var source in presented.Bases.OfType<IInstantBase>())
            {
                await source.DisposeAsync().ConfigureAwait(false);
            }

            foreach (var disk in presented.Disks)
            {
                disk.Dispose();
            }
        }

        _presented.Clear();
        _gate.Dispose();
    }
}
