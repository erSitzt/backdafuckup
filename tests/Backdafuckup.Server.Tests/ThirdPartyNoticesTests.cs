using System.Text.RegularExpressions;
using Backdafuckup.Server.Help;

namespace Backdafuckup.Server.Tests;

/// <summary>THIRD-PARTY-NOTICES.md names every package the build uses, and the About page shows that file.</summary>
public sealed partial class ThirdPartyNoticesTests
{
    [Fact]
    public void Every_package_of_the_build_is_named_in_the_notices()
    {
        var root = ManualContentTests.RepositoryRoot;
        var notices = File.ReadAllText(Path.Combine(root, "THIRD-PARTY-NOTICES.md"));
        var packages = PackagePattern().Matches(File.ReadAllText(Path.Combine(root, "Directory.Packages.props"))).Select(m => m.Groups[1].Value).ToList();
        Assert.NotEmpty(packages);

        // Microsoft's own packages are .NET, ASP.NET Core and EF Core (the first line); the others by their id, or by their
        // family's name ("xunit" for xunit.v3, "coverlet" for coverlet.collector).
        static bool Microsoft(string id) => id.StartsWith("Microsoft.", StringComparison.Ordinal) || id.StartsWith("System.", StringComparison.Ordinal);
        var missing = packages.Where(id => !Microsoft(id)
            && !notices.Contains(id, StringComparison.OrdinalIgnoreCase)
            && !notices.Contains(id.Split('.')[0], StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.True(missing.Count == 0, $"THIRD-PARTY-NOTICES.md does not name: {string.Join(", ", missing)}");
    }

    [Fact]
    public void The_notices_are_built_into_the_server_as_html_without_their_title()
    {
        var html = ThirdPartyNotices.Html;
        Assert.Contains("<table>", html, StringComparison.Ordinal);
        Assert.Contains("Markdig", html, StringComparison.Ordinal);
        Assert.Contains("AWSSDK.S3", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<h1", html, StringComparison.Ordinal);
    }

    [GeneratedRegex("<PackageVersion Include=\"([^\"]+)\"")]
    private static partial Regex PackagePattern();
}
