using System.Buffers;
using System.Text.Json;

namespace Backdafuckup.Core.Repository;

/// <summary>What copying one restore point or SQL Server backup did.</summary>
/// <param name="Path">Where the target recorded it (null when an identical copy was there already).</param>
/// <param name="Bytes">Stored bytes sent: the chunks the target lacked.</param>
/// <param name="Chunks">Chunks the object needs.</param>
/// <param name="ReusedChunks">Of them, chunks the target had already.</param>
/// <param name="AlreadyThere">An identical copy under the target id was there already (a move or copy that a crash interrupted after its commit).</param>
public sealed record CopyOutcome(string? Path, long Bytes, int Chunks, int ReusedChunks, bool AlreadyThere)
{
    /// <summary>The restore point's manifest as the target has it (copies of restore points).</summary>
    public RestorePointManifest? RestorePoint { get; init; }

    /// <summary>The SQL Server backup's manifest as the target has it (copies of SQL Server backups).</summary>
    public SqlBackupManifest? SqlBackup { get; init; }
}

/// <summary>
/// Copies a restore point or SQL Server backup object from one repository into another: its files byte for byte, and of
/// its chunks only those the target lacks, as their stored (compressed) records, which the target checks against their
/// hash. The target commits under <c>targetId</c> (the same id for a move between extents, a new one for a copy), after
/// an optional adjustment of the manifest, and is verified quickly where it is; a copy that does not verify is deleted.
/// Uses only the repository transfer interfaces, so it works for every repository kind.
/// </summary>
public static class RepositoryCopier
{
    /// <summary>Chunk puts at the same time: the target decodes and hashes each, and one on another machine is a round trip away.</summary>
    public const int PutsInFlight = 4;

    /// <summary>
    /// Sends the chunks an import lacks another way than through the caller: from the source's machine straight to the
    /// target's (proxy to proxy). Gets the import, the chunks it lacks, and the usual way as a fallback (which asks the
    /// target again first, so what the push sent before it failed is not sent twice). Returns the stored bytes sent.
    /// </summary>
    public delegate Task<long> ChunkPush(object import, IReadOnlyList<ChunkId> missing, Func<CancellationToken, Task<long>> fallback, CancellationToken cancellationToken);

    private static readonly TimeSpan DeleteWait = TimeSpan.FromSeconds(5);

    /// <param name="what">The object in words, for messages ("the restore point of vm1 from 26.11.2026 22:00").</param>
    /// <param name="sourceName">The source in words ("the source extent", "repository Main").</param>
    /// <param name="copied">Called with the stored bytes of every chunk sent.</param>
    public static async Task<CopyOutcome> CopyRestorePointAsync(
        IRepositoryTransfer source,
        Guid sourceId,
        IRepositoryTransfer target,
        Guid targetId,
        Func<RestorePointManifest, RestorePointManifest>? adjust,
        TransferThrottle? throttle,
        Action<long>? copied,
        string what,
        string sourceName,
        CancellationToken cancellationToken,
        Action<long>? planned = null,
        ChunkPush? push = null)
    {
        var files = await source.ReadRestorePointFilesAsync(sourceId, cancellationToken).ConfigureAwait(false);
        var manifest = JsonSerializer.Deserialize(files[0].Content, CoreJsonContext.Default.RestorePointManifest)
            ?? throw new InvalidDataException($"The manifest of {what} cannot be read.");
        if (await target.ContainsRestorePointAsync(targetId, cancellationToken).ConfigureAwait(false))
        {
            var existing = await ((IBackupRepository)target).OpenRestorePointAsync(targetId, cancellationToken).ConfigureAwait(false);
            await using (existing.ConfigureAwait(false))
            {
                var expected = manifest with { RestorePointId = targetId, RepositoryId = existing.Manifest.RepositoryId };
                expected = adjust?.Invoke(expected) ?? expected;
                if (JsonSerializer.Serialize(existing.Manifest, CoreJsonContext.Default.RestorePointManifest)
                    == JsonSerializer.Serialize(expected, CoreJsonContext.Default.RestorePointManifest))
                {
                    return new CopyOutcome(null, 0, 0, 0, AlreadyThere: true) { RestorePoint = existing.Manifest };
                }
            }

            await target.TryDeleteRestorePointAsync(targetId, DeleteWait, cancellationToken).ConfigureAwait(false);
        }

        var ids = await source.ListRestorePointChunksAsync(sourceId, cancellationToken).ConfigureAwait(false);
        (long Bytes, int Reused) sent;
        ManifestInfo committed;
        var import = target.BeginImport(targetId, manifest);
        await using (import.ConfigureAwait(false))
        {
            sent = await SendChunksAsync(source, ids, import, import.TryReuseChunksAsync, import.PutEncodedChunkAsync, throttle, copied, planned, push, what, sourceName, cancellationToken)
                .ConfigureAwait(false);
            foreach (var file in files.Skip(1))
            {
                await import.WriteFileAsync(file.Name, file.Content, cancellationToken).ConfigureAwait(false);
            }

            committed = await import.CommitAsync(adjust, cancellationToken).ConfigureAwait(false);
        }

        var verify = await ((IBackupRepository)target).VerifyAsync(targetId, VerifyDepth.Quick, null, cancellationToken).ConfigureAwait(false);
        if (!verify.Ok)
        {
            await target.TryDeleteRestorePointAsync(targetId, DeleteWait, cancellationToken).ConfigureAwait(false);
            throw new InvalidDataException($"The copy of {what} did not verify: {string.Join("; ", verify.Problems.Take(3))}");
        }

        return new CopyOutcome(committed.Path, sent.Bytes, ids.Count, sent.Reused, AlreadyThere: false) { RestorePoint = committed.Manifest };
    }

    /// <summary>Like <see cref="CopyRestorePointAsync"/>, for a SQL Server backup object (an earlier copy under the target id is replaced).</summary>
    public static async Task<CopyOutcome> CopySqlBackupAsync(
        IRepositoryTransfer source,
        Guid sourceId,
        IRepositoryTransfer target,
        Guid targetId,
        Func<SqlBackupManifest, SqlBackupManifest>? adjust,
        TransferThrottle? throttle,
        Action<long>? copied,
        string what,
        string sourceName,
        CancellationToken cancellationToken,
        Action<long>? planned = null,
        ChunkPush? push = null)
    {
        var files = await source.ReadSqlBackupFilesAsync(sourceId, cancellationToken).ConfigureAwait(false);
        var manifest = JsonSerializer.Deserialize(files[0].Content, SqlBackupJsonContext.Default.SqlBackupManifest)
            ?? throw new InvalidDataException($"The manifest of {what} cannot be read.");
        if (await target.ContainsSqlBackupAsync(targetId, cancellationToken).ConfigureAwait(false))
        {
            await target.TryDeleteSqlBackupAsync(targetId, DeleteWait, cancellationToken).ConfigureAwait(false);
        }

        var ids = await source.ListSqlBackupChunksAsync(sourceId, cancellationToken).ConfigureAwait(false);
        var import = target.BeginSqlImport(targetId, manifest);
        await using (import.ConfigureAwait(false))
        {
            var sent = await SendChunksAsync(source, ids, import, import.TryReuseChunksAsync, import.PutEncodedChunkAsync, throttle, copied, planned, push, what, sourceName, cancellationToken)
                .ConfigureAwait(false);
            foreach (var file in files.Skip(1))
            {
                await import.WriteFileAsync(file.Name, file.Content, cancellationToken).ConfigureAwait(false);
            }

            var info = await import.CommitAsync(adjust, cancellationToken).ConfigureAwait(false);
            return new CopyOutcome(info.Path, sent.Bytes, ids.Count, sent.Reused, AlreadyThere: false) { SqlBackup = info.Manifest };
        }
    }

    /// <summary>Sends the chunks the target lacks (through the caller, or pushed another way), in the source's storage order.</summary>
    private static async Task<(long Bytes, int Reused)> SendChunksAsync(
        IRepositoryTransfer source,
        IReadOnlyList<ChunkId> ids,
        object import,
        Func<IReadOnlyList<ChunkId>, CancellationToken, ValueTask<bool[]>> tryReuse,
        Func<ChunkId, ReadOnlyMemory<byte>, CancellationToken, ValueTask<ChunkPutResult>> put,
        TransferThrottle? throttle,
        Action<long>? copied,
        Action<long>? planned,
        ChunkPush? push,
        string what,
        string sourceName,
        CancellationToken cancellationToken)
    {
        var reused = await tryReuse(ids, cancellationToken).ConfigureAwait(false);
        var missing = ids.Where((_, i) => !reused[i]).ToList();
        if (missing.Count == 0)
        {
            planned?.Invoke(0);
            return (0, ids.Count);
        }

        var locator = source as IChunkLocator ?? throw new InvalidOperationException($"{sourceName} cannot hand out stored chunks.");
        if (push is null)
        {
            return (await PutStoredAsync(locator, missing, put, throttle, copied, planned, what, sourceName, PutsInFlight, cancellationToken).ConfigureAwait(false), ids.Count - missing.Count);
        }

        async Task<long> ThroughCallerAsync(CancellationToken token)
        {
            var again = await tryReuse(missing, token).ConfigureAwait(false);
            var left = missing.Where((_, i) => !again[i]).ToList();
            return left.Count == 0 ? 0 : await PutStoredAsync(locator, left, put, throttle, copied, null, what, sourceName, PutsInFlight, token).ConfigureAwait(false);
        }

        return (await push(import, missing, ThroughCallerAsync, cancellationToken).ConfigureAwait(false), ids.Count - missing.Count);
    }

    /// <summary>
    /// Reads <paramref name="ids"/> from <paramref name="source"/> as stored records, in its storage order, and puts each
    /// with <paramref name="put"/>, <paramref name="inFlight"/> at a time; returns the stored bytes sent. Also where a
    /// proxy pushes chunks into another proxy's import.
    /// </summary>
    public static async Task<long> PutStoredAsync(
        IChunkLocator source,
        IReadOnlyList<ChunkId> ids,
        Func<ChunkId, ReadOnlyMemory<byte>, CancellationToken, ValueTask<ChunkPutResult>> put,
        TransferThrottle? throttle,
        Action<long>? copied,
        Action<long>? planned,
        string what,
        string sourceName,
        int inFlight,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(put);
        var plan = await source.PlanReadAsync(ids, cancellationToken).ConfigureAwait(false);
        if (plan.Missing.Count > 0)
        {
            throw new InvalidDataException($"{plan.Missing.Count} chunk(s) of {what} are missing in {sourceName}; verify it.");
        }

        planned?.Invoke(plan.StoredBytes);

        long bytes = 0;
        var running = new List<Task>(inFlight);
        try
        {
            await foreach (var chunk in source.ReadStoredAsync(plan, cancellationToken).ConfigureAwait(false))
            {
                if (running.Count >= inFlight)
                {
                    var done = await Task.WhenAny(running).ConfigureAwait(false);
                    running.Remove(done);
                    await done.ConfigureAwait(false);
                }

                // The record is valid only until the next one is read: the put gets its own copy.
                var length = chunk.Record.Length;
                var buffer = ArrayPool<byte>.Shared.Rent(length);
                chunk.Record.Span.CopyTo(buffer);
                running.Add(PutAsync(put, chunk.Id, buffer, length, cancellationToken));
                bytes += length;
                copied?.Invoke(length);
                if (throttle is not null)
                {
                    await throttle.WaitAsync(length, cancellationToken).ConfigureAwait(false);
                }
            }

            await Task.WhenAll(running).ConfigureAwait(false);
        }
        catch
        {
            // Puts still running end before the import is discarded.
            try
            {
                await Task.WhenAll(running).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The first failure is the one reported.
            }

            throw;
        }

        return bytes;
    }

    private static async Task PutAsync(
        Func<ChunkId, ReadOnlyMemory<byte>, CancellationToken, ValueTask<ChunkPutResult>> put, ChunkId id, byte[] buffer, int length, CancellationToken cancellationToken)
    {
        try
        {
            await put(id, buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
