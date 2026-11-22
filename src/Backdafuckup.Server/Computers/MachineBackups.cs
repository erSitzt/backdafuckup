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

    // ------------------------------------------------------------------------------------------------- the server side

    /// <summary>Waits for the agent's shadow copies, failing when the agent goes silent for <see cref="MachineBackups.SilenceLimit"/>.</summary>
    public Task<MachineSnapshotReport> SnapshotAsync(CancellationToken cancellationToken) => WhileAliveAsync(_snapshot.Task, "taking the shadow copies", cancellationToken);

    /// <summary>
    /// Hands the disk to the agent and feeds what it sends into <paramref name="sink"/>; returns the agent's counts when the
    /// disk is read.
    /// </summary>
    public Task<MachineDiskEnd> ReadDiskAsync(string key, IPrehashedDiskSink sink, CancellationToken cancellationToken)
    {
        var slot = new DiskSlot(sink);
        if (!_disks.TryAdd(key, slot))
        {
            throw new InvalidOperationException($"Disk {key} is read already.");
        }

        _work.Writer.TryWrite(key);
        return WhileAliveAsync(slot.Ended.Task, $"reading disk {key}", cancellationToken);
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

        if (_allHandedOut && _disks.Values.All(d => d.Ended.Task.IsCompleted))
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
            : _allHandedOut && _disks.Values.All(d => d.Ended.Task.IsCompleted) ? new MachineNext { Action = MachineProtocol.NextActions.Done }
            : new MachineNext { Action = MachineProtocol.NextActions.Wait };
    }

    private MachineNext DiskWork(string key) => new()
    {
        Action = MachineProtocol.NextActions.Disk,
        Disk = key,
        ChunkSize = _disks.TryGetValue(key, out var slot) ? slot.Sink.ChunkSize : 0,
    };

    public IPrehashedDiskSink? Sink(string key) => _disks.TryGetValue(key, out var slot) && !slot.Ended.Task.IsCompleted ? slot.Sink : null;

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

        _over.Cancel();
        _reservation.Dispose();
    }

    public void Dispose()
    {
        _over.Dispose();
    }

    private sealed class DiskSlot(IPrehashedDiskSink sink)
    {
        public IPrehashedDiskSink Sink { get; } = sink;

        public TaskCompletionSource<MachineDiskEnd> Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

/// <summary>A disk of a computer, read by its agent: the pipeline's hash-first source.</summary>
public sealed class AgentHashedDiskSource(MachineOperation operation, string key, long capacity) : IPrehashedDiskSource
{
    public long Capacity => capacity;

    public string TransportName => MachineProtocol.Transport;

    public async Task RunAsync(IPrehashedDiskSink sink, CancellationToken cancellationToken) =>
        await operation.ReadDiskAsync(key, sink, cancellationToken).ConfigureAwait(false);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Converts between the protocol's chunk ids (32 bytes) and the repository's.</summary>
internal static class MachineChunks
{
    public static ChunkOffer ToOffer(MachineOffer offer) =>
        new(offer.Chunk, offer.Id is null ? ChunkId.Zero : ChunkId.FromBytes(offer.Id), offer.Id is null ? offer.Count : 1, offer.ReadBytes);
}
