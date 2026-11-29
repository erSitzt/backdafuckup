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
        var embedded = typeof(ManualLibrary).Assembly.GetManifestResourceNames().Count(n => n.StartsWith(ManualLibrary.ResourcePrefix, StringComparison.Ordinal));
        Assert.Equal(onDisk, embedded);
        Assert.Empty(Manual.Problems);
        Assert.NotEmpty(Manual.Chapters);
        Assert.NotEmpty(Manual.Glossary);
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
                Assert.True(Manual.Resolves(slug, anchor), $"{Path.GetFileName(file)}: ManualLink to '{link.Groups[1].Value}', which the manual does not have.");
            }

            foreach (Match term in TermPattern().Matches(text))
            {
                Assert.True(Manual.Glossary.Any(t => t.Id == term.Groups[1].Value), $"{Path.GetFileName(file)}: Term '{term.Groups[1].Value}' is no glossary entry.");
            }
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

    [GeneratedRegex("<ManualLink[^>]*\\bTo=\"([^\"@]+)\"")]
    private static partial Regex ManualLinkPattern();

    [GeneratedRegex("<Term[^>]*\\bKey=\"([^\"@]+)\"")]
    private static partial Regex TermPattern();

    [GeneratedRegex(@"(?<![\d.])\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}(?![\d.])")]
    private static partial Regex Ipv4Pattern();

    [GeneratedRegex(@"\b(?:[a-z0-9-]+\.)+(?:com|net|org|de|local|lan|internal|corp|intra|io|eu|cloud)\b(?!\.[a-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex HostPattern();
}
