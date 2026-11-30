using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Backdafuckup.Server.Help;
using Microsoft.AspNetCore.Components;

namespace Backdafuckup.Server.Tests;

/// <summary>
/// The manual as it ships (docs/manual, embedded in the server): every file is embedded, links and anchors resolve, the
/// console's keys exist, page help names real pages, and examples use documentation addresses and names only.
/// </summary>
public sealed partial class ManualContentTests
{
    private static readonly ManualContent Manual = ManualLibrary.FromAssembly().For(null);

    /// <summary>Public sites the manual may name; everything else that looks like a host name must be a documentation name.</summary>
    private static readonly string[] PublicSites = ["github.com", "microsoft.com", "microsoftonline.com", "amazonaws.com", "kubernetes.io", "xcp-ng.org", "docker.io", "docker.com", "coreos.com", "prometheus.io", "velero.io", "asp.net", "vsphere.local"];

    [Fact]
    public void Every_file_of_docs_manual_is_embedded_and_the_manual_has_no_problems()
    {
        var onDisk = Directory.GetFiles(ManualFolder, "*.md", SearchOption.AllDirectories).Length;
        var embedded = typeof(ManualLibrary).Assembly.GetManifestResourceNames()
            .Count(n => n.StartsWith(ManualLibrary.ResourcePrefix, StringComparison.Ordinal) && n.EndsWith(".md", StringComparison.Ordinal));
        Assert.Equal(onDisk, embedded);
        Assert.Empty(Manual.Problems);
        Assert.NotEmpty(Manual.Chapters);
        Assert.NotEmpty(Manual.Glossary);
    }

    [Fact]
    public void Every_picture_is_embedded_and_shown_by_a_chapter_or_the_readme_and_every_readme_picture_exists()
    {
        var onDisk = Directory.GetFiles(Path.Combine(ManualFolder, "images"), "*.png").Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(onDisk, ManualLibrary.FromAssembly().ImageNames.Order(StringComparer.Ordinal));
        var readme = ReadmeImagePattern().Matches(File.ReadAllText(Path.Combine(RepositoryRoot, "README.md"))).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        Assert.All(readme, name => Assert.True(onDisk.Contains(name), $"README.md shows docs/manual/images/{name}, which does not exist."));
        Assert.DoesNotContain(onDisk, name => !Manual.UsedImages.Contains(name) && !readme.Contains(name));
    }

    /// <summary>Pages without the help drawer: the status wall (no top bar) and the not-found page.</summary>
    private static readonly string[] PagesWithoutHelp = ["/wall", "/not-found"];

    [Fact]
    public void Every_console_page_has_page_help_and_page_help_names_only_routes_the_console_has()
    {
        var routes = ConsoleRoutes();
        foreach (var page in Manual.Pages)
        {
            Assert.All(page.Routes, r => Assert.True(routes.Contains(r), $"pages/{page.Key}.md names the route {r}, which no console page has."));
        }

        var covered = Manual.Pages.SelectMany(p => p.Routes).ToHashSet(StringComparer.Ordinal);
        Assert.Empty(routes.Except(PagesWithoutHelp).Where(r => !covered.Contains(r)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Every_ManualLink_and_Term_in_the_console_points_at_something_the_manual_has()
    {
        var web = Path.Combine(RepositoryRoot, "src", "Backdafuckup.Web");
        foreach (var file in Directory.GetFiles(web, "*.razor", SearchOption.AllDirectories).Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
        {
            var text = File.ReadAllText(file);
            foreach (Match link in ManualLinkPattern().Matches(text))
            {
                var (slug, anchor) = ManualContent.SplitTarget(link.Groups[1].Value);
                Assert.True(Manual.Resolves(slug, anchor), $"{Path.GetFileName(file)}: a link into the manual (ManualLink, Hint or EmptyState) to '{link.Groups[1].Value}', which the manual does not have.");
            }

            foreach (Match term in TermPattern().Matches(text))
            {
                Assert.True(Manual.Glossary.Any(t => t.Id == term.Groups[1].Value), $"{Path.GetFileName(file)}: Term '{term.Groups[1].Value}' is no glossary entry.");
            }
        }
    }

    [Fact]
    public void Every_getting_started_step_links_to_a_manual_section()
    {
        Assert.All(GettingStarted.Steps, s =>
        {
            var (slug, anchor) = ManualContent.SplitTarget(s.Manual);
            Assert.True(Manual.Resolves(slug, anchor), $"getting-started step {s.Id} links to '{s.Manual}', which the manual does not have.");
        });
    }

    [Fact]
    public void Every_menu_entry_has_a_tour_stop_in_menu_order_and_every_stop_has_its_element()
    {
        var web = Path.Combine(RepositoryRoot, "src", "Backdafuckup.Web");
        var menu = File.ReadAllText(Path.Combine(web, "Layout", "NavMenu.razor"));
        var layout = File.ReadAllText(Path.Combine(web, "Layout", "MainLayout.razor"));

        // Every entry of the full menu outside the Administration group points at a stop (the group itself is one stop).
        var full = menu[menu.LastIndexOf("<MudNavMenu", StringComparison.Ordinal)..];
        var withoutAdministration = AdministrationGroupPattern().Replace(full, "");
        foreach (Match link in NavLinkPattern().Matches(withoutAdministration))
        {
            Assert.True(link.Value.Contains("data-tour=", StringComparison.Ordinal), $"The menu entry {link.Value} has no data-tour.");
        }

        var stops = Manual.Tour.Select(s => s.Id).ToList();
        Assert.True(stops.Count >= 3, "The tour needs a first and a last stop and stops between them.");
        var targets = DataTourPattern().Matches(layout + menu).Select(m => m.Groups[1].Value).Distinct().ToList();
        Assert.All(targets, t => Assert.True(stops.Contains(t), $"data-tour=\"{t}\" has no stop in docs/manual/tour.md."));
        Assert.All(stops.Skip(1).SkipLast(1), s => Assert.True(targets.Contains(s), $"The tour stop '{s}' has no element with data-tour=\"{s}\"."));

        // The full menu's stops come in the tour in the order of the menu.
        var inMenu = DataTourPattern().Matches(full).Select(m => m.Groups[1].Value).Distinct().ToList();
        Assert.Equal(inMenu, stops.Where(inMenu.Contains).ToList());
    }

    [Fact]
    public void Console_labels_carry_a_name_and_a_unit_only_and_notes_use_the_shared_components()
    {
        var web = Path.Combine(RepositoryRoot, "src", "Backdafuckup.Web");
        foreach (var file in Directory.GetFiles(web, "*.razor", SearchOption.AllDirectories).Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
        {
            var text = File.ReadAllText(file);
            var name = Path.GetFileName(file);
            foreach (Match label in LabelPattern().Matches(text))
            {
                var value = label.Groups[1].Value;
                Assert.False(LabelHintPattern().IsMatch(value),
                    $"{name}: the label \"{value}\" carries a hint; put examples, empty and zero meanings and \"optional\" into HelperText (agent-os/standards/console/help-and-hints.md).");
            }

            Assert.False(text.Contains("help-text", StringComparison.Ordinal), $"{name}: uses the old help-text caption; use HelperText, FieldNote or Hint.");
            Assert.False(text.Contains("mud-input-helper-text", StringComparison.Ordinal), $"{name}: builds a helper text by hand; use FieldNote.");
        }
    }

    [Fact]
    public void Examples_use_documentation_addresses_and_names_only()
    {
        foreach (var file in Directory.GetFiles(ManualFolder, "*.md", SearchOption.AllDirectories))
        {
            var name = Path.GetRelativePath(ManualFolder, file);
            var text = File.ReadAllText(file);
            foreach (Match address in Ipv4Pattern().Matches(text))
            {
                if (IPAddress.TryParse(address.Value, out var ip))
                {
                    Assert.True(DocumentationAddress(ip), $"{name}: {ip} is not a documentation address (use 192.0.2.0/24, 198.51.100.0/24 or 203.0.113.0/24).");
                }
            }

            foreach (Match host in HostPattern().Matches(text))
            {
                var value = host.Value.ToLowerInvariant();
                Assert.True(value.EndsWith("example.com", StringComparison.Ordinal) || value.EndsWith("example.net", StringComparison.Ordinal) || value.EndsWith("example.org", StringComparison.Ordinal)
                    || value.EndsWith("example.local", StringComparison.Ordinal) || PublicSites.Any(s => value == s || value.EndsWith("." + s, StringComparison.Ordinal)),
                    $"{name}: '{host.Value}' is not a documentation name (use example.com, *.example or example.local).");
            }
        }
    }

    private static bool DocumentationAddress(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return (b[0], b[1], b[2]) is (192, 0, 2) or (198, 51, 100) or (203, 0, 113) || IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any);
    }

    /// <summary>The route templates of every console page.</summary>
    internal static HashSet<string> ConsoleRoutes() =>
        [.. typeof(Backdafuckup.Web.App).Assembly.GetTypes().SelectMany(t => t.GetCustomAttributes<RouteAttribute>()).Select(r => r.Template)];

    internal static string ManualFolder => Path.Combine(RepositoryRoot, "docs", "manual");

    /// <summary>The repository, found from this source file (the tests may run from a build folder elsewhere).</summary>
    internal static string RepositoryRoot => Root();

    private static string Root([CallerFilePath] string here = "")
    {
        for (var dir = new DirectoryInfo(Path.GetDirectoryName(here)!); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "backdafuckup.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException($"backdafuckup.slnx not found above {here}.");
    }

    [GeneratedRegex("<(?:ManualLink[^>]*\\bTo|Hint[^>]*\\bManual|EmptyState[^>]*\\bManual)=\"([^\"@]+)\"")]
    private static partial Regex ManualLinkPattern();

    [GeneratedRegex(@"docs/manual/images/([a-z0-9-]+\.png)")]
    private static partial Regex ReadmeImagePattern();

    [GeneratedRegex("<Term[^>]*\\bKey=\"([^\"@]+)\"")]
    private static partial Regex TermPattern();

    [GeneratedRegex("\\bLabel=\"([^\"]*)\"")]
    private static partial Regex LabelPattern();

    [GeneratedRegex(@"e\.g\.|\b0 =|\b0:|\(optional|\bempty:", RegexOptions.IgnoreCase)]
    private static partial Regex LabelHintPattern();

    [GeneratedRegex("<MudNavGroup Title=\"Administration\".*?</MudNavGroup>", RegexOptions.Singleline)]
    private static partial Regex AdministrationGroupPattern();

    [GeneratedRegex("<MudNavLink [^>]*>")]
    private static partial Regex NavLinkPattern();

    [GeneratedRegex("data-tour=\"([^\"]+)\"")]
    private static partial Regex DataTourPattern();

    [GeneratedRegex(@"(?<![\d.])\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}(?![\d.])")]
    private static partial Regex Ipv4Pattern();

    [GeneratedRegex(@"\b(?:[a-z0-9-]+\.)+(?:com|net|org|de|local|lan|internal|corp|intra|io|eu|cloud)\b(?!\.[a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex HostPattern();
}
