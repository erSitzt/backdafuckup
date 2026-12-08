using System.Net;
using System.Security.Authentication;
using System.Text.Json;
using System.Text.RegularExpressions;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Server.Hosting;

/// <summary>A published release as the update check reads it.</summary>
/// <param name="Version">The tag without its "v".</param>
public sealed record PublishedRelease(string Version, string Name, DateTimeOffset? PublishedUtc, string Url, string? Notes);

/// <summary>Where the update check finds the newest release.</summary>
public interface IReleaseSource
{
    /// <summary>The newest release of <paramref name="repository"/> (owner/name) that is no prerelease; null when it has none.</summary>
    Task<PublishedRelease?> LatestAsync(string repository, CancellationToken cancellationToken);
}

/// <summary>
/// GitHub's API for the newest release (<c>/repos/{owner}/{name}/releases/latest</c>, which leaves prereleases and
/// drafts out). Unauthenticated, through the system's proxy; the request carries nothing but its user agent.
/// </summary>
public sealed class GitHubReleaseSource(IHttpClientFactory clients) : IReleaseSource
{
    public const string ClientName = "github-releases";

    public async Task<PublishedRelease?> LatestAsync(string repository, CancellationToken cancellationToken)
    {
        var url = $"https://api.github.com/repos/{repository}/releases/latest";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("backdafuckup-update-check");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        using var response = await clients.CreateClient(ClientName).SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            // No release yet (or no such public repository).
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"api.github.com answered {(int)response.StatusCode} {response.ReasonPhrase} for {url}.", null, response.StatusCode);
        }

        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken).ConfigureAwait(false);
        return Parse(json.RootElement, url);
    }

    internal static PublishedRelease Parse(JsonElement release, string url)
    {
        var tag = Text(release, "tag_name") ?? throw new InvalidDataException($"The answer of {url} has no tag_name.");
        var version = tag.StartsWith('v') || tag.StartsWith('V') ? tag[1..] : tag;
        return new PublishedRelease(
            version,
            Text(release, "name") is { Length: > 0 } name ? name : tag,
            DateTimeOffset.TryParse(Text(release, "published_at"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var at) ? at : null,
            Text(release, "html_url") ?? $"https://github.com/{url.Split('/')[4]}/{url.Split('/')[5]}/releases",
            Text(release, "body"));
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>
/// Looks for a newer release of the server (spec 2026-12-08-1342-github-releases): a release build every 6 hours when
/// the setting is on, and on "Check now". It only shows what it finds; installing stays a step of its own, as a restart
/// must wait for running sessions. A failed check keeps the release found before and records why.
/// </summary>
public sealed partial class ReleaseCheck(
    IDbContextFactory<AppDbContext> dbFactory,
    IReleaseSource source,
    ProductInfo product,
    TimeProvider time,
    ILogger<ReleaseCheck> logger) : BackgroundService
{
    public const string CheckKey = "updates.check";
    public const string RepositoryKey = "updates.repository";
    public const string DefaultRepository = "erSitzt/backdafuckup";

    /// <summary>How often a release build looks on its own.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    /// <summary>The first look after a start waits this long, so a start is not slowed down.</summary>
    public static readonly TimeSpan FirstDelay = TimeSpan.FromMinutes(2);

    private static readonly MarkdownPipeline Notes = new MarkdownPipelineBuilder().UsePipeTables().UseAutoLinks().DisableHtml().Build();

    private readonly Lock _lock = new();
    private string? _repositoryChecked;
    private PublishedRelease? _latest;
    private DateTimeOffset? _checkedUtc;
    private DateTimeOffset? _attemptUtc;
    private string? _error;

    public async Task<UpdateSettingsDto> SettingsAsync(CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var stored = await db.Settings.AsNoTracking().Where(s => s.Key == CheckKey || s.Key == RepositoryKey).ToDictionaryAsync(s => s.Key, s => s.Value, cancellationToken).ConfigureAwait(false);
        return new UpdateSettingsDto(
            !string.Equals(stored.GetValueOrDefault(CheckKey), "off", StringComparison.OrdinalIgnoreCase),
            stored.GetValueOrDefault(RepositoryKey) is { Length: > 0 } repository ? repository : DefaultRepository);
    }

    /// <summary>Stores the settings; throws <see cref="ArgumentException"/> for a repository that is not owner/name.</summary>
    public async Task<UpdateSettingsDto> SetSettingsAsync(UpdateSettingsDto settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var repository = string.IsNullOrWhiteSpace(settings.Repository) ? DefaultRepository : settings.Repository.Trim();
        if (!RepositoryName().IsMatch(repository))
        {
            throw new ArgumentException($"{repository}: give the GitHub repository as owner/name, for example {DefaultRepository}.", nameof(settings));
        }

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        foreach (var (key, value) in new[] { (CheckKey, settings.Check ? "on" : "off"), (RepositoryKey, repository) })
        {
            if (await db.Settings.FirstOrDefaultAsync(s => s.Key == key, cancellationToken).ConfigureAwait(false) is { } stored)
            {
                stored.Value = value;
            }
            else
            {
                db.Settings.Add(new AppSetting { Key = key, Value = value });
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        lock (_lock)
        {
            // Another repository's release says nothing about this one.
            if (!string.Equals(repository, _repositoryChecked, StringComparison.OrdinalIgnoreCase))
            {
                (_latest, _checkedUtc, _attemptUtc, _error) = (null, null, null, null);
            }
        }

        return new UpdateSettingsDto(settings.Check, repository);
    }

    public async Task<UpdateStatusDto> StatusAsync(CancellationToken cancellationToken)
    {
        var settings = await SettingsAsync(cancellationToken).ConfigureAwait(false);
        lock (_lock)
        {
            var latest = _latest;
            var newer = product.Release && latest is not null && SemVer.Compare(latest.Version, product.Version) > 0;
            return new UpdateStatusDto(
                product.Version,
                !product.Release,
                settings.Check,
                settings.Repository,
                latest?.Version,
                latest?.Name,
                latest?.PublishedUtc,
                latest?.Url,
                latest?.Notes is { Length: > 0 } notes ? NotesHtml(notes) : null,
                newer,
                _checkedUtc,
                _error);
        }
    }

    /// <summary>
    /// Looks for the newest release: always when <paramref name="force"/> ("Check now"), otherwise only a release build
    /// with the setting on, at most every <see cref="Interval"/>.
    /// </summary>
    public async Task<UpdateStatusDto> CheckAsync(bool force, CancellationToken cancellationToken)
    {
        var settings = await SettingsAsync(cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        bool due;
        lock (_lock)
        {
            due = force || (product.Release && settings.Check && (_attemptUtc is not { } attempt || now - attempt >= Interval));
            if (due)
            {
                _attemptUtc = now;
            }
        }

        if (due)
        {
            PublishedRelease? latest = null;
            string? error = null;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                latest = await source.LatestAsync(settings.Repository, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                error = $"api.github.com did not answer within 15 seconds (repository {settings.Repository}).";
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or JsonException)
            {
                error = ex is HttpRequestException { StatusCode: null } http ? $"api.github.com cannot be reached: {Unreachable(http)}" : ex.Message;
            }

            lock (_lock)
            {
                _repositoryChecked = settings.Repository;
                if (error is null)
                {
                    (_latest, _checkedUtc, _error) = (latest, now, null);
                }
                else
                {
                    _error = error;
                }
            }

            if (error is not null)
            {
                logger.LogWarning("The update check of {Repository} failed: {Error}", settings.Repository, error);
            }
            else if (latest is not null && product.Release && SemVer.Compare(latest.Version, product.Version) > 0)
            {
                logger.LogInformation("backdafuckup {Latest} is published ({Url}); this server runs {Running}.", latest.Version, latest.Url, product.Version);
            }
        }

        return await StatusAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The release notes as HTML for every console user. Raw HTML is left out, and so are links other than http(s) and
    /// mailto (a "javascript:" link would run in the console); pictures become links, so the console loads nothing from
    /// elsewhere. An administrator can point the check at any repository, so its notes are not trusted.
    /// </summary>
    // "The SSL connection could not be established, see inner exception." says nothing; the inner exception says why.
    internal static string Unreachable(HttpRequestException ex) => ex.InnerException is AuthenticationException tls
        ? $"{tls.Message} If a proxy inspects HTTPS here, this server needs its root certificate among the trusted root certificates of the computer."
        : ex.Message;

    internal static string NotesHtml(string markdown)
    {
        var document = Markdown.Parse(markdown, Notes);
        foreach (var link in document.Descendants<LinkInline>())
        {
            link.IsImage = false;
            if (!SafeLink(link.Url))
            {
                link.Url = string.Empty;
            }
        }

        foreach (var link in document.Descendants<AutolinkInline>().Where(l => !SafeLink(l.Url)).ToList())
        {
            link.ReplaceBy(new LiteralInline(link.Url));
        }

        return document.ToHtml(Notes);
    }

    private static bool SafeLink(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeMailto);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!product.Release)
        {
            // A development build does not look on its own; "Check now" still works.
            return;
        }

        try
        {
            await Task.Delay(FirstDelay, time, stoppingToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(30), time);
            do
            {
                try
                {
                    await CheckAsync(force: false, stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "The update check failed.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})/[A-Za-z0-9._-]{1,100}$")]
    private static partial Regex RepositoryName();
}
