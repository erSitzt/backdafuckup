using System.Reflection;
using Markdig;

namespace Backdafuckup.Server.Help;

/// <summary>
/// THIRD-PARTY-NOTICES.md of the repository, built into the server and rendered for the console's About page, so that
/// the page always lists what this build ships.
/// </summary>
public static class ThirdPartyNotices
{
    internal const string ResourceName = "third-party-notices.md";

    private static readonly Lazy<string> Rendered = new(() =>
    {
        using var stream = typeof(ThirdPartyNotices).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"The resource {ResourceName} is not built into the server.");
        using var reader = new StreamReader(stream);
        var text = reader.ReadToEnd();

        // Without its title (the page has its own) and with raw HTML switched off, like the manual.
        var body = string.Join('\n', text.Split('\n').SkipWhile(l => !l.StartsWith("# ", StringComparison.Ordinal)).Skip(1));
        var pipeline = new MarkdownPipelineBuilder().UsePipeTables().UseAutoLinks().DisableHtml().Build();
        return Markdown.ToHtml(body, pipeline);
    });

    /// <summary>The notices as HTML.</summary>
    public static string Html => Rendered.Value;
}
