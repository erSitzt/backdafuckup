using System.Net;
using System.Net.Sockets;
using Backdafuckup.Core.HyperV;
using Backdafuckup.Nbd;
using Backdafuckup.Proxy.HyperV;
using Backdafuckup.Testing.HyperV;
using Backdafuckup.Vhdx;

namespace Backdafuckup.Proxy.Tests;

/// <summary>
/// The instant recoveries of a Hyper-V host agent: the restore point's disks read over NBD on a tunnel, the overlay, the
/// loopback iSCSI target the host's initiator (the library's client in the fake host) logs in to, a restart of the
/// agent, and the move into VHDX files with the switch.
/// </summary>
public sealed class InstantRecoveriesTests : IAsyncDisposable
{
    private const long Size = 8L << 20;
    private readonly string _folder = Directory.CreateTempSubdirectory("instant-recoveries-").FullName;
    private readonly List<Task> _served = [];
    private readonly CancellationTokenSource _stop = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await Task.WhenAll(_served).WaitAsync(TimeSpan.FromSeconds(10)).ContinueWith(_ => { }, TaskScheduler.Default);
        _stop.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    private sealed class MemoryExport(byte[] data) : INbdExport
    {
        public long Size => data.LongLength;

        public bool ReadOnly => true;

        public int Reads;

        public ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Reads);
            data.AsMemory((int)offset, destination.Length).CopyTo(destination);
            return ValueTask.CompletedTask;
        }

        public ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken) => throw new NotSupportedException();

        public ValueTask FlushAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask WriteZeroesAsync(long offset, long length, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    /// <summary>The "server": each tunnel is a loopback TCP connection on which the export of its stream id is served.</summary>
    private Func<Guid, string, CancellationToken, Task<Stream>> Tunnels(Dictionary<Guid, INbdExport> exports) => async (stream, token, ct) =>
    {
        Assert.Equal("token-" + stream.ToString("N")[..6], token);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, ct);
        var accepted = await listener.AcceptTcpClientAsync(ct);
        listener.Stop();
        _served.Add(Task.Run(async () =>
        {
            await using var serverSide = accepted.GetStream();
            try
            {
                await NbdServer.ServeAsync(serverSide, exports[stream], new NbdServerOptions(), _stop.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or NbdException or ObjectDisposedException)
            {
                // The agent closed the tunnel.
            }
        }));
        return client.GetStream();
    };

    private static byte[] Content(int seed)
    {
        var content = new byte[Size];
        var random = new Random(seed);

        // Data in the first and the last MiB; the rest reads as zeros.
        random.NextBytes(content.AsSpan(0, 1 << 20));
        random.NextBytes(content.AsSpan((int)Size - (1 << 20)));
        return content;
    }

    private static HyperVCommand Present(string id, string folder, params (string Key, Guid Stream)[] disks) => new()
    {
        Op = HyperVOps.InstantPresent,
        Instant = new HyperVInstant(id)
        {
            Folder = folder,
            Disks = [.. disks.Select(d => new HyperVInstantDisk(d.Key, Size) { StreamId = d.Stream, Token = "token-" + d.Stream.ToString("N")[..6] })],
        },
    };

    [Fact]
    public async Task A_vm_runs_from_the_presented_disks_keeps_its_writes_across_a_restart_of_the_agent_and_is_switched_to_vhdx_files()
    {
        var host = new FakeHyperVHost("hv01", Path.Combine(_folder, "host"));
        var content = Content(7);
        var stream1 = Guid.NewGuid();
        var export = new MemoryExport(content);
        var exports = new Dictionary<Guid, INbdExport> { [stream1] = export };
        var log = new List<string>();
        var state = Path.Combine(_folder, "agent");
        var vmFolder = Path.Combine(_folder, "vms", "app01");
        InstantDisk.BaseWait = TimeSpan.FromSeconds(30);

        var instant = new InstantRecoveries(host, state, Tunnels(exports), log.Add);
        var presented = (await instant.RunAsync(Present("ir1", vmFolder, ("scsi0:0", stream1)), Ct)).Instant!;
        var disk = Assert.Single(presented.Disks!);
        Assert.True(disk.Connected);
        Assert.NotNull(disk.DiskNumber);
        Assert.Equal(1, instant.Count);

        // The VM gets the presented disk as its pass-through disk; the guest reads the restore point and writes.
        var (vmId, _) = await host.DefineVmAsync(Vm("app01 (instant)", vmFolder, disk.DiskNumber), Ct);
        await host.SetStateAsync(vmId, HyperVStates.Start, Ct);
        var guest = host.Vm(vmId).Disk("scsi0:0");
        Assert.Equal(content.AsSpan(0, 4096).ToArray(), guest.Read(0, 4096));
        var written = new byte[64 * 1024];
        new Random(1).NextBytes(written);
        guest.Write(2L << 20, written);
        Assert.Equal(written, guest.Read(2L << 20, written.Length));
        var status = (await instant.RunAsync(new HyperVCommand { Op = HyperVOps.InstantStatus, Instant = new HyperVInstant("ir1") }, Ct)).Instant!;
        Assert.Equal(64 * 1024, status.Disks![0].OverlayBytes);
        Assert.True(status.Disks[0].FetchedBytes > 0);

        // The agent restarts: the overlay is served again on the same port; the initiator logs in again; blocks it wrote are
        // there before the server connects the source again; the rest waits for the source.
        var port = Assert.Single(host.Presented.Values).Session.Port;
        await instant.DisposeAsync();
        instant = new InstantRecoveries(host, state, Tunnels(exports), log.Add);
        instant.Resume();
        Assert.Equal(1, instant.Count);
        Assert.Contains(log, l => l.Contains($"served again on 127.0.0.1:{port}", StringComparison.Ordinal));
        Assert.Equal(written, guest.Read(2L << 20, written.Length));
        Assert.True(Assert.Single(host.Presented.Values).Session.Logins >= 2);
        var stream2 = Guid.NewGuid();
        exports[stream2] = export;
        var again = (await instant.RunAsync(Present("ir1", vmFolder, ("scsi0:0", stream2)), Ct)).Instant!;
        Assert.Equal(disk.DiskNumber, again.Disks![0].DiskNumber);
        Assert.Equal(content.AsSpan((int)Size - 4096, 4096).ToArray(), guest.Read(Size - 4096, 4096));

        // The move: the allocated areas and the overlay are copied while the VM runs; it writes on meanwhile.
        var vhdx = Path.Combine(vmFolder, "app01-scsi0-0.vhdx");
        var moving = (await instant.RunAsync(new HyperVCommand
        {
            Op = HyperVOps.InstantMove,
            Instant = new HyperVInstant("ir1")
            {
                Disks = [new HyperVInstantDisk("scsi0:0", Size) { Vhdx = vhdx, Allocated = [new HyperVRange(0, 1 << 20), new HyperVRange(Size - (1 << 20), 1 << 20)] }],
            },
        }, Ct)).Instant!;
        Assert.Equal("copying", moving.Move);
        var late = new byte[4096];
        new Random(2).NextBytes(late);
        guest.Write(5L << 20, late);
        await WaitAsync(instant, "ir1", "copied");

        // Another instant recovery's move does not overwrite a file there already that it did not begin.
        await using (var other = new InstantRecoveries(host, Path.Combine(_folder, "other"), Tunnels(exports), log.Add))
        {
            var stream3 = Guid.NewGuid();
            exports[stream3] = export;
            await other.RunAsync(Present("ir2", Path.Combine(_folder, "vms", "other"), ("scsi0:0", stream3)), Ct);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => other.RunAsync(new HyperVCommand
            {
                Op = HyperVOps.InstantMove,
                Instant = new HyperVInstant("ir2") { Disks = [new HyperVInstantDisk("scsi0:0", Size) { Vhdx = vhdx }] },
            }, Ct));
            Assert.Contains("exists already", refused.Message, StringComparison.Ordinal);
            await other.RunAsync(new HyperVCommand { Op = HyperVOps.InstantRemove, Instant = new HyperVInstant("ir2") }, Ct);
        }

        var after = new byte[4096];
        new Random(3).NextBytes(after);
        guest.Write(6L << 20, after);
        var switched = (await instant.RunAsync(new HyperVCommand { Op = HyperVOps.InstantSwitch, VmId = vmId, Instant = new HyperVInstant("ir1") }, Ct)).Instant!;
        Assert.Equal("switched", switched.Move);
        Assert.Equal(0, instant.Count);

        // The VM runs from the VHDX file: the restore point plus everything the guest wrote, before and during the move.
        var vm = host.Vm(vmId);
        Assert.Equal("running", vm.State);
        Assert.Null(guest.PassThrough);
        Assert.Equal(vhdx, guest.Path);
        Assert.Equal(content.AsSpan(0, 1 << 20).ToArray(), guest.Read(0, 1 << 20));
        Assert.Equal(written, guest.Read(2L << 20, written.Length));
        Assert.Equal(late, guest.Read(5L << 20, late.Length));
        Assert.Equal(after, guest.Read(6L << 20, after.Length));
        Assert.Equal(content.AsSpan((int)Size - 4096, 4096).ToArray(), guest.Read(Size - 4096, 4096));
        Assert.Empty(host.Presented);
        Assert.False(File.Exists(Path.Combine(vmFolder, "disk0.overlay")));
        Assert.Empty(Directory.GetFiles(state, "instant-*.json"));
        Assert.Contains(host.Calls, c => c.StartsWith("shutdown ", StringComparison.Ordinal));
        await instant.DisposeAsync();
    }

    [Fact]
    public async Task A_failed_switch_starts_the_vm_again_from_its_instant_disks_and_a_removal_deletes_the_overlays()
    {
        var host = new FakeHyperVHost("hv01", Path.Combine(_folder, "host"));
        var content = Content(9);
        var stream = Guid.NewGuid();
        var exports = new Dictionary<Guid, INbdExport> { [stream] = new MemoryExport(content) };
        var state = Path.Combine(_folder, "agent");
        var vmFolder = Path.Combine(_folder, "vms", "db01");
        await using var instant = new InstantRecoveries(host, state, Tunnels(exports), _ => { });
        var disk = (await instant.RunAsync(Present("ir1", vmFolder, ("scsi0:0", stream)), Ct)).Instant!.Disks![0];
        var (vmId, _) = await host.DefineVmAsync(Vm("db01 (instant)", vmFolder, disk.DiskNumber), Ct);
        await host.SetStateAsync(vmId, HyperVStates.Start, Ct);

        // The switch before the copy is refused; then the swap fails: the VM runs again from its instant disk.
        var early = await Assert.ThrowsAsync<InvalidOperationException>(() => instant.RunAsync(new HyperVCommand { Op = HyperVOps.InstantSwitch, VmId = vmId, Instant = new HyperVInstant("ir1") }, Ct));
        Assert.Contains("not copied yet", early.Message, StringComparison.Ordinal);
        var vhdx = Path.Combine(vmFolder, "db01.vhdx");
        await instant.RunAsync(new HyperVCommand
        {
            Op = HyperVOps.InstantMove,
            Instant = new HyperVInstant("ir1") { Disks = [new HyperVInstantDisk("scsi0:0", Size) { Vhdx = vhdx }] },
        }, Ct);
        await WaitAsync(instant, "ir1", "copied");
        host.FailNext["instant-swap"] = new InvalidOperationException("Add-VMHardDiskDrive: the file is in use");
        var failed = await Assert.ThrowsAsync<InvalidOperationException>(() => instant.RunAsync(new HyperVCommand { Op = HyperVOps.InstantSwitch, VmId = vmId, Instant = new HyperVInstant("ir1") }, Ct));
        Assert.Contains("in use", failed.Message, StringComparison.Ordinal);
        Assert.Equal("running", host.Vm(vmId).State);
        Assert.NotNull(host.Vm(vmId).Disk("scsi0:0").PassThrough);
        var status = (await instant.RunAsync(new HyperVCommand { Op = HyperVOps.InstantStatus, Instant = new HyperVInstant("ir1") }, Ct)).Instant!;
        Assert.Equal("failed", status.Move);

        // A new move starts over (the files of the first one are its own), then the recovery is stopped instead.
        await instant.RunAsync(new HyperVCommand
        {
            Op = HyperVOps.InstantMove,
            Instant = new HyperVInstant("ir1") { Disks = [new HyperVInstantDisk("scsi0:0", Size) { Vhdx = vhdx }] },
        }, Ct);
        await WaitAsync(instant, "ir1", "copied");
        await host.SetStateAsync(vmId, HyperVStates.Remove, Ct);
        await instant.RunAsync(new HyperVCommand { Op = HyperVOps.InstantRemove, Instant = new HyperVInstant("ir1") }, Ct);
        Assert.Equal(0, instant.Count);
        Assert.Empty(host.Presented);
        Assert.False(File.Exists(vhdx));
        Assert.False(Directory.Exists(vmFolder));
        Assert.Empty(Directory.GetFiles(state, "instant-*.json"));

        // Removing it again (the answer was lost) is fine.
        await instant.RunAsync(new HyperVCommand { Op = HyperVOps.InstantRemove, Instant = new HyperVInstant("ir1") }, Ct);
    }

    private static HyperVVmDefinition Vm(string name, string folder, int? diskNumber) =>
        new(name, folder, 2, 2, 1L << 30, false, null, [new HyperVDiskDefinition("scsi0:0", "SCSI", 0, 0, string.Empty, diskNumber)], [], false, null);

    private static async Task WaitAsync(InstantRecoveries instant, string id, string phase)
    {
        for (var i = 0; i < 300; i++)
        {
            var status = (await instant.RunAsync(new HyperVCommand { Op = HyperVOps.InstantStatus, Instant = new HyperVInstant(id) }, Ct)).Instant!;
            if (status.Move == phase)
            {
                return;
            }

            Assert.NotEqual("failed", status.Move);
            await Task.Delay(100, Ct);
        }

        throw new TimeoutException($"The move of {id} did not reach {phase}.");
    }
}
