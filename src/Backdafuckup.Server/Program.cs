using Backdafuckup.Server.Agents;
using Backdafuckup.Server.Api;
using Backdafuckup.Server.Clusters;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;
using Backdafuckup.Server.Hosting;
using Backdafuckup.Server.Movers;
using Backdafuckup.Server.Security;
using Backdafuckup.Server.Telemetry;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.Metrics;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using Scalar.AspNetCore;
using Serilog;

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions
    {
        Args = args,
        ContentRootPath = AppContext.BaseDirectory,
    });

    var paths = builder.Configuration.AddServerConfiguration(builder.Environment);
    builder.Services.AddSingleton(paths);

    builder.Host.UseSystemd();
    builder.Host.UseWindowsService(o => o.ServiceName = "backdafuckup");

    builder.Host.UseSerilog((ctx, services, cfg) => cfg
        .ReadFrom.Configuration(ctx.Configuration)
        .MinimumLevel.Override("Microsoft.EntityFrameworkCore", Serilog.Events.LogEventLevel.Warning)
        .MinimumLevel.Override("Microsoft.AspNetCore", Serilog.Events.LogEventLevel.Warning)
        .Enrich.FromLogContext()
        .WriteTo.Console()
        .WriteTo.File(
            Path.Combine(paths.LogDirectory, "backdafuckup-.log"),
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: 30,
            fileSizeLimitBytes: 50 * 1024 * 1024,
            rollOnFileSizeLimit: true)
        // The audit log also as JSON lines, one event per line, for a collector that ships it to Loki.
        .WriteTo.Logger(audit => audit
            .Filter.ByIncludingOnly(Serilog.Filters.Matching.FromSource(AuditLog.Category))
            .WriteTo.File(
                new Serilog.Formatting.Compact.RenderedCompactJsonFormatter(),
                Path.Combine(paths.LogDirectory, "audit-.json"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 400)));

    builder.WebHost.ConfigureServerKestrel(builder.Configuration, paths);

    // Catalog database, credentials, engine.
    builder.Services.AddSingleton(TimeProvider.System);
    builder.Services.AddCatalog(builder.Configuration, paths);
    builder.Services.AddSingleton<LiveAudience>();
    builder.Services.AddSingleton<ILiveNotifier, SignalRLiveNotifier>();
    builder.Services.AddBackupEngine(builder.Configuration);
    builder.Services.AddSingleton<SetupTokenService>();

    // Authentication: local accounts with the console's cookie, or an API token (Authorization: Bearer bdfu_…) for scripts;
    // API calls get 401/403 instead of redirects.
    var authentication = builder.Services.AddAuthentication(ApiTokens.SelectorScheme);
    authentication.AddIdentityCookies();
    authentication.AddApiTokens();
    // Sign-in through an identity provider; its settings are in the catalog (Users & Roles), read again after a change.
    authentication.AddOpenIdConnect(OidcSignIn.Scheme, _ => { });
    builder.Services.AddSingleton<OidcSettingsStore>();
    builder.Services.AddHttpClient("oidc-test");

    // The update check (spec 2026-12-08-1342): shows a newer release, installs nothing.
    builder.Services.AddSingleton(ProductInfo.Current);
    builder.Services.AddHttpClient(GitHubReleaseSource.ClientName, client => client.Timeout = TimeSpan.FromSeconds(20));
    builder.Services.AddSingleton<IReleaseSource, GitHubReleaseSource>();
    builder.Services.AddSingleton<ReleaseCheck>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<ReleaseCheck>());
    builder.Services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectOptions>, ConfigureOidcOptions>();
    builder.Services.ConfigureApplicationCookie(options =>
    {
        options.Cookie.Name = "bdfu.auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.ExpireTimeSpan = TimeSpan.FromHours(12);
        options.SlidingExpiration = true;
        options.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; };
        options.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; };
    });

    // A changed role, lock or password reaches the user's cookies within a minute (roles are read again then).
    builder.Services.Configure<SecurityStampValidatorOptions>(options => options.ValidationInterval = TimeSpan.FromMinutes(1));
    builder.Services.AddIdentityCore<AppUser>(options =>
        {
            options.Password.RequiredLength = 12;
            options.Password.RequireNonAlphanumeric = false;
            options.Password.RequireDigit = false;
            options.Password.RequireUppercase = false;
            options.Password.RequireLowercase = false;
            options.Lockout.MaxFailedAccessAttempts = 5;
            options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
            options.User.RequireUniqueEmail = false;
        })
        .AddRoles<IdentityRole<Guid>>()
        .AddEntityFrameworkStores<AppDbContext>()
        .AddSignInManager()
        .AddDefaultTokenProviders();
    // Every endpoint needs its role (Security/EndpointRoles); one without is for administrators only. A metrics-only token
    // (the scrape token) reads /metrics and nothing else.
    builder.Services.AddAuthorizationBuilder()
        .AddRolePolicies()
        .AddPolicy(MetricsEndpoint.Policy, policy => policy.RequireAuthenticatedUser()
            .RequireAssertion(c => c.User.IsMetricsToken() || AppRoles.Rank(AppRoles.Of(c.User)) >= AppRoles.Rank(AppRoles.ReadOnly)));
    builder.Services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationMiddlewareResultHandler, RoleForbiddenResultHandler>();
    // Scoped roles (spec 2026-11-23-1344): a role on an object group passes the scoped policies; the endpoints check the
    // objects through ObjectScope (an engine service, with the groups).
    builder.Services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, ScopedRoleHandler>();

    // Sign-in through Active Directory (phase D), and the limits on sign-in attempts: per user name (LoginThrottle) and
    // per client address (LoginAddressLimit on the login endpoint).
    builder.Services.AddSingleton<AdSettingsStore>();
    builder.Services.AddSingleton<IDirectoryClient, LdapDirectoryClient>();
    builder.Services.AddSingleton<LoginThrottle>();
    builder.Services.AddSingleton<DirectoryRecheck>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<DirectoryRecheck>());
    builder.Services.AddSingleton<LoginAddressLimit>();
    builder.Services.Configure<AuditOptions>(builder.Configuration.GetSection("Audit"));
    builder.Services.AddSingleton<AuditLog>();
    builder.Services.AddSingleton<IAuditLog>(sp => sp.GetRequiredService<AuditLog>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<AuditLog>());

    // Prometheus metrics, pulled from /metrics: nothing is sent anywhere.
    var metricsEnabled = builder.Configuration.GetValue("Metrics:Enabled", true);
    if (metricsEnabled)
    {
        // The server's meter only from its own meter factory: another server in the same process (as in the tests) has
        // instruments of the same names, which would otherwise show up here and, when it stops, end this server's.
        builder.Services.AddMetrics(rules => rules.EnableMetrics(BackupMetrics.MeterName, scopes: MeterScope.Local));
        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService("backdafuckup", serviceVersion: ProductInfo.Current.Version, autoGenerateServiceInstanceId: false))
            .WithMetrics(metrics => metrics
            .AddMeter(Backdafuckup.InstantRecovery.InstantRecoveryTelemetry.MeterName, Backdafuckup.Kubernetes.KubernetesMetrics.MeterName,
                "System.Runtime", "Microsoft.AspNetCore.Hosting", "Microsoft.AspNetCore.Server.Kestrel", "System.Net.Http", "Npgsql")
            .AddPrometheusExporter());
    }

    builder.Services.AddSignalR();
    builder.Services.AddProblemDetails();
    builder.Services.AddOpenApi(options => options.AddDocumentTransformer((document, _, _) =>
    {
        document.Info.Title = "backdafuckup API";
        document.Info.Version = ProductInfo.Current.Version;
        document.Info.Description = "The API of the backdafuckup web console. Scripts send an API token (created in the console under API tokens) as " +
            "Authorization: Bearer bdfu_…; they act as the token's user. In the browser, requests use the console's session cookie, and requests that " +
            "change something need the header X-BDFU-Request: 1 (not needed with a token).";
        return Task.CompletedTask;
    }));
    builder.Services.AddHealthChecks();
    builder.Services.AddResponseCompression(options =>
    {
        // JSON only: the console's static files come precompressed from the static asset manifest.
        options.EnableForHttps = true;
        options.MimeTypes = ["application/json"];
        options.Providers.Add<BrotliCompressionProvider>();
        options.Providers.Add<GzipCompressionProvider>();
    });
    builder.Services.Configure<BrotliCompressionProviderOptions>(options => options.Level = System.IO.Compression.CompressionLevel.Fastest);
    builder.Services.Configure<GzipCompressionProviderOptions>(options => options.Level = System.IO.Compression.CompressionLevel.Fastest);

    var app = builder.Build();

    // On the host: "backdafuckup export-keys <file>" and "import-keys <file>" move the key ring to another machine, then end.
    if (args is [("export-keys" or "import-keys") and var keyVerb, var keyFile, ..])
    {
        return await KeyRingCli.RunAsync(app.Services, keyVerb, keyFile, KeyRingCli.ConsolePrompt, confirm: !Console.IsInputRedirected, Console.Out, Console.Error);
    }

    app.Logger.LogInformation("backdafuckup {Version} starting.", ProductInfo.Current.Describe());

    if (!builder.Configuration.GetValue("Catalog:SkipMigration", false))
    {
        await app.Services.MigrateCatalogAsync(app.Logger, CancellationToken.None);
    }

    // On the host: "backdafuckup reset-admin <name>" makes a local Administrator with a new password, then ends.
    if (args is ["reset-admin", var adminName, ..])
    {
        return await ResetAdmin.RunAsync(app.Services, adminName, app.Logger);
    }

    await using (var scope = app.Services.CreateAsyncScope())
    {
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (!await db.Users.AnyAsync())
        {
            scope.ServiceProvider.GetRequiredService<SetupTokenService>().EnsureToken();
        }
    }

    app.UseSerilogRequestLogging();
    app.UseExceptionHandler();

    // Compressed JSON, except where a response can carry a secret (setup, sign-in, API tokens): the length of a compressed
    // secret next to attacker-chosen text can leak it (BREACH).
    app.UseWhen(context => !ResponseCompressionPaths.CarriesSecrets(context.Request.Path), branch => branch.UseResponseCompression());
    app.UseStatusCodePages();
    app.UseRouting();
    app.UseAuthentication();
    app.UseAuthorization();
    app.UseMiddleware<CsrfHeaderMiddleware>();
    app.UseMiddleware<AuditMiddleware>();

    // The web console from the static web asset manifest: names without fingerprint (blazor.webassembly.js,
    // dotnet.js) map to the fingerprinted files, with compression and caching. Needed before the login.
    app.MapStaticAssets().AllowAnonymous();
    app.MapHealthChecks("/health").AllowAnonymous();
    // For the setup before an update: what a restart would interrupt (this machine only).
    ServerBusy.Map(app);
    if (metricsEnabled)
    {
        app.MapPrometheusScrapingEndpoint(MetricsEndpoint.Path).RequireAuthorization(MetricsEndpoint.Policy);
    }
    app.MapGet("/api/about", () => ProductInfo.Current.ToDto()).RequireAuthorization(Policies.SignedIn);
    app.MapGet("/api/about/third-party", () => Results.Content(Backdafuckup.Server.Help.ThirdPartyNotices.Html, "text/html; charset=utf-8"))
        .RequireAuthorization(Policies.SignedIn)
        .WithDescription("The third-party components this build ships, with their licenses (THIRD-PARTY-NOTICES.md as HTML).");
    app.MapOpenApi().AllowAnonymous();

    // API reference for signed-in users (the console links to it). The page and its script come from the package, not
    // from a CDN, so it also works without internet access.
    // No telemetry, no AI chat, no links to Scalar's cloud services: an on-premises product sends nothing outside.
    app.MapScalarApiReference("/api-docs", options =>
    {
        options.WithTitle("backdafuckup API").WithOpenApiRoutePattern("/openapi/{documentName}.json");
        options.Telemetry = false;
        options.Agent = new ScalarAgentOptions { Disabled = true };
        options.Mcp = new ScalarMcpOptions { Disabled = true };
        options.ShowDeveloperTools = DeveloperToolsVisibility.Never;
        options.HideClientButton = true;
        options.DisableDefaultFonts();

        // "Generate SDK" leads to Scalar's cloud service; it has no option of its own.
        options.CustomCss = ".generate-sdk-button, .selected-client-action { display: none !important; }";
    }).RequireAuthorization(Policies.ReadOnly);
    app.MapAuthEndpoints();
    app.MapApiTokenEndpoints();
    app.MapUserEndpoints();
    app.MapObjectGroupEndpoints();
    app.MapAuditEndpoints();
    app.MapSignInSourceEndpoints();
    app.MapInfrastructureEndpoints();
    app.MapScaleOutEndpoints();
    app.MapRepositoryContentEndpoints();
    app.MapOperationEndpoints();
    app.UseWebSockets();
    app.MapAgentEndpoints();
    app.MapMoverEndpoints();
    app.MapClusterAgentEndpoints();
    app.MapMoverImageEndpoints();
    app.MapFileRestoreEndpoints();
    app.MapLinuxCredentialEndpoints();
    app.MapSqlEndpoints();
    app.MapAdEndpoints();
    app.MapTapeEndpoints();
    app.MapTapeAgentEndpoints();
    app.MapProxyEndpoints();
    app.MapStorageSystemEndpoints();
    app.MapInstantRecoveryEndpoints();
    app.MapTapeCatalogEndpoints();
    app.MapCopyJobEndpoints();
    app.MapHomeEndpoints();
    app.MapHelpEndpoints();
    Backdafuckup.Server.Computers.ComputerEndpoints.MapComputerEndpoints(app);
    Backdafuckup.Server.Computers.MachineBackupEndpoints.MapMachineBackupEndpoints(app);
    app.MapHub<LiveHub>("/hubs/live").RequireAuthorization(Policies.ScopedRead);
    app.MapFallbackToFile("index.html").AllowAnonymous();

    // Last: every endpoint gets its role.
    RoleEndpointDataSource.Apply(app);

    await app.RunAsync();
    return 0;
}
catch (Exception ex) when (ex is not HostAbortedException)
{
    Log.Fatal(ex, "backdafuckup terminated unexpectedly");
    return 1;
}
finally
{
    await Log.CloseAndFlushAsync();
}

/// <summary>Entry point marker for WebApplicationFactory in tests.</summary>
public partial class Program;
