using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.Primitives;

namespace Backdafuckup.Server.Security;

/// <summary>
/// Gives each endpoint of another data source its policy from <see cref="EndpointRoles"/>, unless it allows anonymous
/// access or names a policy itself (the metrics endpoint, the live hub). An endpoint that is not listed is left as it is:
/// the fallback policy makes it admin-only.
/// </summary>
public sealed class RoleEndpointDataSource(EndpointDataSource inner) : EndpointDataSource
{
    private readonly Lock _lock = new();
    private IReadOnlyList<Endpoint>? _source;
    private IReadOnlyList<Endpoint> _endpoints = [];

    /// <summary>Wraps every data source of the application (call after all endpoints are mapped).</summary>
    public static void Apply(IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var wrapped = app.DataSources.Select(s => s is RoleEndpointDataSource ? s : new RoleEndpointDataSource(s)).ToList();
        app.DataSources.Clear();
        foreach (var source in wrapped)
        {
            app.DataSources.Add(source);
        }
    }

    public override IReadOnlyList<Endpoint> Endpoints
    {
        get
        {
            var current = inner.Endpoints;
            lock (_lock)
            {
                if (!ReferenceEquals(current, _source))
                {
                    _endpoints = [.. current.Select(WithPolicy)];
                    _source = current;
                }

                return _endpoints;
            }
        }
    }

    public override IChangeToken GetChangeToken() => inner.GetChangeToken();

    public override IReadOnlyList<Endpoint> GetGroupedEndpoints(RouteGroupContext context) => [.. inner.GetGroupedEndpoints(context).Select(WithPolicy)];

    /// <summary>The endpoint's key in <see cref="EndpointRoles"/>, or null if it is not a route with one method.</summary>
    public static string? KeyOf(Endpoint endpoint) =>
        endpoint is RouteEndpoint { RoutePattern.RawText: { } pattern } route && route.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods is [var method]
            ? EndpointRoles.Key(method, Normalize(pattern))
            : null;

    internal static Endpoint WithPolicy(Endpoint endpoint)
    {
        // MapStaticAssets answers a file name that is no asset with 404 here, so the console's fallback does not serve
        // index.html for it: it serves nothing, before the sign-in as the assets themselves.
        if (endpoint is RouteEndpoint { RoutePattern.RawText: "{**path:file}", Order: int.MaxValue } missingFile
            && missingFile.DisplayName?.StartsWith("Fallback", StringComparison.Ordinal) == true && missingFile.Metadata.GetMetadata<IAllowAnonymous>() is null)
        {
            return new RouteEndpoint(
                missingFile.RequestDelegate!, missingFile.RoutePattern, missingFile.Order,
                new EndpointMetadataCollection([.. missingFile.Metadata, new AllowAnonymousAttribute()]), missingFile.DisplayName);
        }

        if (endpoint is not RouteEndpoint route || route.Metadata.GetMetadata<IAllowAnonymous>() is not null
            || route.Metadata.GetOrderedMetadata<IAuthorizeData>().Any(a => a.Policy is not null || a.Roles is not null))
        {
            return endpoint;
        }

        if (KeyOf(route) is not { } key || !EndpointRoles.Policies.TryGetValue(key, out var policy) || policy == EndpointRoles.Anonymous)
        {
            return endpoint;
        }

        return new RouteEndpoint(
            route.RequestDelegate!, route.RoutePattern, route.Order, new EndpointMetadataCollection([.. route.Metadata, new AuthorizeAttribute(policy)]), route.DisplayName);
    }

    /// <summary>A route pattern as the table writes it: with a leading slash.</summary>
    private static string Normalize(string pattern) => pattern.StartsWith('/') ? pattern : "/" + pattern;
}

/// <summary>
/// A signed-in user whose role is not enough gets a 403 that says so: "Your role Read-only does not allow POST
/// /api/jobs/{id:guid}/run; it needs Operator." Everything else goes as usual (metrics tokens explain themselves).
/// </summary>
public sealed class RoleForbiddenResultHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _default = new();

    public async Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(authorizeResult);
        if (authorizeResult.Forbidden && context.User.Identity?.IsAuthenticated == true && !Api.ApiTokens.IsMetricsToken(context.User)
            && context.GetEndpoint() is { } endpoint)
        {
            var needed = endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(a => Policies.MinimumRole(a.Policy)).OfType<string>()
                .OrderByDescending(AppRoles.Rank).FirstOrDefault() ?? AppRoles.Administrator;
            var route = endpoint is RouteEndpoint { RoutePattern.RawText: { } pattern } ? pattern : context.Request.Path.Value;
            var orScoped = endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Any(a => a.Policy is Policies.SqlPublish or Policies.SqlRead)
                ? $" (or {AppRoles.Display(Contracts.UserRoles.SqlPublisher)} on an object group)"
                : string.Empty;
            context.RequestServices.GetService<IAuditLog>()?.Record(
                Audit.ForRequest(context, AuditResults.Denied, StatusCodes.Status403Forbidden) with { Detail = System.Text.Json.JsonSerializer.Serialize(new { needs = needed }) });
            await Results.Problem(
                $"{(AppRoles.Of(context.User) is { } role ? $"Your role {AppRoles.Display(role)} does" : "Roles on object groups alone do")} not allow {context.Request.Method} {route}; it needs {AppRoles.Display(needed)}{orScoped}.",
                statusCode: StatusCodes.Status403Forbidden).ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        await _default.HandleAsync(next, context, policy, authorizeResult).ConfigureAwait(false);
    }
}
