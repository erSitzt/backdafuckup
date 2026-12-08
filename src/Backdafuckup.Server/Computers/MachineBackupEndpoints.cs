using Backdafuckup.Agent.Protocol;
using Backdafuckup.Core.DataMover;
using Backdafuckup.Core.Repository;
using Backdafuckup.Server.Agents;

namespace Backdafuckup.Server.Computers;

/// <summary>The agent's side of a computer backup (<see cref="MachineProtocol"/>); each request with the agent's key.</summary>
public static class MachineBackupEndpoints
{
    /// <summary>An upload request holds at most this much (the agent sends 16 MiB per request).</summary>
    public const int MaxUploadBytes = 64 * 1024 * 1024;

    public static void MapMachineBackupEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/" + MachineProtocol.Path).AllowAnonymous();

        group.MapGet("/{op:guid}", async (Guid op, HttpContext http, AgentService agents, MachineBackups backups, CancellationToken ct) =>
            await OperationAsync(op, http, agents, backups, ct) is { } operation ? Results.Json(operation.Request, AgentJson.Options) : Gone());

        group.MapPost("/{op:guid}/snapshot", async (Guid op, MachineSnapshotReport report, HttpContext http, AgentService agents, MachineBackups backups, CancellationToken ct) =>
        {
            if (await OperationAsync(op, http, agents, backups, ct) is not { } operation)
            {
                return Gone();
            }

            operation.ReportSnapshot(report);
            return Results.NoContent();
        });

        group.MapPost("/{op:guid}/next", async (Guid op, HttpContext http, AgentService agents, MachineBackups backups, CancellationToken ct) =>
            await OperationAsync(op, http, agents, backups, ct) is { } operation
                ? Results.Json(await operation.NextAsync(TimeSpan.FromSeconds(25), ct), AgentJson.Options)
                : Gone());

        group.MapPost("/{op:guid}/disks/{key}/offers", async (Guid op, string key, HttpContext http, AgentService agents, MachineBackups backups, CancellationToken ct) =>
        {
            if (await OperationAsync(op, http, agents, backups, ct) is not { } operation || operation.Sink(key) is not { } sink)
            {
                return Gone();
            }

            try
            {
                var offers = MachineWire.ReadOffers(await ReadBodyAsync(http, MaxUploadBytes, ct));
                var requests = await sink.OfferAsync([.. offers.Select(MachineChunks.ToOffer)], ct);
                return Results.Bytes(MachineWire.WriteRequests([.. requests.Select(r => new KeyValuePair<long, bool>(r.Chunk, r.Audit))]), MachineWire.ContentType);
            }
            catch (InvalidDataException ex)
            {
                operation.FailDisk(key, ex);
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
            }
        });

        group.MapPut("/{op:guid}/disks/{key}/chunks", async (Guid op, string key, HttpContext http, AgentService agents, MachineBackups backups, CancellationToken ct) =>
        {
            if (await OperationAsync(op, http, agents, backups, ct) is not { } operation || operation.Sink(key) is not { } sink)
            {
                return Gone();
            }

            try
            {
                var body = await ReadBodyAsync(http, MaxUploadBytes, ct);
                foreach (var (chunk, id, record) in MachineWire.ReadChunks(new MemoryStream(body), sink.ChunkSize + 4096))
                {
                    await sink.ReceiveAsync(chunk, ChunkId.FromBytes(id), record, ct);
                }

                return Results.NoContent();
            }
            catch (Exception ex) when (ex is InvalidDataException or ChunkCorruptException)
            {
                operation.FailDisk(key, ex);
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
            }
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(MaxUploadBytes + (1024 * 1024)));

        // The agent sent the disk's chunks to the proxy that holds the repository (spec 2026-12-03-1937): what that proxy stored
        // is checked here against the repository; the answer lists chunks to send again (through the server).
        group.MapPost("/{op:guid}/disks/{key}/stored", async (Guid op, string key, HttpContext http, AgentService agents, MachineBackups backups, CancellationToken ct) =>
        {
            if (await OperationAsync(op, http, agents, backups, ct) is not { } operation || operation.Sink(key) is not { } sink)
            {
                return Gone();
            }

            try
            {
                var (stored, seconds) = MachineWire.ReadStored(await ReadBodyAsync(http, MaxUploadBytes, ct));
                var missing = await sink.ConfirmStoredAsync(
                    [.. stored.Select(s => new SourceStoredChunk(s.Chunk, ChunkId.FromBytes(s.Id), s.Stored, s.StoredBytes))], TimeSpan.FromSeconds(Math.Max(0, seconds)), ct);
                return Results.Bytes(MachineWire.WriteRequests([.. missing.Select(c => new KeyValuePair<long, bool>(c, false))]), MachineWire.ContentType);
            }
            catch (InvalidDataException ex)
            {
                operation.FailDisk(key, ex);
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
            }
        });

        group.MapPost("/{op:guid}/disks/{key}/direct", async (Guid op, string key, MachineDirectReport report, HttpContext http, AgentService agents, MachineBackups backups, CancellationToken ct) =>
        {
            if (await OperationAsync(op, http, agents, backups, ct) is not { } operation)
            {
                return Gone();
            }

            operation.ReportDirect(key, report);
            return Results.NoContent();
        });

        group.MapPost("/{op:guid}/disks/{key}/end", async (Guid op, string key, MachineDiskEnd end, HttpContext http, AgentService agents, MachineBackups backups, CancellationToken ct) =>
            await OperationAsync(op, http, agents, backups, ct) is { } operation && operation.EndDisk(key, end) ? Results.NoContent() : Gone());

        group.MapPost("/{op:guid}/disks/{key}/error", async (Guid op, string key, MachineError error, HttpContext http, AgentService agents, MachineBackups backups, CancellationToken ct) =>
        {
            if (await OperationAsync(op, http, agents, backups, ct) is not { } operation)
            {
                return Gone();
            }

            operation.FailDisk(key, new IOException(string.IsNullOrWhiteSpace(error.Error) ? $"The agent could not read disk {key}." : error.Error));
            return Results.NoContent();
        });

        // A folder backup: the previous run's tree of a volume (204: none), its tree stream (one PUT), or why it failed.
        group.MapGet("/{op:guid}/trees/{key}/previous", async (Guid op, string key, HttpContext http, AgentService agents, MachineBackups backups, CancellationToken ct) =>
        {
            if (await OperationAsync(op, http, agents, backups, ct) is not { } operation)
            {
                return Gone();
            }

            var previous = operation.PreviousTree(key, out var known, out var stamped);
            return !known ? Gone()
                : previous is null ? Results.NoContent()
                : Results.Stream(body => stamped ? previous.WriteStampedAsync(body, ct) : previous.WriteAsync(body, ct), "application/octet-stream");
        });

        group.MapPut("/{op:guid}/trees/{key}", async (Guid op, string key, HttpContext http, AgentService agents, MachineBackups backups, CancellationToken ct) =>
        {
            if (await OperationAsync(op, http, agents, backups, ct) is not { } operation)
            {
                return Gone();
            }

            // A tree takes as long as the walk: no minimum rate (the agent sends heartbeats, but they are small).
            if (http.Features.Get<Microsoft.AspNetCore.Server.Kestrel.Core.Features.IHttpMinRequestBodyDataRateFeature>() is { } rate)
            {
                rate.MinDataRate = null;
            }

            try
            {
                return await operation.ReceiveTreeAsync(key, http.Request.Body, ct) ? Results.NoContent() : Gone();
            }
            catch (InvalidDataException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
            }
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.DisableRequestSizeLimitAttribute());

        // A folder backup whose agent cuts the content itself (spec 2026-12-03-1937): its chunks are offered, uploaded and
        // confirmed like a disk's, numbered by the agent in the order of the tree stream.
        group.MapPost("/{op:guid}/trees/{key}/offers", async (Guid op, string key, HttpContext http, AgentService agents, MachineBackups backups, CancellationToken ct) =>
        {
            if (await OperationAsync(op, http, agents, backups, ct) is not { } operation || operation.TreeSink(key) is not { } sink)
            {
                return Gone();
            }

            try
            {
                var offers = MachineWire.ReadOffers(await ReadBodyAsync(http, MaxUploadBytes, ct));
                var requests = await sink.OfferAsync([.. offers.Select(MachineChunks.ToOffer)], ct);
                return Results.Bytes(MachineWire.WriteRequests([.. requests.Select(r => new KeyValuePair<long, bool>(r.Chunk, r.Audit))]), MachineWire.ContentType);
            }
            catch (InvalidDataException ex)
            {
                operation.FailTree(key, ex);
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
            }
        });

        group.MapPut("/{op:guid}/trees/{key}/chunks", async (Guid op, string key, HttpContext http, AgentService agents, MachineBackups backups, CancellationToken ct) =>
        {
            if (await OperationAsync(op, http, agents, backups, ct) is not { } operation || operation.TreeSink(key) is not { } sink)
            {
                return Gone();
            }

            try
            {
                var body = await ReadBodyAsync(http, MaxUploadBytes, ct);
                foreach (var (chunk, id, record) in MachineWire.ReadChunks(new MemoryStream(body), sink.ChunkSize + 4096))
                {
                    await sink.ReceiveAsync(chunk, ChunkId.FromBytes(id), record, ct);
                }

                return Results.NoContent();
            }
            catch (Exception ex) when (ex is InvalidDataException or ChunkCorruptException)
            {
                operation.FailTree(key, ex);
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
            }
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(MaxUploadBytes + (1024 * 1024)));

        group.MapPost("/{op:guid}/trees/{key}/stored", async (Guid op, string key, HttpContext http, AgentService agents, MachineBackups backups, CancellationToken ct) =>
        {
            if (await OperationAsync(op, http, agents, backups, ct) is not { } operation || operation.TreeSink(key) is not { } sink)
            {
                return Gone();
            }

            try
            {
                var (stored, seconds) = MachineWire.ReadStored(await ReadBodyAsync(http, MaxUploadBytes, ct));
                var missing = await sink.ConfirmStoredAsync(
                    [.. stored.Select(s => new SourceStoredChunk(s.Chunk, ChunkId.FromBytes(s.Id), s.Stored, s.StoredBytes))], TimeSpan.FromSeconds(Math.Max(0, seconds)), ct);
                return Results.Bytes(MachineWire.WriteRequests([.. missing.Select(c => new KeyValuePair<long, bool>(c, false))]), MachineWire.ContentType);
            }
            catch (InvalidDataException ex)
            {
                operation.FailTree(key, ex);
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity);
            }
        });

        group.MapPost("/{op:guid}/trees/{key}/direct", async (Guid op, string key, MachineDirectReport report, HttpContext http, AgentService agents, MachineBackups backups, CancellationToken ct) =>
        {
            if (await OperationAsync(op, http, agents, backups, ct) is not { } operation)
            {
                return Gone();
            }

            operation.ReportDirect(key, report, tree: true);
            return Results.NoContent();
        });

        group.MapPost("/{op:guid}/trees/{key}/left-out", async (Guid op, string key, MachineTreeLeftOut report, HttpContext http, AgentService agents, MachineBackups backups, CancellationToken ct) =>
        {
            if (await OperationAsync(op, http, agents, backups, ct) is not { } operation)
            {
                return Gone();
            }

            operation.TreeLeftOut?.Invoke(key, report);
            return Results.NoContent();
        });

        group.MapPost("/{op:guid}/trees/{key}/error", async (Guid op, string key, MachineError error, HttpContext http, AgentService agents, MachineBackups backups, CancellationToken ct) =>
        {
            if (await OperationAsync(op, http, agents, backups, ct) is not { } operation)
            {
                return Gone();
            }

            operation.FailTree(key, new IOException(string.IsNullOrWhiteSpace(error.Error) ? $"The agent could not read the folders of volume {key}." : error.Error));
            return Results.NoContent();
        });

        group.MapPost("/{op:guid}/finish", async (Guid op, MachineFinish finish, HttpContext http, AgentService agents, MachineBackups backups, CancellationToken ct) =>
        {
            if (await OperationAsync(op, http, agents, backups, ct) is not { } operation)
            {
                return Gone();
            }

            operation.ReportFinish(finish);
            return Results.NoContent();
        });
    }

    private static async Task<MachineOperation?> OperationAsync(Guid op, HttpContext http, AgentService agents, MachineBackups backups, CancellationToken ct)
    {
        if (await agents.AuthenticateCachedAsync(http.Request.Headers[AgentProtocol.KeyHeader], ct) is not { } agentId || backups.Find(op, agentId) is not { } operation)
        {
            return null;
        }

        operation.Connected(http.Connection.RemoteIpAddress, http.Connection.LocalIpAddress);
        return operation;
    }

    /// <summary>410: the operation is over (or the key unknown); the agent drops its shadow copies.</summary>
    private static IResult Gone() => Results.Problem("The computer backup is not running (any more).", statusCode: StatusCodes.Status410Gone);

    private static async Task<byte[]> ReadBodyAsync(HttpContext http, int limit, CancellationToken ct)
    {
        using var memory = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await http.Request.Body.ReadAsync(buffer, ct)) > 0)
        {
            if (memory.Length + read > limit)
            {
                throw new InvalidDataException($"The request is larger than {limit / (1024 * 1024)} MiB.");
            }

            memory.Write(buffer, 0, read);
        }

        return memory.ToArray();
    }
}
