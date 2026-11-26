using Backdafuckup.Core.Proxies;
using Backdafuckup.Core.Repository;
using Backdafuckup.Proxy;
using Backdafuckup.Storage.Remote;

namespace Backdafuckup.Server.Proxies;

/// <summary>
/// Proxy to proxy (spec 2026-11-24-1246, stage 5): a disk open on one proxy is backed up there into a repository another
/// proxy holds. The server asks the repository's proxy for a one-time token to the restore point being written, hands it
/// to the reading proxy with the data port's addresses and TLS key, and has the reading proxy back the disk up through
/// that port; the data passes neither the server nor its network.
/// </summary>
public sealed class ProxyMovers(ProxyAgents agents)
{
    /// <summary>Why the disk read on <paramref name="reader"/> cannot be written into <paramref name="holder"/>'s repository from there; null: it can.</summary>
    public string? Refusal(Guid reader, Guid holder)
    {
        var connected = agents.Connected();
        if (connected.FirstOrDefault(p => p.Id == reader) is not { } reading)
        {
            return "the reading proxy is not connected";
        }

        if (!reading.Capabilities.Contains(ProxyCapabilities.ProxyToProxy, StringComparer.Ordinal))
        {
            return $"the agent of proxy {reading.Name} cannot send disks to another proxy yet";
        }

        return agents.DataPort(holder, out var why) is null ? $"the repository's proxy cannot be reached directly: {why}" : null;
    }

    /// <summary>
    /// Connects the reading proxy to the repository's proxy for the restore point <paramref name="writer"/> writes (and its
    /// base, whose indexes it reads); <see cref="DirectSourceUnavailableException"/> when the reading proxy cannot reach the
    /// data port or its token is refused.
    /// </summary>
    public async Task<ProxyMoverLease> AttachAsync(Guid reader, IProxyHostedWriter writer, Guid repositoryId, Guid restorePointId, Guid? baseRestorePointId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        var port = agents.DataPort(writer.HostProxyId, out var why) ?? throw new DirectSourceUnavailableException($"{writer.HostName} cannot be reached directly: {why}");
        var grant = await writer.GrantAsync(baseRestorePointId, cancellationToken).ConfigureAwait(false);
        var caller = await agents.MoverConnectionAsync(reader, cancellationToken).ConfigureAwait(false);
        var handle = (await caller.CallAsync<HandleAnswer>(
            RepoOp.AttachWriter,
            new AttachArgs(repositoryId, restorePointId, port.Endpoints, port.Pin, grant.Token, grant.WriterHandle, writer.HostName, writer.HostProxyId),
            cancellationToken).ConfigureAwait(false)).Handle;
        return new ProxyMoverLease(caller, handle, repositoryId);
    }
}

/// <summary>A reading proxy connected to a repository's proxy for one restore point: its disks are backed up through it.</summary>
public sealed class ProxyMoverLease(RepositoryCaller caller, long handle, Guid repositoryId) : IAsyncDisposable
{
    private int _released;

    /// <summary>Runs the disk backup on the reading proxy; returns its answer (JSON, as a direct backup's).</summary>
    public async Task<ReadOnlyMemory<byte>> BackupDiskAsync(DirectDiskRequest request, ReadOnlyMemory<byte> changes, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        using var reply = await caller.CallAsync(RepoOp.BackupDisk, new BackupDiskArgs(handle, repositoryId, request), changes, cancellationToken, progress).ConfigureAwait(false);
        return reply.Data.ToArray();
    }

    /// <summary>Chunk ids per push request (32 bytes each).</summary>
    private const int PushBatch = 65_536;

    /// <summary>How long a stopped push may take to end on the proxy.</summary>
    private static readonly TimeSpan PushStopGrace = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Has the proxy push chunks of repository <paramref name="sourceRepositoryId"/> it holds into the attached import (a
    /// copy, spec 2026-11-26-1108): read there, written into the other proxy's repository through its data port. Returns
    /// the stored bytes sent; cancelled, it waits for the proxy to stop.
    /// </summary>
    public async Task<long> PushAsync(
        Guid sourceRepositoryId, IReadOnlyList<ChunkId> ids, int? maxMBps, string what, string sourceName, Action<long>? copied, Action<long>? planned, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        long bytes = 0;
        long plannedSoFar = 0;
        for (var start = 0; start < ids.Count; start += PushBatch)
        {
            var batch = ids.Skip(start).Take(PushBatch).ToArray();
            var progress = new CopyProgressReader(copied, b => planned?.Invoke(plannedSoFar + b));
            using var reply = await caller.CallToEndAsync(
                RepoOp.PushToAttached, new PushArgs(handle, sourceRepositoryId, maxMBps, what, sourceName), ChunkIds.Pack(batch), PushStopGrace, cancellationToken, progress).ConfigureAwait(false);
            var answer = RepositoryCaller.Read<PushAnswer>(reply);
            progress.Finish(answer.Bytes);
            bytes += answer.Bytes;
            plannedSoFar += answer.Bytes;
        }

        return bytes;
    }

    /// <summary>The reading proxy lets go of the connection to the repository's proxy.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0)
        {
            return;
        }

        try
        {
            await caller.CallAsync(RepoOp.Release, new HandleArgs(handle), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException or KeyNotFoundException)
        {
            // Its connection ended; the attachment went with it.
        }
    }
}
