using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Backdafuckup.Contracts;
using Markdig;
using Markdig.Extensions.AutoIdentifiers;
using Markdig.Renderers;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Backdafuckup.Server.Help;

/// <summary>
/// The user manual (<c>docs/manual</c>, embedded in the server): chapters, page help, glossary and tour, per language with
/// English where a translation is missing (spec 2026-11-29-1617). The files are written by us; raw HTML is not rendered.
/// </summary>
public sealed class ManualLibrary
{
    public const string DefaultLanguage = "en";

    /// <summary>The prefix of the embedded files' resource names.</summary>
    internal const string ResourcePrefix = "manual/";

    /// <summary>The folder of the pictures, shared by all languages; chapters link them as <c>images/name.png</c>.</summary>
    public const string ImagesFolder = "images/";

    private readonly Dictionary<string, Dictionary<string, string>> _languages = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Lazy<ManualContent>> _contents = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, byte[]> _images = new(StringComparer.Ordinal);

    /// <param name="files">Paths relative to the manual's folder (<c>index.md</c>, <c>pages/jobs.md</c>, <c>de/index.md</c>) and their text.</param>
    /// <param name="images">The pictures of <see cref="ImagesFolder"/> by file name (<c>home.png</c>) and their bytes.</param>
    public ManualLibrary(IEnumerable<KeyValuePair<string, string>> files, IEnumerable<KeyValuePair<string, byte[]>>? images = null)
    {
        ArgumentNullException.ThrowIfNull(files);
        foreach (var (name, bytes) in images ?? [])
        {
            _images[name] = bytes;
        }

        foreach (var (path, text) in files)
        {
            var normalized = path.Replace('\\', '/').TrimStart('/');
            var (language, relative) = SplitLanguage(normalized);
            if (!_languages.TryGetValue(language, out var map))
            {
                _languages[language] = map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }

            map[relative] = text;
        }

        if (!_languages.ContainsKey(DefaultLanguage))
        {
            _languages[DefaultLanguage] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>The manual embedded in <paramref name="assembly"/> (the server's, by default).</summary>
    public static ManualLibrary FromAssembly(Assembly? assembly = null)
    {
        assembly ??= typeof(ManualLibrary).Assembly;
        var files = new List<KeyValuePair<string, string>>();
        var images = new List<KeyValuePair<string, byte[]>>();
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal)))
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            var relative = name[ResourcePrefix.Length..];
            if (relative.StartsWith(ImagesFolder, StringComparison.Ordinal))
            {
                using var bytes = new MemoryStream();
                stream.CopyTo(bytes);
                images.Add(new(relative[ImagesFolder.Length..], bytes.ToArray()));
                continue;
            }

            using var reader = new StreamReader(stream, Encoding.UTF8);
            files.Add(new(relative, reader.ReadToEnd()));
        }

        return new ManualLibrary(files, images);
    }

    /// <summary>The file names of the pictures.</summary>
    public IReadOnlyCollection<string> ImageNames => _images.Keys;

    /// <summary>A picture by its file name (<c>home.png</c>); null for any other name.</summary>
    public byte[]? Image(string name) => _images.GetValueOrDefault(name);

    /// <summary>Where the console fetches a picture.</summary>
    public static string ImageAddress(string name) => "/api/help/images/" + name;

    /// <summary>The languages the manual has (English always).</summary>
    public IReadOnlyList<string> Languages => [.. _languages.Keys.Order(StringComparer.Ordinal)];

    /// <summary>The manual's languages, each named in itself, English first.</summary>
    public IReadOnlyList<HelpLanguageOptionDto> LanguageOptions =>
        [.. Languages.OrderBy(l => l == DefaultLanguage ? 0 : 1).ThenBy(l => l, StringComparer.Ordinal).Select(l => new HelpLanguageOptionDto(l, NativeName(l)))];

    /// <summary>A language's name in itself; the code for one without a name here.</summary>
    public static string NativeName(string language) => language switch
    {
        "en" => "English",
        "de" => "Deutsch",
        _ => language,
    };

    /// <summary>The manual in <paramref name="language"/> (two letters, or a culture such as de-DE), English where a file is not translated.</summary>
    public ManualContent For(string? language)
    {
        var chosen = Choose(language);
        return _contents.GetOrAdd(chosen, l => new Lazy<ManualContent>(() => Build(l))).Value;
    }

    private string Choose(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return DefaultLanguage;
        }

        var twoLetters = language.Split('-', '_')[0];
        return _languages.ContainsKey(language) ? language : _languages.ContainsKey(twoLetters) ? twoLetters : DefaultLanguage;
    }

    private ManualContent Build(string language)
    {
        var files = new Dictionary<string, string>(_languages[DefaultLanguage], StringComparer.OrdinalIgnoreCase);
        if (!language.Equals(DefaultLanguage, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var (path, text) in _languages[language])
            {
                files[path] = text;
            }
        }

        return new ManualContent(language, files, _images.Keys.ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>A first folder of two letters (or xx-YY) is a language; everything else is English.</summary>
    private static (string Language, string Relative) SplitLanguage(string path)
    {
        var slash = path.IndexOf('/', StringComparison.Ordinal);
        if (slash > 0)
        {
            var first = path[..slash];
            if (first.Length == 2 || (first.Length == 5 && first[2] == '-'))
            {
                return (first, path[(slash + 1)..]);
            }
        }

        return (DefaultLanguage, path);
    }
}

/// <summary>The manual in one language, parsed and rendered once.</summary>
public sealed partial class ManualContent
{
    public const string IndexSlug = "index";
    public const string GlossarySlug = "glossary";
    public const string TourFile = "tour.md";
    public const string PagesFolder = "pages/";

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .UseAlertBlocks()
        .UseAutoIdentifiers(AutoIdentifierOptions.GitHub)
        .UseAutoLinks()
        .UseTaskLists()
        .DisableHtml()
        .Build();

    private readonly Dictionary<string, ChapterEntry> _chapters = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Source, string Slug, string? Anchor)> _references = [];
    private readonly List<string> _problems = [];
    private readonly List<SearchSection> _sections = [];
    private readonly IReadOnlySet<string> _images;
    private readonly HashSet<string> _usedImages = new(StringComparer.Ordinal);

    internal ManualContent(string language, IReadOnlyDictionary<string, string> files, IReadOnlySet<string>? images = null)
    {
        Language = language;
        _images = images ?? new HashSet<string>();
        var pages = new List<(string Path, FrontMatter Front, MarkdownDocument Doc, string? Title)>();
        HelpTourStepDto[] tour = [];
        foreach (var (path, text) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            if (!path.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var (front, body) = FrontMatter.Split(text);
            var doc = Markdown.Parse(body, Pipeline);
            ExplicitIds(doc);
            Rewrite(doc, path);
            var title = TakeTitle(doc);
            if (path.StartsWith(PagesFolder, StringComparison.OrdinalIgnoreCase))
            {
                pages.Add((path, front, doc, title));
            }
            else if (path.Equals(TourFile, StringComparison.OrdinalIgnoreCase))
            {
                tour = [.. Sections(doc, 2).Select(s => new HelpTourStepDto(s.Id, s.Title, Plain(s.Blocks)))];
            }
            else if (!path.Contains('/', StringComparison.Ordinal))
            {
                AddChapter(path, front, doc, title);
            }
            else
            {
                _problems.Add($"{path}: not a chapter (only pages/ may have subfolders).");
            }
        }

        Index = _chapters.TryGetValue(IndexSlug, out var index) ? index.Info : new HelpChapterInfoDto(IndexSlug, "Manual", [HelpAudiences.Everyone], HelpGroups.Start, 0, []);
        Chapters = [.. _chapters.Values.Where(c => c.Info.Slug != IndexSlug).Select(c => c.Info)
            .OrderBy(c => GroupOrder(c.Group)).ThenBy(c => c.Order).ThenBy(c => c.Title, StringComparer.Ordinal)];
        Glossary = _chapters.TryGetValue(GlossarySlug, out var glossary)
            ? [.. Sections(glossary.Doc, 2).Select(s => new HelpTermDto(s.Id, s.Title, s.Blocks.OfType<ParagraphBlock>().Select(p => Plain([p])).FirstOrDefault() ?? "", Render(s.Blocks)))]
            : [];
        Tour = tour;
        Pages = [.. pages.Select(p => Page(p.Path, p.Front, p.Doc, p.Title))];
        Check();
    }

    public string Language { get; }

    public HelpChapterInfoDto Index { get; }

    /// <summary>The chapters without the start page, in table-of-contents order.</summary>
    public IReadOnlyList<HelpChapterInfoDto> Chapters { get; }

    public IReadOnlyList<HelpPageTopicDto> Pages { get; }

    public IReadOnlyList<HelpTermDto> Glossary { get; }

    public IReadOnlyList<HelpTourStepDto> Tour { get; }

    /// <summary>The pictures the chapters show (file names).</summary>
    public IReadOnlyCollection<string> UsedImages => _usedImages;

    /// <summary>What is wrong with the files: links and anchors that do not resolve, missing front matter. Empty when all is well (a test checks it).</summary>
    public IReadOnlyList<string> Problems => _problems;

    public HelpBundleDto Bundle => new(Language, Index, Chapters, Pages, Glossary, Tour);

    /// <summary>Whether <paramref name="slug"/> (and <paramref name="anchor"/>, when given) exists.</summary>
    public bool Resolves(string slug, string? anchor) =>
        _chapters.TryGetValue(slug, out var chapter) && (string.IsNullOrEmpty(anchor) || chapter.Ids.Contains(anchor));

    /// <summary>A chapter, or only its section <paramref name="section"/> (the heading and what follows up to the next heading of its level).</summary>
    public HelpChapterDto? Chapter(string slug, string? section = null)
    {
        if (!_chapters.TryGetValue(slug, out var chapter))
        {
            return null;
        }

        var info = chapter.Info;
        if (string.IsNullOrEmpty(section))
        {
            return new HelpChapterDto(info.Slug, info.Title, info.Audience, info.Group, chapter.Html, info.Headings, null);
        }

        var blocks = chapter.Doc.ToList();
        var start = blocks.FindIndex(b => b is HeadingBlock h && h.GetAttributes().Id == section);
        if (start < 0)
        {
            return null;
        }

        var level = ((HeadingBlock)blocks[start]).Level;
        var end = blocks.FindIndex(start + 1, b => b is HeadingBlock h && h.Level <= level);
        var slice = blocks.Skip(start).Take((end < 0 ? blocks.Count : end) - start);
        return new HelpChapterDto(info.Slug, info.Title, info.Audience, info.Group, Render(slice), info.Headings, section);
    }

    /// <summary>The sections (and glossary entries) that contain every word of <paramref name="query"/>, the best first.</summary>
    public IReadOnlyList<HelpSearchHitDto> Search(string? query, int max = 20)
    {
        var words = Words(query ?? "");
        if (words.Count == 0)
        {
            return [];
        }

        var hits = new List<(SearchSection Section, int Score)>();
        foreach (var section in _sections)
        {
            var score = 0;
            var all = true;
            foreach (var word in words)
            {
                var inTitle = section.TitleLower.Contains(word, StringComparison.Ordinal);
                var inText = Count(section.TextLower, word);
                var inChapter = section.ChapterLower.Contains(word, StringComparison.Ordinal);
                if (!inTitle && inText == 0 && !inChapter)
                {
                    all = false;
                    break;
                }

                score += (inTitle ? 10 : 0) + Math.Min(inText, 5) + (inChapter ? 3 : 0);
            }

            if (all)
            {
                hits.Add((section, score));
            }
        }

        return [.. hits.OrderByDescending(h => h.Score).ThenBy(h => h.Section.ChapterTitle, StringComparer.Ordinal).Take(max)
            .Select(h => new HelpSearchHitDto(h.Section.Slug, h.Section.ChapterTitle, h.Section.Anchor, h.Section.Title, Snippet(h.Section.Text, words)))];
    }

    private void AddChapter(string path, FrontMatter front, MarkdownDocument doc, string? title)
    {
        var slug = path[..^3];
        if (title is null)
        {
            _problems.Add($"{path}: has no title (a '# Title' heading at the top).");
        }

        var audience = front.List("audience");
        if (slug != IndexSlug)
        {
            if (audience.Count == 0)
            {
                _problems.Add($"{path}: front matter names no audience.");
            }

            foreach (var a in audience.Where(a => !HelpAudiences.Ascending.Contains(a)))
            {
                _problems.Add($"{path}: unknown audience '{a}' (one of {string.Join(", ", HelpAudiences.Ascending)}).");
            }

            if (!HelpGroups.All.Contains(front.Value("group") ?? ""))
            {
                _problems.Add($"{path}: front matter group '{front.Value("group")}' is not one of {string.Join(", ", HelpGroups.All)}.");
            }
        }

        var headings = doc.Descendants<HeadingBlock>().Select(h => new HelpHeadingDto(h.GetAttributes().Id ?? "", Plain(h.Inline), h.Level)).ToList();
        var order = int.TryParse(front.Value("order"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var o) ? o : 100;
        var info = new HelpChapterInfoDto(slug, title ?? slug, audience.Count == 0 ? [HelpAudiences.Everyone] : audience,
            front.Value("group") ?? HelpGroups.Start, order, [.. headings.Where(h => h.Level is 2 or 3)]);
        var chapter = new ChapterEntry(info, doc, Render(doc), [.. headings.Select(h => h.Id)]);
        _chapters[slug] = chapter;

        // Search: the text before the first heading under the chapter's title, then each section of level 2 and 3.
        var current = new SearchSection(slug, info.Title, null, info.Title);
        foreach (var block in doc)
        {
            if (block is HeadingBlock { Level: 2 or 3 } heading)
            {
                _sections.Add(current);
                current = new SearchSection(slug, info.Title, heading.GetAttributes().Id, Plain(heading.Inline));
            }
            else
            {
                current.Append(Plain([block]));
            }
        }

        _sections.Add(current);
    }

    private HelpPageTopicDto Page(string path, FrontMatter front, MarkdownDocument doc, string? title)
    {
        var key = path[PagesFolder.Length..^3];
        var routes = front.List("routes");
        if (routes.Count == 0)
        {
            _problems.Add($"{path}: front matter names no routes.");
        }

        var manual = front.Value("manual");
        if (manual is not null)
        {
            var (slug, anchor) = SplitTarget(manual);
            _references.Add((path, slug, anchor));
        }

        var blocks = doc.ToList();
        var firstSection = blocks.FindIndex(b => b is HeadingBlock { Level: 2 });
        var intro = Render(firstSection < 0 ? blocks : blocks.Take(firstSection));
        var tips = new List<HelpTipsDto>();
        foreach (var section in Sections(doc, 2))
        {
            if (HelpAudiences.FromId(section.Id) is not { } audience)
            {
                _problems.Add($"{path}: section '{section.Title}' is not an audience (Everyone, SQL publisher, Restore operator, Operator, Administrator); its id is '{section.Id}', and a translation keeps the English one with {{#id}}.");
                continue;
            }

            var items = new List<string>();
            foreach (var block in section.Blocks)
            {
                if (block is ListBlock list)
                {
                    items.AddRange(list.OfType<ListItemBlock>().Select(RenderInline));
                }
                else
                {
                    items.Add(Render([block]));
                }
            }

            tips.Add(new HelpTipsDto(audience, items));
        }

        return new HelpPageTopicDto(key, title ?? key, routes, intro,
            [.. tips.OrderBy(t => HelpAudiences.Ascending.ToList().IndexOf(t.Audience))], manual);
    }

    private void Check()
    {
        foreach (var (source, slug, anchor) in _references)
        {
            if (!_chapters.ContainsKey(slug))
            {
                _problems.Add($"{source}: links to '{slug}{(anchor is null ? "" : "#" + anchor)}', which is no chapter.");
            }
            else if (!Resolves(slug, anchor))
            {
                _problems.Add($"{source}: links to '{slug}#{anchor}', which is no heading of that chapter.");
            }
        }

        var routes = Pages.SelectMany(p => p.Routes.Select(r => (Route: r, p.Key))).GroupBy(r => r.Route, StringComparer.OrdinalIgnoreCase);
        foreach (var twice in routes.Where(g => g.Count() > 1))
        {
            _problems.Add($"pages: route '{twice.Key}' has help in {string.Join(" and ", twice.Select(t => t.Key))}.");
        }
    }

    /// <summary>
    /// Links between files become console addresses (<c>backup-jobs.md#run</c> → <c>/help/backup-jobs#run</c>) and are
    /// remembered for the check; links to other sites open in a new tab.
    /// </summary>
    private void Rewrite(MarkdownDocument doc, string path)
    {
        var folder = path.Contains('/', StringComparison.Ordinal) ? path[..path.LastIndexOf('/')] : "";
        var self = path.StartsWith(PagesFolder, StringComparison.OrdinalIgnoreCase) || path.Equals(TourFile, StringComparison.OrdinalIgnoreCase) ? null : path[..^3];
        foreach (var link in doc.Descendants<LinkInline>())
        {
            var url = link.Url;
            if (string.IsNullOrEmpty(url))
            {
                continue;
            }

            if (Uri.TryCreate(url, UriKind.Absolute, out var absolute) && absolute.Scheme is "http" or "https" or "mailto")
            {
                if (absolute.Scheme != "mailto")
                {
                    link.GetAttributes().AddProperty("target", "_blank");
                    link.GetAttributes().AddProperty("rel", "noopener noreferrer");
                }

                continue;
            }

            if (link.IsImage)
            {
                // A picture of the images folder (example screens of the demo instance), shown by the console from the server.
                var picture = Normalize(folder.Length == 0 ? url : folder + "/" + url);
                var name = picture is not null && picture.StartsWith(ManualLibrary.ImagesFolder, StringComparison.Ordinal) ? picture[ManualLibrary.ImagesFolder.Length..] : null;
                if (name is null || name.Contains('/', StringComparison.Ordinal) || !_images.Contains(name))
                {
                    _problems.Add($"{path}: image '{url}' is not a picture in {ManualLibrary.ImagesFolder}.");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(string.Concat(link.Descendants<LiteralInline>().Select(l => l.Content.ToString()))))
                {
                    _problems.Add($"{path}: image '{url}' has no alt text (say in the brackets what it shows).");
                }

                _usedImages.Add(name);
                link.Url = ManualLibrary.ImageAddress(name);
                continue;
            }

            var hash = url.IndexOf('#', StringComparison.Ordinal);
            var file = hash < 0 ? url : url[..hash];
            var anchor = hash < 0 ? null : url[(hash + 1)..];
            string slug;
            if (file.Length == 0)
            {
                if (self is null)
                {
                    _problems.Add($"{path}: link '{url}' needs a chapter (page help and tour have no headings to link to).");
                    continue;
                }

                slug = self;
            }
            else if (!file.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            {
                _problems.Add($"{path}: link '{url}' is neither a chapter nor a web address.");
                continue;
            }
            else
            {
                var resolved = Normalize(folder.Length == 0 ? file : folder + "/" + file);
                if (resolved is null || resolved.Contains('/', StringComparison.Ordinal))
                {
                    _problems.Add($"{path}: link '{url}' does not point at a chapter.");
                    continue;
                }

                slug = resolved[..^3];
            }

            _references.Add((path, slug, string.IsNullOrEmpty(anchor) ? null : anchor));
            link.Url = Address(slug, anchor);
        }
    }

    /// <summary>The console address of a chapter section.</summary>
    public static string Address(string slug, string? anchor) =>
        (slug.Equals(IndexSlug, StringComparison.OrdinalIgnoreCase) ? "/help" : "/help/" + slug) + (string.IsNullOrEmpty(anchor) ? "" : "#" + anchor);

    /// <summary><c>chapter</c> or <c>chapter#anchor</c>.</summary>
    public static (string Slug, string? Anchor) SplitTarget(string target)
    {
        var hash = target.IndexOf('#', StringComparison.Ordinal);
        return hash < 0 ? (target, null) : (target[..hash], target[(hash + 1)..]);
    }

    private static string? Normalize(string path)
    {
        var parts = new List<string>();
        foreach (var part in path.Split('/'))
        {
            if (part is "" or ".")
            {
                continue;
            }

            if (part == "..")
            {
                if (parts.Count == 0)
                {
                    return null;
                }

                parts.RemoveAt(parts.Count - 1);
            }
            else
            {
                parts.Add(part);
            }
        }

        return string.Join('/', parts);
    }

    /// <summary>
    /// A heading that ends with <c>{#id}</c> gets that id instead of the one made from its text, and the mark is taken out
    /// of its text. Translations keep the English ids this way, so links, glossary terms and tour stops still find them.
    /// Only an id is taken (no other attributes, unlike Markdig's generic attributes).
    /// </summary>
    private static void ExplicitIds(MarkdownDocument doc)
    {
        foreach (var heading in doc.Descendants<HeadingBlock>())
        {
            if (heading.Inline?.LastChild is not LiteralInline literal || ExplicitId().Match(literal.Content.ToString()) is not { Success: true } mark)
            {
                continue;
            }

            var text = literal.Content.ToString()[..mark.Index];
            if (text.Length == 0)
            {
                literal.Remove();
            }
            else
            {
                literal.Content = new Markdig.Helpers.StringSlice(text);
            }

            heading.GetAttributes().Id = mark.Groups[1].Value;
        }
    }

    [GeneratedRegex(@"\s*\{#([a-z0-9_][a-z0-9_-]*)\}\s*$")]
    private static partial Regex ExplicitId();

    /// <summary>The first level-1 heading's text; it is taken out of the document (the console shows the title itself).</summary>
    private static string? TakeTitle(MarkdownDocument doc)
    {
        if (doc.FirstOrDefault(b => b is HeadingBlock { Level: 1 }) is not HeadingBlock heading)
        {
            return null;
        }

        doc.Remove(heading);
        return Plain(heading.Inline);
    }

    /// <summary>The headings of <paramref name="level"/> with the blocks up to the next one of that level or higher.</summary>
    private static List<(string Id, string Title, List<Block> Blocks)> Sections(MarkdownDocument doc, int level)
    {
        var result = new List<(string, string, List<Block>)>();
        List<Block>? current = null;
        foreach (var block in doc)
        {
            if (block is HeadingBlock heading && heading.Level <= level)
            {
                current = null;
                if (heading.Level == level)
                {
                    current = [];
                    result.Add((heading.GetAttributes().Id ?? "", Plain(heading.Inline), current));
                }
            }
            else
            {
                current?.Add(block);
            }
        }

        return result;
    }

    private static string Render(IEnumerable<Block> blocks)
    {
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        var renderer = new HtmlRenderer(writer);
        Pipeline.Setup(renderer);
        foreach (var block in blocks)
        {
            renderer.Render(block);
        }

        writer.Flush();
        return writer.ToString().Trim();
    }

    /// <summary>A list item as inline HTML (its paragraphs without &lt;p&gt;).</summary>
    private static string RenderInline(ListItemBlock item)
    {
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        var renderer = new HtmlRenderer(writer) { ImplicitParagraph = true };
        Pipeline.Setup(renderer);
        renderer.WriteChildren(item);
        writer.Flush();
        return writer.ToString().Trim();
    }

    private static string Plain(IEnumerable<Block> blocks)
    {
        var text = new StringBuilder();
        foreach (var block in blocks)
        {
            AppendPlain(block, text);
        }

        return Collapse(text.ToString());
    }

    private static void AppendPlain(Block block, StringBuilder text)
    {
        switch (block)
        {
            case LeafBlock { Inline: { } inline }:
                text.Append(Plain(inline)).Append(' ');
                break;
            case LeafBlock leaf:
                text.Append(leaf.Lines.ToString()).Append(' ');
                break;
            case ContainerBlock container:
                foreach (var child in container)
                {
                    AppendPlain(child, text);
                }

                break;
        }
    }

    private static string Plain(ContainerInline? inline)
    {
        if (inline is null)
        {
            return "";
        }

        var text = new StringBuilder();
        foreach (var child in inline)
        {
            switch (child)
            {
                case LiteralInline literal:
                    text.Append(literal.Content.ToString());
                    break;
                case CodeInline code:
                    text.Append(code.Content);
                    break;
                case LineBreakInline:
                    text.Append(' ');
                    break;
                case ContainerInline container:
                    text.Append(Plain(container));
                    break;
            }
        }

        return Collapse(text.ToString());
    }

    private static string Collapse(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static List<string> Words(string query)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        foreach (var c in query.ToLowerInvariant().Append(' '))
        {
            if (char.IsLetterOrDigit(c))
            {
                word.Append(c);
            }
            else if (word.Length > 0)
            {
                if (word.Length >= 2 && !words.Contains(word.ToString()))
                {
                    words.Add(word.ToString());
                }

                word.Clear();
            }
        }

        return words;
    }

    private static int Count(string text, string word)
    {
        var count = 0;
        for (var i = text.IndexOf(word, StringComparison.Ordinal); i >= 0; i = text.IndexOf(word, i + word.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    private static string Snippet(string text, IReadOnlyList<string> words)
    {
        var lower = text.ToLowerInvariant();
        var at = words.Select(w => lower.IndexOf(w, StringComparison.Ordinal)).Where(i => i >= 0).DefaultIfEmpty(0).Min();
        var start = Math.Max(0, at - 60);
        if (start > 0)
        {
            var space = text.IndexOf(' ', start);
            start = space >= 0 && space < at ? space + 1 : start;
        }

        var end = Math.Min(text.Length, start + 200);
        if (end < text.Length)
        {
            var space = text.LastIndexOf(' ', end);
            end = space > at ? space : end;
        }

        return (start > 0 ? "…" : "") + text[start..end] + (end < text.Length ? "…" : "");
    }

    private static int GroupOrder(string group) => HelpGroups.All.ToList() is var all && all.IndexOf(group) is >= 0 and var i ? i : all.Count;

    private sealed record ChapterEntry(HelpChapterInfoDto Info, MarkdownDocument Doc, string Html, HashSet<string> Ids);

    private sealed class SearchSection(string slug, string chapterTitle, string? anchor, string title)
    {
        private readonly StringBuilder _text = new();
        private string? _textLower;

        public string Slug { get; } = slug;

        public string ChapterTitle { get; } = chapterTitle;

        public string ChapterLower { get; } = chapterTitle.ToLowerInvariant();

        public string? Anchor { get; } = anchor;

        public string Title { get; } = title;

        public string TitleLower { get; } = title.ToLowerInvariant();

        public string Text => _text.ToString().Trim();

        public string TextLower => _textLower ??= Text.ToLowerInvariant();

        public void Append(string text) => _text.Append(text).Append(' ');
    }
}

/// <summary>The front matter of a manual file: <c>key: value</c> lines between two <c>---</c> lines; lists are written <c>[a, b]</c>.</summary>
internal sealed class FrontMatter
{
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

    public static (FrontMatter Front, string Body) Split(string text)
    {
        var front = new FrontMatter();
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!normalized.StartsWith("---\n", StringComparison.Ordinal))
        {
            return (front, normalized);
        }

        var end = normalized.IndexOf("\n---\n", 3, StringComparison.Ordinal);
        if (end < 0)
        {
            return (front, normalized);
        }

        foreach (var line in normalized[4..end].Split('\n'))
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0)
            {
                front._values[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            }
        }

        return (front, normalized[(end + 5)..]);
    }

    public string? Value(string key) => _values.TryGetValue(key, out var value) && value.Length > 0 ? value : null;

    public IReadOnlyList<string> List(string key)
    {
        if (Value(key) is not { } value)
        {
            return [];
        }

        var inner = value.StartsWith('[') && value.EndsWith(']') ? value[1..^1] : value;
        return [.. inner.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
    }
}
