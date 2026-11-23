using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Channels;
using Backdafuckup.Server.Api;
using Backdafuckup.Server.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Backdafuckup.Server.Security;

/// <summary>Configuration section "Audit".</summary>
public sealed class AuditOptions
{
    /// <summary>How long audit events are kept.</summary>
    public int RetentionDays { get; set; } = 365;
}

/// <summary>An audit event before it is stored.</summary>
public sealed record AuditEntry
{
    public required string UserName { get; init; }

    public Guid? UserId { get; init; }

    public string? Role { get; init; }

    public required string Via { get; init; }

    public required string Action { get; init; }

    public string? Route { get; init; }

    public string? TargetType { get; init; }

    public string? TargetId { get; init; }

    public string? TargetName { get; init; }

    /// <summary>succeeded, failed or denied.</summary>
    public required string Result { get; init; }

    public int? StatusCode { get; init; }

    /// <summary>JSON of what changed; never a secret.</summary>
    public string? Detail { get; init; }

    public string? RemoteAddress { get; init; }

    public Guid? SessionId { get; init; }
}

public interface IAuditLog
{
    /// <summary>Queues the event; it is stored in a moment and written to the audit log file.</summary>
    void Record(AuditEntry entry);
}

/// <summary>
/// The audit log (spec 2026-11-22-2200, phase C): events go to <c>audit_events</c> in batches and, each as one structured
/// log event of the category <c>Backdafuckup.Audit</c> (event id 9000), to the server log and its JSON-lines file
/// <c>logs/audit-*.json</c>, which a collector ships to Loki. Events older than <see cref="AuditOptions.RetentionDays"/>
/// are pruned daily.
/// </summary>
public sealed class AuditLog(IDbContextFactory<AppDbContext> dbFactory, IOptions<AuditOptions> options, TimeProvider time, ILoggerFactory loggers, ILogger<AuditLog> logger)
    : BackgroundService, IAuditLog
{
    public const string Category = "Backdafuckup.Audit";

    private static readonly EventId AuditEvent = new(9000, "Audit");

    private readonly Channel<AuditEventEntity> _events = Channel.CreateUnbounded<AuditEventEntity>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ILogger _audit = loggers.CreateLogger(Category);
    private DateTimeOffset _nextPrune;

    public void Record(AuditEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var row = new AuditEventEntity
        {
            TimeUtc = time.GetUtcNow(),
            UserId = entry.UserId,
            UserName = Clip(entry.UserName, 256)!,
            Role = entry.Role,
            Via = Clip(entry.Via, 64)!,
            Action = Clip(entry.Action, 128)!,
            Route = Clip(entry.Route, 256),
            TargetType = Clip(entry.TargetType, 64),
            TargetId = Clip(entry.TargetId, 128),
            TargetName = Clip(entry.TargetName, 256),
            Result = entry.Result,
            StatusCode = entry.StatusCode,
            Detail = entry.Detail,
            RemoteAddress = Clip(entry.RemoteAddress, 64),
            SessionId = entry.SessionId,
        };
        _audit.Log(entry.Result == AuditResults.Succeeded ? LogLevel.Information : LogLevel.Warning, AuditEvent,
            "Audit {Action} {Result} by {UserName} ({Role}) via {Via}: {TargetType} {TargetId} {TargetName} {Route} {StatusCode} {Detail} from {RemoteAddress} {AuditId}",
            row.Action, row.Result, row.UserName, row.Role, row.Via, row.TargetType, row.TargetId, row.TargetName, row.Route, row.StatusCode, row.Detail, row.RemoteAddress, row.Id);
        _events.Writer.TryWrite(row);
    }

    /// <summary>Stores what is queued (tests, shutdown).</summary>
    public async Task FlushAsync(CancellationToken cancellationToken)
    {
        var batch = new List<AuditEventEntity>();
        while (_events.Reader.TryRead(out var row))
        {
            batch.Add(row);
        }

        await StoreAsync(batch, cancellationToken).ConfigureAwait(false);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (await _events.Reader.WaitToReadAsync(stoppingToken).ConfigureAwait(false))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), stoppingToken).ConfigureAwait(false);
                await FlushAsync(stoppingToken).ConfigureAwait(false);
                await PruneAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }

        await FlushAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private async Task StoreAsync(List<AuditEventEntity> batch, CancellationToken cancellationToken)
    {
        if (batch.Count == 0)
        {
            return;
        }

        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            db.AuditEvents.AddRange(batch);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DbUpdateException or Npgsql.NpgsqlException or InvalidOperationException)
        {
            // The log file has them; the catalog will have the next ones.
            logger.LogError(ex, "{Count} audit event(s) could not be stored in the catalog; they are in the audit log file", batch.Count);
        }
    }

    private async Task PruneAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        if (now < _nextPrune)
        {
            return;
        }

        _nextPrune = now.AddHours(12);
        var cutoff = now.AddDays(-Math.Max(1, options.Value.RetentionDays));
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var pruned = await db.AuditEvents.Where(e => e.TimeUtc < cutoff).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        if (pruned > 0)
        {
            logger.LogInformation("Pruned {Count} audit event(s) older than {Days} days", pruned, options.Value.RetentionDays);
        }
    }

    private static string? Clip(string? text, int length) => text is null || text.Length <= length ? text : text[..length];
}

public static class AuditResults
{
    public const string Succeeded = "succeeded";

    public const string Failed = "failed";

    public const string Denied = "denied";

    public static string Of(int statusCode) => statusCode switch
    {
        < 400 => Succeeded,
        401 or 403 => Denied,
        _ => Failed,
    };
}

/// <summary>What a request's audit event says; handlers add the target's name, details and the session they started.</summary>
public static class Audit
{
    private const string NameKey = "bdfu.audit.name";
    private const string DetailKey = "bdfu.audit.detail";
    private const string SessionKey = "bdfu.audit.session";

    /// <summary>The name of the object the request acts on (a job's name, a user name).</summary>
    public static void Target(HttpContext http, string? name)
    {
        ArgumentNullException.ThrowIfNull(http);
        http.Items[NameKey] = name;
    }

    /// <summary>What changed, as JSON (never a secret).</summary>
    public static void Detail(HttpContext http, object detail)
    {
        ArgumentNullException.ThrowIfNull(http);
        http.Items[DetailKey] = JsonSerializer.Serialize(detail);
    }

    /// <summary>The session the request started.</summary>
    public static void Session(HttpContext http, Guid sessionId)
    {
        ArgumentNullException.ThrowIfNull(http);
        http.Items[SessionKey] = sessionId;
    }

    /// <summary>The client's address, an IPv4 address as such (not mapped into IPv6).</summary>
    public static string? Address(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        return http.Connection.RemoteIpAddress is { } ip ? (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString() : null;
    }

    /// <summary>console, token with its prefix.</summary>
    public static string Via(ClaimsPrincipal user) =>
        user.FindFirst(ApiTokens.PrefixClaim)?.Value is { } prefix ? $"token {prefix}" : user.IsTokenRequest() ? "token" : "console";

    /// <summary>The event of a request: its user, route, target and the handler's additions.</summary>
    public static AuditEntry ForRequest(HttpContext http, string result, int? statusCode)
    {
        ArgumentNullException.ThrowIfNull(http);
        var endpoint = http.GetEndpoint() as RouteEndpoint;
        var pattern = endpoint?.RoutePattern.RawText ?? http.Request.Path.Value ?? string.Empty;
        pattern = pattern.Length > 1 ? pattern.TrimEnd('/') : pattern;
        var (action, type, targetParameter) = AuditActions.For(http.Request.Method, pattern);
        string? targetId = null;
        if (targetParameter is not null && http.Request.RouteValues.TryGetValue(targetParameter, out var value))
        {
            targetId = Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        return new AuditEntry
        {
            UserName = http.User.Identity?.Name ?? "anonymous",
            UserId = Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) ? userId : null,
            Role = AppRoles.Of(http.User),
            Via = Via(http.User),
            Action = action,
            Route = $"{http.Request.Method} {pattern}",
            TargetType = type,
            TargetId = targetId,
            TargetName = http.Items[NameKey] as string,
            Result = result,
            StatusCode = statusCode,
            Detail = http.Items[DetailKey] as string,
            RemoteAddress = Address(http),
            SessionId = http.Items[SessionKey] as Guid?,
        };
    }
}

/// <summary>
/// Audit codes from routes: the literal segments after <c>/api/</c> joined by dots, then what was done: <c>POST
/// /api/jobs</c> is <c>jobs.create</c>, <c>PUT /api/jobs/{id}</c> <c>jobs.update</c>, <c>DELETE …</c> <c>….delete</c>, a POST
/// to a named action keeps its name (<c>POST /api/jobs/{id}/run</c> is <c>jobs.run</c>), a GET is <c>….read</c>. The target is
/// the first route parameter, its type the first segment.
/// </summary>
public static class AuditActions
{
    public static (string Action, string? TargetType, string? TargetParameter) For(string method, string pattern)
    {
        var segments = (pattern ?? string.Empty).Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (segments.Count > 0 && segments[0] == "api")
        {
            segments.RemoveAt(0);
        }

        var literals = segments.Where(s => !s.StartsWith('{')).Select(s => s.ToLowerInvariant()).ToList();
        var parameter = segments.FirstOrDefault(s => s.StartsWith('{')) is { } first ? first.Trim('{', '}', '*').Split(':', '=', '?')[0] : null;
        var lastIsParameter = segments.Count > 0 && segments[^1].StartsWith('{');
        var path = literals.Count == 0 ? "api" : string.Join('.', literals);
        var action = method.ToUpperInvariant() switch
        {
            "GET" => $"{path}.read",
            "PUT" or "PATCH" => $"{path}.update",
            "DELETE" => $"{path}.delete",
            "POST" when lastIsParameter || literals.Count == 1 => $"{path}.create",
            _ => path,
        };
        return (action, literals.FirstOrDefault(), parameter);
    }

    /// <summary>GETs that hand out restored data or secrets: audited like changes.</summary>
    public static bool IsSensitiveRead(string pattern) =>
        pattern.Contains("/download", StringComparison.OrdinalIgnoreCase)
        || pattern.EndsWith("/file", StringComparison.OrdinalIgnoreCase)
        || pattern.StartsWith("/api/ad/", StringComparison.OrdinalIgnoreCase)
        || pattern.StartsWith("/api/k8s", StringComparison.OrdinalIgnoreCase)
        || pattern.Contains("/objects", StringComparison.OrdinalIgnoreCase)
        || pattern is "/api/agents/settings" or "/api/agents/package" or "/api/kubernetes/setup.yaml";
}

/// <summary>
/// Records every request that changes something (any method but GET and HEAD) and every GET that hands out restored data
/// or a secret, once it is answered. Requests that allow anonymous access are left out (sign-in records itself); refused
/// ones are recorded by <see cref="RoleForbiddenResultHandler"/>.
/// </summary>
public sealed class AuditMiddleware(RequestDelegate next, IAuditLog audit)
{
    public async Task InvokeAsync(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        var endpoint = http.GetEndpoint() as RouteEndpoint;
        if (endpoint is null || endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null || http.User.Identity?.IsAuthenticated != true
            || http.User.IsMetricsToken() || !Audited(http.Request.Method, endpoint.RoutePattern.RawText ?? string.Empty))
        {
            await next(http).ConfigureAwait(false);
            return;
        }

        try
        {
            await next(http).ConfigureAwait(false);
        }
        catch
        {
            audit.Record(Audit.ForRequest(http, AuditResults.Failed, StatusCodes.Status500InternalServerError));
            throw;
        }

        audit.Record(Audit.ForRequest(http, AuditResults.Of(http.Response.StatusCode), http.Response.StatusCode));
    }

    private static bool Audited(string method, string pattern) =>
        pattern.StartsWith("/api/", StringComparison.Ordinal) && !pattern.StartsWith("/api/agent/", StringComparison.Ordinal)
        && (!(HttpMethods.IsGet(method) || HttpMethods.IsHead(method)) || AuditActions.IsSensitiveRead(pattern));
}
