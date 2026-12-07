using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Backdafuckup.Server.Help;

namespace Backdafuckup.Server.Tests;

/// <summary>
/// The translations of the manual (<c>docs/manual/&lt;language&gt;/</c>, spec 2026-12-07-1322-german-manual): each file has
/// the structure of its English file (front matter, heading ids, links and pictures) and says which state of the English
/// file it translates, so a change of the English manual fails here until the translation follows.
/// </summary>
public sealed partial class ManualTranslationTests
{
    /// <summary>The front matter key that names the English file's state: the first 12 hex digits of its SHA-256.</summary>
    public const string TranslatedFrom = "translated-from";

    [Fact]
    public void Every_translated_file_has_the_structure_of_its_English_file()
    {
        var library = ManualLibrary.FromAssembly();
        var english = library.For(ManualLibrary.DefaultLanguage);
        foreach (var (language, path, file) in TranslatedFiles())
        {
            var source = Path.Combine(ManualContentTests.ManualFolder, path);
            Assert.True(File.Exists(source), $"docs/manual/{language}/{path} translates docs/manual/{path}, which does not exist.");
            var original = Read(source);
            var translated = Read(file);
            var where = $"docs/manual/{language}/{path}";

            var front = FrontMatterLines(translated).Where(l => !l.StartsWith(TranslatedFrom + ":", StringComparison.Ordinal)).ToList();
            Assert.True(FrontMatterLines(original).SequenceEqual(front),
                $"{where} has other front matter than the English file (apart from {TranslatedFrom}).\nEnglish:    {string.Join(" | ", FrontMatterLines(original))}\nTranslated: {string.Join(" | ", front)}");
            Assert.True(Targets(original).SequenceEqual(Targets(translated)),
                $"{where} links or shows other targets than the English file.\nEnglish:    {string.Join(" ", Targets(original))}\nTranslated: {string.Join(" ", Targets(translated))}");
            Assert.True(HeadingIds(english, path).SequenceEqual(HeadingIds(library.For(language), path)),
                $"{where} has other headings (ids and levels) than the English file; every heading of level 2 and below keeps the English id with {{#id}}.\n"
                + $"English:    {string.Join(" ", HeadingIds(english, path))}\nTranslated: {string.Join(" ", HeadingIds(library.For(language), path))}");
        }
    }

    [Fact]
    public void Every_translation_follows_the_current_state_of_its_English_file()
    {
        var behind = new List<string>();
        foreach (var (language, path, file) in TranslatedFiles())
        {
            var source = Path.Combine(ManualContentTests.ManualFolder, path);
            if (!File.Exists(source))
            {
                continue;
            }

            var now = StateOf(Read(source));
            var recorded = FrontMatterLines(Read(file)).FirstOrDefault(l => l.StartsWith(TranslatedFrom + ":", StringComparison.Ordinal))?[(TranslatedFrom.Length + 1)..].Trim();
            if (recorded != now)
            {
                behind.Add($"docs/manual/{language}/{path}: translates {(recorded is null ? "an unknown state" : recorded)} of docs/manual/{path}, which is now {now}. "
                           + $"Bring the translation up to date, then set '{TranslatedFrom}: {now}' in its front matter.");
            }
        }

        Assert.True(behind.Count == 0, string.Join("\n", behind));
    }

    [Fact]
    public void Every_English_file_has_a_German_translation()
    {
        var german = Path.Combine(ManualContentTests.ManualFolder, "de");
        var missing = Directory.GetFiles(ManualContentTests.ManualFolder, "*.md", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(ManualContentTests.ManualFolder, f).Replace('\\', '/'))
            .Where(p => !LanguageFolder().IsMatch(p.Split('/')[0]))
            .Where(p => !File.Exists(Path.Combine(german, p)))
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.True(missing.Count == 0,
            $"These files of docs/manual have no German translation in docs/manual/de/; every change of the manual is made in both languages (docs/manual-style.md, German): {string.Join(", ", missing)}");
    }

    /// <summary>The state of an English file: the first 12 hex digits of the SHA-256 of its text with LF line ends.</summary>
    public static string StateOf(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n", StringComparison.Ordinal))))[..12];

    /// <summary>Every file of every translation: its language, its path below the language folder and its full path.</summary>
    internal static IEnumerable<(string Language, string Path, string File)> TranslatedFiles()
    {
        foreach (var folder in Directory.GetDirectories(ManualContentTests.ManualFolder).Where(d => LanguageFolder().IsMatch(System.IO.Path.GetFileName(d))))
        {
            var language = System.IO.Path.GetFileName(folder);
            foreach (var file in Directory.GetFiles(folder, "*.md", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                yield return (language, System.IO.Path.GetRelativePath(folder, file).Replace('\\', '/'), file);
            }
        }
    }

    private static string Read(string file) => File.ReadAllText(file).Replace("\r\n", "\n", StringComparison.Ordinal);

    /// <summary>The lines of a file's front matter (none when it has none).</summary>
    private static List<string> FrontMatterLines(string text)
    {
        if (!text.StartsWith("---\n", StringComparison.Ordinal))
        {
            return [];
        }

        var end = text.IndexOf("\n---\n", 4, StringComparison.Ordinal);
        return end < 0 ? [] : [.. text[4..end].Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0)];
    }

    /// <summary>The targets of the file's links and pictures, in order.</summary>
    private static List<string> Targets(string text) => [.. LinkTarget().Matches(text).Select(m => m.Groups[1].Value)];

    /// <summary>The ids (and levels) of the file's headings as the manual has them: sections of chapters, glossary terms, tour stops, page help audiences.</summary>
    private static List<string> HeadingIds(ManualContent manual, string path)
    {
        if (path.Equals(ManualContent.TourFile, StringComparison.OrdinalIgnoreCase))
        {
            return [.. manual.Tour.Select(s => s.Id)];
        }

        if (path.StartsWith(ManualContent.PagesFolder, StringComparison.OrdinalIgnoreCase))
        {
            var key = path[ManualContent.PagesFolder.Length..^3];
            return [.. manual.Pages.Single(p => p.Key == key).Tips.Select(t => t.Audience)];
        }

        var slug = path[..^3];
        if (slug == ManualContent.GlossarySlug)
        {
            return [.. manual.Glossary.Select(t => t.Id)];
        }

        var chapter = slug == ManualContent.IndexSlug ? manual.Index : manual.Chapters.Single(c => c.Slug == slug);
        return [.. chapter.Headings.Select(h => $"{h.Id}/{h.Level}")];
    }

    [GeneratedRegex("^[a-z]{2}(-[A-Z]{2})?$")]
    private static partial Regex LanguageFolder();

    [GeneratedRegex(@"\]\(([^)\s]+)(?:\s+""[^""]*"")?\)")]
    private static partial Regex LinkTarget();
}
