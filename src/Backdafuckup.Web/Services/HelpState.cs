using Backdafuckup.Contracts;

namespace Backdafuckup.Web.Services;

/// <summary>What the help drawer shows.</summary>
public enum HelpView
{
    /// <summary>The help of the page that is open.</summary>
    Page,

    /// <summary>A section (or the whole) of a manual chapter.</summary>
    Section,

    /// <summary>A glossary entry.</summary>
    Term,

    /// <summary>Search hits in the manual.</summary>
    Search,
}

/// <summary>
/// The console's help (spec 2026-11-29-1617): the manual's bundle (table of contents, page help, glossary, tour), loaded
/// once, and the state of the help drawer. Components open it at a page's help, a manual section or a glossary term.
/// </summary>
public sealed class HelpState(ApiClient api, AuthState auth)
{
    private readonly Dictionary<string, HelpChapterDto> _chapters = new(StringComparer.Ordinal);
    private Task<HelpBundleDto?>? _loading;
    private HelpLanguageDto? _language;

    public event Action? Changed;

    /// <summary>Someone asked for the guided tour (the layout starts it).</summary>
    public event Action? TourRequested;

    public HelpBundleDto? Bundle { get; private set; }

    public bool Open { get; private set; }

    public HelpView View { get; private set; } = HelpView.Page;

    /// <summary>The section the drawer shows: <c>chapter</c> or <c>chapter#anchor</c>.</summary>
    public string? Target { get; private set; }

    /// <summary>The glossary entry the drawer shows.</summary>
    public string? TermId { get; private set; }

    /// <summary>The search the drawer shows.</summary>
    public string? Query { get; private set; }

    /// <summary>The language the user reads the manual in (their setting under Your Account); English until it is known.</summary>
    public string Language => _language?.Language ?? "en";

    /// <summary>The manual's languages, each named in itself; empty until the bundle is loaded.</summary>
    public IReadOnlyList<HelpLanguageOptionDto> Languages => _language?.Languages ?? [];

    /// <summary>The bundle, fetched once (again after a failure).</summary>
    public Task<HelpBundleDto?> LoadAsync()
    {
        if (Bundle is not null)
        {
            return Task.FromResult<HelpBundleDto?>(Bundle);
        }

        return _loading ??= FetchAsync();
    }

    private async Task<HelpBundleDto?> FetchAsync()
    {
        try
        {
            if (_language is null)
            {
                try
                {
                    _language = await api.GetAsync<HelpLanguageDto>("api/help/language");
                }
                catch (ApiException)
                {
                    // An older server or no user behind the request: the manual in English.
                    _language = new HelpLanguageDto("en", []);
                }
            }

            Bundle = await api.GetAsync<HelpBundleDto>($"api/help/bundle?lang={Uri.EscapeDataString(Language)}");
            Changed?.Invoke();
            return Bundle;
        }
        catch (ApiException)
        {
            _loading = null;
            return null;
        }
    }

    /// <summary>
    /// Saves the language the user reads the manual in and loads the manual in it; the chapters read so far are fetched
    /// again. Throws when the server refuses it.
    /// </summary>
    public async Task SetLanguageAsync(string language)
    {
        _language = await api.PutAsync<HelpLanguageDto>("api/help/language", new HelpLanguageDto(language));
        Bundle = null;
        _loading = null;
        _chapters.Clear();
        await LoadAsync();
        Changed?.Invoke();
    }

    /// <summary>Opens the drawer at the open page's help; closes it when it shows that already.</summary>
    public void Toggle()
    {
        if (Open && View == HelpView.Page)
        {
            Close();
        }
        else
        {
            ShowPage();
        }
    }

    public void ShowPage() => Show(HelpView.Page);

    /// <summary>Opens the drawer at a manual section: <c>chapter</c>, <c>chapter#anchor</c>, or a console address <c>/help/chapter#anchor</c>.</summary>
    public void ShowSection(string target)
    {
        Target = Normalize(target);
        Show(HelpView.Section);
    }

    public void ShowTerm(string id)
    {
        TermId = id;
        Show(HelpView.Term);
    }

    public void ShowSearch(string query)
    {
        Query = query;
        Show(HelpView.Search);
    }

    /// <summary>Closes the drawer and starts the guided tour.</summary>
    public void RequestTour()
    {
        Open = false;
        Changed?.Invoke();
        TourRequested?.Invoke();
    }

    /// <summary>
    /// The tour's stops for the script: the first and the last stop are shown in the middle, every other one points at the
    /// element with its <c>data-tour</c> value (and is skipped when that element is not visible).
    /// </summary>
    public IReadOnlyList<TourStop> TourStops()
    {
        var steps = Bundle?.Tour ?? [];
        return [.. steps.Select((s, i) => new TourStop(i == 0 || i == steps.Count - 1 ? null : $"[data-tour=\"{s.Id}\"]", s.Title, s.Text))];
    }

    public void Close()
    {
        Open = false;
        Changed?.Invoke();
    }

    /// <summary>The drawer follows navigation: a new page shows its own help.</summary>
    public void Navigated()
    {
        if (Open && View != HelpView.Page)
        {
            View = HelpView.Page;
            Changed?.Invoke();
        }
    }

    private void Show(HelpView view)
    {
        View = view;
        Open = true;
        Changed?.Invoke();
        _ = LoadAsync();
    }

    /// <summary>The help of the page at <paramref name="path"/> (base-relative, with or without query).</summary>
    public HelpPageTopicDto? TopicFor(string path) => Bundle is null ? null : HelpRoutes.Match(Bundle.Pages, path);

    public HelpTermDto? Term(string id) => Bundle?.Glossary.FirstOrDefault(t => t.Id == id);

    /// <summary>
    /// The audiences the signed-in user reads: Everyone, and each role up to their highest (global or on object groups);
    /// SQL publishing belongs to restore operators and above too.
    /// </summary>
    public IReadOnlySet<string> Audiences
    {
        get
        {
            var set = new HashSet<string>(StringComparer.Ordinal) { HelpAudiences.Everyone };
            bool AtLeast(string role) => auth.Can(role) || auth.HasScopedAtLeast(role);
            if (auth.HasScoped(UserRoles.SqlPublisher) || AtLeast(UserRoles.RestoreOperator))
            {
                set.Add(HelpAudiences.SqlPublisher);
            }

            if (AtLeast(UserRoles.RestoreOperator))
            {
                set.Add(HelpAudiences.RestoreOperator);
            }

            if (AtLeast(UserRoles.Operator))
            {
                set.Add(HelpAudiences.Operator);
            }

            if (auth.Can(UserRoles.Administrator))
            {
                set.Add(HelpAudiences.Administrator);
            }

            return set;
        }
    }

    /// <summary>The tips of <paramref name="topic"/> the signed-in user's roles read, Everyone first.</summary>
    public IReadOnlyList<HelpTipsDto> TipsFor(HelpPageTopicDto topic)
    {
        var audiences = Audiences;
        return [.. topic.Tips.Where(t => audiences.Contains(t.Audience) && t.Html.Count > 0)];
    }

    /// <summary>A chapter or one of its sections (cached).</summary>
    public async Task<HelpChapterDto?> ChapterAsync(string target)
    {
        var normalized = Normalize(target);
        if (_chapters.TryGetValue(normalized, out var cached))
        {
            return cached;
        }

        var hash = normalized.IndexOf('#', StringComparison.Ordinal);
        var slug = hash < 0 ? normalized : normalized[..hash];
        var section = hash < 0 ? null : normalized[(hash + 1)..];
        try
        {
            var chapter = await api.GetAsync<HelpChapterDto>($"api/help/chapters/{Uri.EscapeDataString(slug)}?lang={Uri.EscapeDataString(Language)}"
                                                             + (section is null ? "" : $"&section={Uri.EscapeDataString(section)}"));
            _chapters[normalized] = chapter;
            return chapter;
        }
        catch (ApiException)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<HelpSearchHitDto>> SearchAsync(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        try
        {
            return await api.GetAsync<List<HelpSearchHitDto>>($"api/help/search?q={Uri.EscapeDataString(query)}&lang={Uri.EscapeDataString(Language)}");
        }
        catch (ApiException)
        {
            return [];
        }
    }

    /// <summary>The console address of <c>chapter#anchor</c> (the start page is <c>/help</c>).</summary>
    public static string Address(string target)
    {
        var normalized = Normalize(target);
        var hash = normalized.IndexOf('#', StringComparison.Ordinal);
        var slug = hash < 0 ? normalized : normalized[..hash];
        var anchor = hash < 0 ? "" : normalized[hash..];
        return (slug == "index" ? "/help" : "/help/" + slug) + anchor;
    }

    /// <summary><c>/help/x#y</c>, <c>/help#y</c> and <c>x#y</c> all become <c>x#y</c> (the start page is <c>index</c>).</summary>
    public static string Normalize(string target)
    {
        var value = target.Trim();
        if (value.StartsWith("/help", StringComparison.OrdinalIgnoreCase))
        {
            value = value[5..].TrimStart('/');
            value = value.Length == 0 || value.StartsWith('#') ? "index" + value : value;
        }

        return value;
    }
}

/// <summary>A stop of the guided tour as the script takes it.</summary>
/// <param name="Selector">The element to point at; null for a stop in the middle of the screen.</param>
public sealed record TourStop(string? Selector, string Title, string Text);

/// <summary>Finds the page help whose route templates match a console path.</summary>
public static class HelpRoutes
{
    /// <summary>
    /// The topic with a matching template; literal segments must be equal (ignoring case), <c>{name}</c> takes one segment
    /// (<c>{name:guid}</c> only a GUID). The template with the most literal segments wins.
    /// </summary>
    public static HelpPageTopicDto? Match(IEnumerable<HelpPageTopicDto> topics, string path)
    {
        var segments = Segments(path.Split('?', '#')[0]);
        HelpPageTopicDto? best = null;
        var bestScore = -1;
        foreach (var topic in topics)
        {
            foreach (var route in topic.Routes)
            {
                if (Score(Segments(route), segments) is var score && score > bestScore)
                {
                    best = topic;
                    bestScore = score;
                }
            }
        }

        return best;
    }

    private static string[] Segments(string path) => path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The number of literal segments when <paramref name="template"/> matches, else -1.</summary>
    private static int Score(string[] template, string[] path)
    {
        if (template.Length != path.Length)
        {
            return -1;
        }

        var literals = 0;
        for (var i = 0; i < template.Length; i++)
        {
            var part = template[i];
            if (part.StartsWith('{') && part.EndsWith('}'))
            {
                if (part.EndsWith(":guid}", StringComparison.OrdinalIgnoreCase) && !Guid.TryParse(path[i], out _))
                {
                    return -1;
                }
            }
            else if (part.Equals(path[i], StringComparison.OrdinalIgnoreCase))
            {
                literals++;
            }
            else
            {
                return -1;
            }
        }

        return literals;
    }
}
