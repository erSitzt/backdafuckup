using System.Collections.Concurrent;
using System.Threading.Channels;
using Backdafuckup.Agent.Protocol;
using Backdafuckup.Core.DataMover;
using Backdafuckup.Core.Repository;
using Backdafuckup.Server.Agents;

namespace Backdafuckup.Server.Computers;

/// <summary>
/// The running computer backups: each joins the agent's requests (<see cref="MachineProtocol.Path"/>) with the backup run
/// on the server. The run asks for the shadow copies, hands out the disks one by one as its pipeline opens them, and ends
/// the operation; the agent drives the rest with its own requests.
/// </summary>
public sealed class MachineBackups(AgentRegistry registry, TimeProvider time)
{
    /// <summary>An agent silent for this long (no request at all) has gone: the operation fails.</summary>
    public static readonly TimeSpan SilenceLimit = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<Guid, MachineOperation> _operations = new();

    /// <summary>Sends the command to the agent and waits until it accepted it.</summary>
    public async Task<MachineOperation> StartAsync(Guid agentId, MachineBackupRequest request, TimeSpan acceptTimeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var operation = new MachineOperation(agentId, request, registry.Reserve(agentId), time);
        _operations[request.OperationId] = operation;
        try
        {
            var accepted = await registry.SendAsync(
                agentId,
                new AgentCommand { Id = Guid.NewGuid(), Kind = AgentCommandKinds.MachineBackup, OperationId = request.OperationId },
                acceptTimeout,
                cancellationToken).ConfigureAwait(false);
            if (!accepted.Success)
            {
                throw new InvalidOperationException(accepted.Error ?? "The agent did not accept the computer backup.");
            }

            operation.RunId = registry.RunOf(agentId);
            return operation;
        }
        catch
        {
            End(operation, "the agent did not accept the computer backup");
            throw;
        }
    }

    /// <summary>The operation if it runs and belongs to the agent; every lookup counts as a sign of life.</summary>
    public MachineOperation? Find(Guid operationId, Guid agentId)
    {
        if (_operations.TryGetValue(operationId, out var operation) && operation.AgentId == agentId && !operation.IsOver)
        {
            operation.Touch();
            return operation;
        }

        return null;
    }

    /// <summary>A machine backup of the agent runs: no self-update meanwhile.</summary>
    public bool Running(Guid agentId) => _operations.Values.Any(o => o.AgentId == agentId && !o.IsOver);

    /// <summary>Ends the operation (done, failed, stopped); the agent's further requests get 410.</summary>
    public void End(MachineOperation operation, string? failure = null)
    {
        ArgumentNullException.ThrowIfNull(operation);
        operation.Close(failure);
        _operations.TryRemove(operation.Request.OperationId, out _);
    }
}

/// <summary>One computer backup between server and agent.</summary>
public sealed class MachineOperation : IDisposable
{
    private readonly IDisposable _reservation;
    private readonly TimeProvider _time;
    private readonly Channel<string> _work = Channel.CreateUnbounded<string>();
    private readonly ConcurrentDictionary<string, DiskSlot> _disks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TreeSlot> _trees = new(StringComparer.Ordinal);
    private const string TreeWork = "tree:";
    private readonly TaskCompletionSource<MachineSnapshotReport> _snapshot = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<MachineFinish> _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _over = new();
    private long _lastSeenTicks;
    private volatile bool _allHandedOut;
    private string? _failure;

    internal MachineOperation(Guid agentId, MachineBackupRequest request, IDisposable reservation, TimeProvider time)
    {
        AgentId = agentId;
        Request = request;
        _reservation = reservation;
        _time = time;
        Touch();
    }

    public Guid AgentId { get; }

    public MachineBackupRequest Request { get; }

    /// <summary>The agent's process when it accepted the command: another one means it restarted meanwhile.</summary>
    public Guid RunId { get; internal set; }

    public bool IsOver => _over.IsCancellationRequested;

    public DateTimeOffset LastSeen => new(Interlocked.Read(ref _lastSeenTicks), TimeSpan.Zero);

    internal void Touch() => Interlocked.Exchange(ref _lastSeenTicks, _time.GetUtcNow().UtcTicks);

    /// <summary>The agent's address as its last request came in, and this server's address it came in on (for the data path).</summary>
    public (string? Agent, string? Server) Addresses { get; private set; }

    internal void Connected(System.Net.IPAddress? agent, System.Net.IPAddress? server)
    {
        static string? Plain(System.Net.IPAddress? address) => address is null ? null : address.IsIPv4MappedToIPv6 ? address.MapToIPv4().ToString() : address.ToString();
        if (Plain(server) is { } here)
        {
            Addresses = (Plain(agent), here);
        }
    }

    // ------------------------------------------------------------------------------------------------- the server side

    /// <summary>Waits for the agent's shadow copies, failing when the agent goes silent for <see cref="MachineBackups.SilenceLimit"/>.</summary>
    public Task<MachineSnapshotReport> SnapshotAsync(CancellationToken cancellationToken) => WhileAliveAsync(_snapshot.Task, "taking the shadow copies", cancellationToken);

    /// <summary>
    /// Where the agent may send a disk's chunks directly: the data port of the proxy that holds the restore point, and a
    /// token for it (spec 2026-12-03-1937). Null, or a null answer: through the server. Set by the provider; never throws.
    /// </summary>
    public Func<IRepositoryWriter, CancellationToken, Task<MachineDirectGrant?>>? DirectFor { get; set; }

    /// <summary>How the agent sends a disk's chunks, as it reported it (<see cref="MachineDirectReport"/>), with the proxy it was granted.</summary>
    public Action<string, MachineDirectReport, MachineDirectGrant>? DirectReported { get; set; }

    /// <summary>Files of a volume the agent left out because their content is only online (spec 2026-12-08-1222), by tree key.</summary>
    public Action<string, MachineTreeLeftOut>? TreeLeftOut { get; set; }

    /// <summary>
    /// Hands the disk to the agent and feeds what it sends into <paramref name="sink"/>; returns the agent's counts when the
    /// disk is read.
    /// </summary>
    /// <param name="directChanged">Told the proxy and address the agent sends the chunks to, and null when it sends them through the server again.</param>
    public async Task<MachineDiskEnd> ReadDiskAsync(string key, IPrehashedDiskSink sink, Action<SourceDirectPath?>? directChanged, CancellationToken cancellationToken)
    {
        var slot = new DiskSlot(sink) { DirectChanged = directChanged };
        if (!_disks.TryAdd(key, slot))
        {
            throw new InvalidOperationException($"Disk {key} is read already.");
        }

        if (DirectFor is { } direct)
        {
            slot.Direct = await direct(sink.Writer, cancellationToken).ConfigureAwait(false);
        }

        _work.Writer.TryWrite(key);
        return await WhileAliveAsync(slot.Ended.Task, $"reading disk {key}", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The agent says how it sends a disk's chunks, or a tree's (<paramref name="tree"/>), directly to the proxy or no longer.
    /// <see cref="DirectReported"/> gets a tree's key as <c>tree:&lt;key&gt;</c>.
    /// </summary>
    public void ReportDirect(string key, MachineDirectReport report, bool tree = false)
    {
        ArgumentNullException.ThrowIfNull(report);
        var (grant, changed) = tree
            ? _trees.TryGetValue(key, out var folders) ? (folders.Direct, folders.DirectChanged) : (null, null)
            : _disks.TryGetValue(key, out var disk) ? (disk.Direct, disk.DirectChanged) : (null, null);
        if (grant is null)
        {
            return;
        }

        DirectReported?.Invoke(tree ? TreeWork + key : key, report, grant);
        changed?.Invoke(report is { Endpoint: { Length: > 0 } endpoint, Failure: null }
            ? new SourceDirectPath(grant.ProxyId, grant.Direct.ProxyName, endpoint)
            : null);
    }

    /// <summary>
    /// A folder backup: hands the volume's folders to the agent and gives the tree stream it PUTs to <paramref name="consume"/>;
    /// the agent fetches <paramref name="previous"/> first. Ends when the stream is consumed. With <paramref name="chunks"/>
    /// the agent cuts and offers the content itself there (and may send it straight to the proxy that holds the repository).
    /// </summary>
    public async Task ReadTreeAsync(
        string key, IPreviousFileTree? previous, IPrehashedChunkSink? chunks, Action<SourceDirectPath?>? directChanged, Func<Stream, CancellationToken, Task> consume,
        CancellationToken cancellationToken, bool stamps = false)
    {
        var slot = new TreeSlot(previous, consume) { Chunks = chunks, DirectChanged = directChanged, Stamps = stamps };
        if (!_trees.TryAdd(key, slot))
        {
            throw new InvalidOperationException($"The folders of volume {key} are read already.");
        }

        if (chunks is not null && DirectFor is { } direct)
        {
            slot.Direct = await direct(chunks.Writer, cancellationToken).ConfigureAwait(false);
        }

        _work.Writer.TryWrite(TreeWork + key);
        await WhileAliveAsync(slot.Ended.Task, $"reading the folders of volume {key}", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>All disks are handed out (the agent's next poll answers "done" once they are read).</summary>
    public void NoMoreDisks() => _allHandedOut = true;

    /// <summary>Waits for the agent to release the shadow copies and report the VSS result.</summary>
    public Task<MachineFinish> FinishAsync(CancellationToken cancellationToken) => WhileAliveAsync(_finish.Task, "completing the VSS backup", cancellationToken);

    private async Task<T> WhileAliveAsync<T>(Task<T> task, string what, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _over.Token);
        while (true)
        {
            var silence = _time.GetUtcNow() - LastSeen;
            var wait = MachineBackups.SilenceLimit - silence;
            if (wait <= TimeSpan.Zero)
            {
                throw new TimeoutException($"The agent sent nothing for {(int)MachineBackups.SilenceLimit.TotalMinutes} minutes while {what}.");
            }

            try
            {
                return await task.WaitAsync(wait < TimeSpan.FromSeconds(30) ? wait : TimeSpan.FromSeconds(30), _time, linked.Token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Check the silence again.
            }
            catch (OperationCanceledException) when (_over.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new InvalidOperationException($"The computer backup ended while {what}: {_failure ?? "stopped"}.");
            }
        }
    }

    // -------------------------------------------------------------------------------------------------- the agent side

    public void ReportSnapshot(MachineSnapshotReport report) => _snapshot.TrySetResult(report);

    /// <summary>The next piece of work for the agent's long poll.</summary>
    public async Task<MachineNext> NextAsync(TimeSpan hold, CancellationToken cancellationToken)
    {
        if (IsOver)
        {
            return new MachineNext { Action = MachineProtocol.NextActions.Stop, Reason = _failure };
        }

        if (_work.Reader.TryRead(out var key))
        {
            return DiskWork(key);
        }

        if (AllDone)
        {
            return new MachineNext { Action = MachineProtocol.NextActions.Done };
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _over.Token);
        linked.CancelAfter(hold);
        try
        {
            if (await _work.Reader.WaitToReadAsync(linked.Token).ConfigureAwait(false) && _work.Reader.TryRead(out key))
            {
                return DiskWork(key);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Held long enough, or the operation ended.
        }

        return IsOver ? new MachineNext { Action = MachineProtocol.NextActions.Stop, Reason = _failure }
            : AllDone ? new MachineNext { Action = MachineProtocol.NextActions.Done }
            : new MachineNext { Action = MachineProtocol.NextActions.Wait };
    }

    private bool AllDone => _allHandedOut && _disks.Values.All(d => d.Ended.Task.IsCompleted) && _trees.Values.All(t => t.Ended.Task.IsCompleted);

    private MachineNext DiskWork(string key) => key.StartsWith(TreeWork, StringComparison.Ordinal)
        ? new MachineNext
        {
            Action = MachineProtocol.NextActions.Tree,
            Tree = key[TreeWork.Length..],
            ChunkSize = _trees.TryGetValue(key[TreeWork.Length..], out var tree) ? tree.Chunks?.ChunkSize ?? 0 : 0,
            Direct = tree?.Direct?.Direct,
            Stamps = tree?.Stamps ?? false,
        }
        : new MachineNext
        {
            Action = MachineProtocol.NextActions.Disk,
            Disk = key,
            ChunkSize = _disks.TryGetValue(key, out var slot) ? slot.Sink.ChunkSize : 0,
            Direct = slot?.Direct?.Direct,
        };

    /// <summary>The previous run's tree of the volume for the agent; null: none (a full read). <paramref name="stamped"/>: serve it as <c>BDFUPRV2</c>.</summary>
    public IPreviousFileTree? PreviousTree(string key, out bool known, out bool stamped)
    {
        known = _trees.TryGetValue(key, out var slot) && !slot.Ended.Task.IsCompleted;
        stamped = known && slot!.Stamps;
        return known ? slot!.Previous : null;
    }

    /// <summary>The agent's tree stream: consumed by the pipeline; every read counts as a sign of life.</summary>
    public async Task<bool> ReceiveTreeAsync(string key, Stream body, CancellationToken cancellationToken)
    {
        if (!_trees.TryGetValue(key, out var slot) || slot.Ended.Task.IsCompleted || Interlocked.Exchange(ref slot.Taken, 1) == 1)
        {
            return false;
        }

        try
        {
            await slot.Consume(new AliveStream(body, this), cancellationToken).ConfigureAwait(false);
            slot.Ended.TrySetResult(true);
        }
        catch (Exception ex)
        {
            slot.Ended.TrySetException(ex);
            throw;
        }

        return true;
    }

    /// <summary>The agent could not read the volume's folders.</summary>
    public void FailTree(string key, Exception error)
    {
        if (_trees.TryGetValue(key, out var slot))
        {
            slot.Ended.TrySetException(error);
        }
    }

    public IPrehashedDiskSink? Sink(string key) => _disks.TryGetValue(key, out var slot) && !slot.Ended.Task.IsCompleted ? slot.Sink : null;

    /// <summary>Where the agent offers a tree's chunks; null: the tree is over, or its content comes as pieces.</summary>
    public IPrehashedChunkSink? TreeSink(string key) => _trees.TryGetValue(key, out var slot) && !slot.Ended.Task.IsCompleted ? slot.Chunks : null;

    /// <summary>The agent read the disk; a sink that refused something has failed it already.</summary>
    public bool EndDisk(string key, MachineDiskEnd end)
    {
        if (!_disks.TryGetValue(key, out var slot))
        {
            return false;
        }

        slot.Sink.ReportSource(TimeSpan.FromSeconds(end.ReadSeconds), TimeSpan.FromSeconds(end.HashSeconds + end.CompressSeconds));
        return slot.Ended.TrySetResult(end);
    }

    /// <summary>The disk cannot be read (the agent reported an error, or what it sent was refused).</summary>
    public void FailDisk(string key, Exception error)
    {
        if (_disks.TryGetValue(key, out var slot))
        {
            slot.Ended.TrySetException(error);
        }
    }

    public void ReportFinish(MachineFinish finish) => _finish.TrySetResult(finish);

    internal void Close(string? failure)
    {
        _failure ??= failure;
        var error = new InvalidOperationException($"The computer backup ended: {failure ?? "done"}.");
        _snapshot.TrySetException(error);
        _finish.TrySetException(error);
        foreach (var slot in _disks.Values)
        {
            slot.Ended.TrySetException(error);
        }

        foreach (var slot in _trees.Values)
        {
            slot.Ended.TrySetException(error);
        }

        _over.Cancel();
        _reservation.Dispose();
    }

    public void Dispose()
    {
        _over.Dispose();
    }

    private sealed class TreeSlot(IPreviousFileTree? previous, Func<Stream, CancellationToken, Task> consume)
    {
        public int Taken;

        public IPreviousFileTree? Previous { get; } = previous;

        public Func<Stream, CancellationToken, Task> Consume { get; } = consume;

        /// <summary>Where the agent offers the content's chunks; null: it sends the content as pieces.</summary>
        public IPrehashedChunkSink? Chunks { get; init; }

        /// <summary>The agent stamps files: it gets the previous tree as <c>BDFUPRV2</c>.</summary>
        public bool Stamps { get; init; }

        /// <summary>The proxy the agent may send the chunks to; null: the server.</summary>
        public MachineDirectGrant? Direct { get; set; }

        public Action<SourceDirectPath?>? DirectChanged { get; init; }

        public TaskCompletionSource<bool> Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>A request body that marks the operation alive while it is read (a tree can take hours).</summary>
    private sealed class AliveStream(Stream inner, MachineOperation operation) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            operation.Touch();
            return inner.Read(buffer, offset, count);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            operation.Touch();
            return await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class DiskSlot(IPrehashedDiskSink sink)
    {
        public IPrehashedDiskSink Sink { get; } = sink;

        /// <summary>The proxy the agent may send this disk's chunks to; null: the server.</summary>
        public MachineDirectGrant? Direct { get; set; }

        public Action<SourceDirectPath?>? DirectChanged { get; init; }

        public TaskCompletionSource<MachineDiskEnd> Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

/// <summary>A disk of a computer, read by its agent: the pipeline's hash-first source.</summary>
public sealed class AgentHashedDiskSource(MachineOperation operation, string key, long capacity) : IPrehashedDiskSource, IDirectSendingSource
{
    public long Capacity => capacity;

    public string TransportName => MachineProtocol.Transport;

    public Action<SourceDirectPath?>? DirectChanged { get; set; }

    public async Task RunAsync(IPrehashedDiskSink sink, CancellationToken cancellationToken) =>
        await operation.ReadDiskAsync(key, sink, DirectChanged, cancellationToken).ConfigureAwait(false);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Converts between the protocol's chunk ids (32 bytes) and the repository's.</summary>
internal static class MachineChunks
{
    public static ChunkOffer ToOffer(MachineOffer offer) =>
        new(offer.Chunk, offer.Id is null ? ChunkId.Zero : ChunkId.FromBytes(offer.Id), offer.Id is null ? offer.Count : 1, offer.ReadBytes);
}
