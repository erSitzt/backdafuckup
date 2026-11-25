using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Security.Cryptography;
using Backdafuckup.Core.Hypervisor;
using Backdafuckup.Core.Repository;
using Backdafuckup.Storage.Remote;
using Microsoft.Extensions.Time.Testing;

namespace Backdafuckup.Storage.Tests;

/// <summary>
/// The repository protocol when the connection breaks (spec 2026-11-24-1246): after the host committed but before its
/// answer arrived (the outcome is learned on the next connection), in the middle of a backup (the writer is dropped, its
/// restore point never appears), and while chunks are streamed (a new connection reads them again).
/// </summary>
public sealed class RemoteFaultTests : IAsyncDisposable
{
    private const int ChunkSize = 64 * 1024;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "bdfu-faults-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _serving = [];
    private readonly List<RepositoryCaller> _callers = [];
    private readonly RepositoryHost _host;
    private Guid _repositoryId;
    private Guid _uuid;

    public RemoteFaultTests() => _host = new RepositoryHost(_time);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        foreach (var caller in _callers)
        {
            await caller.DisposeAsync();
        }

        await _stop.CancelAsync();
        foreach (var serving in _serving)
        {
            try
            {
                await serving;
            }
            catch (Exception)
            {
                // Ended.
            }
        }

        await _host.DisposeAsync();
        _stop.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    /// <summary>A new connection to the host; <paramref name="hostSide"/> wraps the host's end of each lane (to break it).</summary>
    private async Task<RemoteRepository> ConnectAsync(Func<WebSocket, WebSocket>? hostSide = null)
    {
        var host = new List<RepositoryLane>();
        var caller = new List<RepositoryLane>();
        for (var i = 0; i < 2; i++)
        {
            var (a, b) = InMemoryWebSockets.Pair();
            host.Add(new RepositoryLane(hostSide?.Invoke(a) ?? a));
            caller.Add(new RepositoryLane(b));
        }

        _serving.Add(_host.ServeAsync(host, _stop.Token));
        var connected = new RepositoryCaller(caller, "proxy repo01");
        _callers.Add(connected);
        if (_repositoryId == Guid.Empty)
        {
            _repositoryId = Guid.NewGuid();
            _uuid = (await connected.CallAsync<OpenedRepository>(RepoOp.Create, new CreateArgs(_repositoryId, _root, ChunkSize, 3, 4L << 20), Ct)).RepositoryUuid;
        }

        var repository = new RemoteRepository(_repositoryId, _root, _uuid, () => connected, "proxy repo01");
        await repository.EnsureOpenAsync(Ct);
        return repository;
    }

    private static RestorePointManifest Manifest(IBackupRepository repo, Guid id, long capacity, ManifestIndexRef index) => new()
    {
        RestorePointId = id,
        RepositoryId = repo.Info.RepositoryId,
        CreatedUtc = DateTimeOffset.UtcNow,
        Kind = RestorePointKind.Full,
        Source = new ManifestSource(HypervisorKind.XenServer, "pool", "vm-1", "vm-1", null),
        Vm = new VmDescriptor { VmId = "vm-1", Name = "vm-1" },
        Chunking = new ManifestChunking(ChunkSize, "sha256", "zstd"),
        Disks = [new ManifestDisk { Key = "0", SourceDiskId = "disk", Name = "disk", CapacityBytes = capacity, Index = index, Stats = new DiskBackupStats() }],
    };

    private static async Task<ManifestIndexRef> WriteDiskAsync(IRepositoryWriter writer, byte[] disk)
    {
        var entries = new ChunkId[disk.Length / ChunkSize];
        for (var i = 0; i < entries.Length; i++)
        {
            entries[i] = ChunkId.Compute(disk.AsSpan(i * ChunkSize, ChunkSize));
            await writer.PutChunkAsync(entries[i], disk.AsMemory(i * ChunkSize, ChunkSize), Ct);
        }

        return await writer.WriteDiskIndexAsync("0", new ChunkIndex(ChunkSize, disk.Length, entries), Ct);
    }

    [Fact]
    public async Task A_commit_whose_answer_is_lost_is_known_on_the_next_connection()
    {
        // The host's end breaks the moment it would answer the commit: the restore point is committed, the caller never hears it.
        var breaking = await ConnectAsync(socket => new BreakingWebSocket(socket, frame => frame.Kind == FrameKind.Reply && frame.Op == (ushort)RepoOp.Commit));
        var id = Guid.CreateVersion7();
        var disk = RandomNumberGenerator.GetBytes(3 * ChunkSize);
        var writer = await breaking.BeginWriteAsync(id, "vm-1", null, Ct);
        var index = await WriteDiskAsync(writer, disk);
        var lost = await Assert.ThrowsAnyAsync<Exception>(() => writer.CommitAsync(Manifest(breaking, id, disk.Length, index), Ct));
        Assert.True(lost is IOException or WebSocketException or OperationCanceledException, lost.ToString());

        // On the next connection the outcome is plain (the server's reconciler asks exactly this), and the point reads back.
        var again = await ConnectAsync();
        Assert.True(await ((IRepositoryTransfer)again).ContainsRestorePointAsync(id, Ct));
        var verify = await again.VerifyAsync(id, VerifyDepth.Full, null, Ct);
        Assert.True(verify.Ok, string.Join("; ", verify.Problems));
    }

    [Fact]
    public async Task A_backup_whose_connection_breaks_leaves_no_restore_point_and_no_writer()
    {
        // The host's end breaks at the fourth chunk put: the writer goes with the connection, uncommitted.
        var puts = 0;
        var breaking = await ConnectAsync(socket => new BreakingWebSocket(socket, frame => frame.Kind == FrameKind.Reply && frame.Op == (ushort)RepoOp.PutEncoded && Interlocked.Increment(ref puts) == 4));
        var id = Guid.CreateVersion7();
        var writer = await breaking.BeginWriteAsync(id, "vm-1", null, Ct);
        var failed = await Assert.ThrowsAnyAsync<Exception>(() => WriteDiskAsync(writer, RandomNumberGenerator.GetBytes(8 * ChunkSize)));
        Assert.True(failed is IOException or WebSocketException or OperationCanceledException, failed.ToString());

        var again = await ConnectAsync();
        for (var i = 0; i < 50 && ((IRepositoryTransfer)again).Activity.Writers > 0; i++)
        {
            await Task.Delay(100, Ct);
        }

        Assert.Equal(0, ((IRepositoryTransfer)again).Activity.Writers);
        Assert.False(await ((IRepositoryTransfer)again).ContainsRestorePointAsync(id, Ct));

        // Its chunks are unreferenced: garbage collection takes them once they are past its safety window.
        _time.Advance(TimeSpan.FromHours(1));
        await again.CollectGarbageAsync(null, Ct);
        var stats = await ((IRepositoryMaintenance)again).GetPackStatsAsync(Ct);
        Assert.Equal(0, stats?.IndexEntries);
    }

    [Fact]
    public async Task Chunks_streamed_when_the_connection_breaks_are_read_again_on_a_new_one()
    {
        var setup = await ConnectAsync();
        var id = Guid.CreateVersion7();
        var disk = RandomNumberGenerator.GetBytes(8 * ChunkSize);
        await using (var writer = await setup.BeginWriteAsync(id, "vm-1", null, Ct))
        {
            await writer.CommitAsync(Manifest(setup, id, disk.Length, await WriteDiskAsync(writer, disk)), Ct);
        }

        // The host's end breaks at the third chunk it streams.
        var items = 0;
        var breaking = await ConnectAsync(socket => new BreakingWebSocket(socket, frame => frame.Kind == FrameKind.Item && Interlocked.Increment(ref items) == 3));
        var ids = await ((IRepositoryTransfer)breaking).ListRestorePointChunksAsync(id, Ct);
        var locator = (IChunkLocator)breaking;
        var failed = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await foreach (var _ in locator.ReadStoredAsync(await locator.PlanReadAsync(ids, Ct), Ct))
            {
            }
        });
        Assert.True(failed is IOException or WebSocketException or OperationCanceledException, failed.ToString());

        var again = (IChunkLocator)await ConnectAsync();
        var read = 0;
        await foreach (var chunk in again.ReadStoredAsync(await again.PlanReadAsync(ids, Ct), Ct))
        {
            Assert.True(chunk.Record.Length > 0);
            read++;
        }

        Assert.Equal(ids.Count, read);
    }

    /// <summary>
    /// The host's end of a lane that breaks (aborts, as a lost network does) instead of sending the first frame
    /// <paramref name="breakBefore"/> picks.
    /// </summary>
    private sealed class BreakingWebSocket(WebSocket inner, Func<(FrameKind Kind, ushort Op), bool> breakBefore) : WebSocket
    {
        /// <summary>Ends a receive that waits (the in-memory pipe would wait forever; a dropped TCP connection does not).</summary>
        private readonly CancellationTokenSource _lost = new();
        private bool _midMessage;
        private bool _broken;

        public override WebSocketCloseStatus? CloseStatus => inner.CloseStatus;

        public override string? CloseStatusDescription => inner.CloseStatusDescription;

        public override WebSocketState State => _broken ? WebSocketState.Aborted : inner.State;

        public override string? SubProtocol => inner.SubProtocol;

        public override void Abort()
        {
            _broken = true;
            _lost.Cancel();
            inner.Abort();
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            inner.CloseAsync(closeStatus, statusDescription, cancellationToken);

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            inner.CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

        public override void Dispose() => inner.Dispose();

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            _broken ? throw new WebSocketException("The connection was lost.") : inner.ReceiveAsync(buffer, cancellationToken);

        public override async ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lost.Token);
            try
            {
                return _broken ? throw new WebSocketException("The connection was lost.") : await inner.ReceiveAsync(buffer, linked.Token);
            }
            catch (OperationCanceledException) when (_lost.IsCancellationRequested)
            {
                throw new WebSocketException("The connection was lost.");
            }
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
            SendAsync(buffer.AsMemory(), messageType, endOfMessage, cancellationToken).AsTask();

        public override ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            if (!_broken && !_midMessage && buffer.Length >= RepositoryLane.HeaderSize &&
                breakBefore(((FrameKind)buffer.Span[8], BinaryPrimitives.ReadUInt16LittleEndian(buffer.Span[9..]))))
            {
                Abort();
            }

            if (_broken)
            {
                throw new WebSocketException("The connection was lost.");
            }

            _midMessage = !endOfMessage;
            return inner.SendAsync(buffer, messageType, endOfMessage, cancellationToken);
        }
    }
}
