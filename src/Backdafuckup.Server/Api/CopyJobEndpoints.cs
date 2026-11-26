using Backdafuckup.Contracts;
using Backdafuckup.Server.Copy;
using Backdafuckup.Server.Engine;

namespace Backdafuckup.Server.Api;

/// <summary>Backup copy jobs: copies of the restore points of backup jobs in another repository.</summary>
public static class CopyJobEndpoints
{
    public static void MapCopyJobEndpoints(this IEndpointRouteBuilder app)
    {
        var jobs = app.MapGroup("/api/copy-jobs");

        jobs.MapGet("/", async (CopyJobService service, CancellationToken ct) => Results.Ok(await service.JobsAsync(ct)))
            .WithSummary("Backup copy jobs with what each has left to copy");
        jobs.MapPost("/", (CopyJobRequestDto request, CopyJobService service, CancellationToken ct) => Run(async () => Results.Ok(await service.SaveAsync(null, request, ct))));
        jobs.MapPut("/{id:guid}", (Guid id, CopyJobRequestDto request, CopyJobService service, CancellationToken ct) => Run(async () => Results.Ok(await service.SaveAsync(id, request, ct))));
        jobs.MapDelete("/{id:guid}", (Guid id, CopyJobService service, CancellationToken ct) => Run(async () =>
        {
            await service.DeleteAsync(id, ct);
            return Results.NoContent();
        })).WithDescription("Deletes the copy job; its copies stay as restore points of no job until they are deleted.");
        jobs.MapPost("/{id:guid}/run", (Guid id, SessionQueue queue, HttpContext http, CancellationToken ct) => Run(async () =>
        {
            try
            {
                return Results.Ok(new StartedDto(await queue.EnqueueCopyAsync(id, http.User.Identity?.Name ?? "user", ct)));
            }
            catch (KeyNotFoundException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status404NotFound);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
            }
        }));
    }

    private static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (CopyJobRequestException ex)
        {
            return Results.Problem(ex.Message, statusCode: ex.StatusCode);
        }
    }
}
