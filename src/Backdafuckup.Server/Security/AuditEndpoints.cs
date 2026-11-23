using System.Globalization;
using System.Text;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Security;

/// <summary>The audit log for administrators: filtered, newest first, paged, and as CSV. Nothing changes or deletes an event.</summary>
public static class AuditEndpoints
{
    public static void MapAuditEndpoints(this IEndpointRouteBuilder app)
    {
        var audit = app.MapGroup("/api/audit");
        audit.MapGet("/", async (DateTimeOffset? from, DateTimeOffset? to, string? user, string? action, string? result, string? text, int? offset, int? limit,
            AppDbContext db, CancellationToken ct) =>
        {
            var query = Filter(db, from, to, user, action, result, text);
            var skip = Math.Max(0, offset ?? 0);
            var take = Math.Clamp(limit ?? 100, 1, 500);
            var total = await query.CountAsync(ct);
            var rows = await query.OrderByDescending(e => e.TimeUtc).ThenByDescending(e => e.Id).Skip(skip).Take(take).ToListAsync(ct);
            return Results.Ok(new AuditPageDto(total, skip, [.. rows.Select(ToDto)]));
        }).WithDescription("The audit log, newest first: filtered by time, user, action (a prefix such as 'jobs' or 'auth.sign-in'), result and free text; paged (at most 500).");

        audit.MapGet("/export.csv", async (DateTimeOffset? from, DateTimeOffset? to, string? user, string? action, string? result, string? text, AppDbContext db,
            HttpContext http, CancellationToken ct) =>
        {
            http.Response.ContentType = "text/csv; charset=utf-8";
            http.Response.Headers.ContentDisposition = $"attachment; filename=\"audit-{DateTime.UtcNow:yyyyMMdd-HHmm}.csv\"";
            await using var writer = new StreamWriter(http.Response.Body, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            await writer.WriteLineAsync("time_utc,user,role,via,action,route,target_type,target_id,target_name,result,status,detail,remote_address,session_id");
            await foreach (var e in Filter(db, from, to, user, action, result, text).OrderByDescending(e => e.TimeUtc).AsAsyncEnumerable().WithCancellation(ct))
            {
                await writer.WriteLineAsync(string.Join(',', new[]
                {
                    e.TimeUtc.ToString("o", CultureInfo.InvariantCulture), e.UserName, e.Role, e.Via, e.Action, e.Route, e.TargetType, e.TargetId, e.TargetName, e.Result,
                    e.StatusCode?.ToString(CultureInfo.InvariantCulture), e.Detail, e.RemoteAddress, e.SessionId?.ToString(),
                }.Select(Csv)));
            }

            return Results.Empty;
        }).WithDescription("The filtered audit log as CSV (UTF-8), newest first.");
    }

    private static IQueryable<AuditEventEntity> Filter(AppDbContext db, DateTimeOffset? from, DateTimeOffset? to, string? user, string? action, string? result, string? text)
    {
        var query = db.AuditEvents.AsNoTracking();
        if (from is { } f)
        {
            query = query.Where(e => e.TimeUtc >= f);
        }

        if (to is { } t)
        {
            query = query.Where(e => e.TimeUtc < t);
        }

        if (!string.IsNullOrWhiteSpace(user))
        {
            var u = user.Trim().ToLowerInvariant();
            query = query.Where(e => e.UserName.ToLower().Contains(u));
        }

        if (!string.IsNullOrWhiteSpace(action))
        {
            var a = action.Trim().ToLowerInvariant();
            query = query.Where(e => e.Action == a || e.Action.StartsWith(a + "."));
        }

        if (!string.IsNullOrWhiteSpace(result))
        {
            query = query.Where(e => e.Result == result.Trim().ToLowerInvariant());
        }

        if (!string.IsNullOrWhiteSpace(text))
        {
            var x = text.Trim().ToLowerInvariant();
            query = query.Where(e => (e.TargetName != null && e.TargetName.ToLower().Contains(x)) || (e.TargetId != null && e.TargetId.ToLower().Contains(x))
                || (e.Route != null && e.Route.ToLower().Contains(x)) || e.Action.Contains(x) || (e.RemoteAddress != null && e.RemoteAddress.Contains(x)));
        }

        return query;
    }

    private static AuditEventDto ToDto(AuditEventEntity e) => new(
        e.Id, e.TimeUtc, e.UserName, e.Role, e.Via, e.Action, e.Route, e.TargetType, e.TargetId, e.TargetName, e.Result, e.StatusCode, e.Detail, e.RemoteAddress, e.SessionId);

    private static string Csv(string? value) =>
        value is null ? string.Empty
        : value.IndexOfAny([',', '"', '\n', '\r']) >= 0 || value.StartsWith('=') || value.StartsWith('+') || value.StartsWith('-') || value.StartsWith('@')
            ? "\"" + (value.StartsWith('=') || value.StartsWith('+') || value.StartsWith('-') || value.StartsWith('@') ? "'" : string.Empty) + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""
            : value;
}
