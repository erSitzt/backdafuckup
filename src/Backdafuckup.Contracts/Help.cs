namespace Backdafuckup.Contracts;

/// <summary>Whom a part of the manual is written for (front matter <c>audience</c>, page help sections).</summary>
public static class HelpAudiences
{
    public const string Everyone = "everyone";
    public const string SqlPublisher = "sql-publisher";
    public const string RestoreOperator = "restore-operator";
    public const string Operator = "operator";
    public const string Administrator = "administrator";

    /// <summary>From the fewest rights to the most; a reader of one also reads the ones before it (Everyone first).</summary>
    public static IReadOnlyList<string> Ascending { get; } = [Everyone, SqlPublisher, RestoreOperator, Operator, Administrator];

    /// <summary>
    /// The audience a page help section is for, by its heading's id: <c>## Restore operator</c> has the id
    /// <c>restore-operator</c>, and a translation keeps that id (<c>## … {#restore-operator}</c>). Null for any other id.
    /// </summary>
    public static string? FromId(string? id) => id is not null && Ascending.Contains(id) ? id : null;

    /// <summary>The audience's name in the manual's <paramref name="language"/> (the roles keep the console's names).</summary>
    public static string Display(string audience, string? language = null) => (audience, German(language)) switch
    {
        (Everyone, true) => "Alle",
        (Everyone, false) => "Everyone",
        (SqlPublisher, _) => "SQL publisher",
        (RestoreOperator, _) => "Restore operator",
        (Operator, _) => "Operator",
        (Administrator, _) => "Administrator",
        _ => audience,
    };

    /// <summary>The caption of a page's tips for <paramref name="audience"/> in the help drawer ("As operator", "Als Operator").</summary>
    public static string Caption(string audience, string? language = null) => German(language)
        ? audience == Everyone ? "Für alle" : "Als " + Display(audience, language)
        : "As " + Display(audience, language).ToLowerInvariant();

    internal static bool German(string? language) => language is not null && language.StartsWith("de", StringComparison.OrdinalIgnoreCase);
}

/// <summary>The groups of the manual's table of contents, in their order.</summary>
public static class HelpGroups
{
    public const string Start = "start";
    public const string BackUp = "back-up";
    public const string Restore = "restore";
    public const string SqlPublishing = "sql-publishing";
    public const string Administration = "administration";
    public const string Reference = "reference";

    public static IReadOnlyList<string> All { get; } = [Start, BackUp, Restore, SqlPublishing, Administration, Reference];

    /// <summary>The group's name in the manual's <paramref name="language"/>.</summary>
    public static string Display(string group, string? language = null) => (group, HelpAudiences.German(language)) switch
    {
        (Start, false) => "Start here",
        (Start, true) => "Erste Schritte",
        (BackUp, false) => "Back up",
        (BackUp, true) => "Backup",
        (Restore, _) => "Restore",
        (SqlPublishing, false) => "SQL publishing",
        (SqlPublishing, true) => "SQL-Publishing",
        (Administration, _) => "Administration",
        (Reference, false) => "Installation and reference",
        (Reference, true) => "Installation und Referenz",
        _ => group,
    };
}

/// <summary>Everything the console needs for its help at once: table of contents, page help, glossary and tour.</summary>
/// <param name="Index">The manual's start page.</param>
public sealed record HelpBundleDto(
    string Language,
    HelpChapterInfoDto Index,
    IReadOnlyList<HelpChapterInfoDto> Chapters,
    IReadOnlyList<HelpPageTopicDto> Pages,
    IReadOnlyList<HelpTermDto> Glossary,
    IReadOnlyList<HelpTourStepDto> Tour);

/// <summary>A chapter in the table of contents.</summary>
/// <param name="Slug">Its file name without <c>.md</c>; the console shows it at <c>/help/{Slug}</c>.</param>
/// <param name="Audience">Values of <see cref="HelpAudiences"/>.</param>
/// <param name="Group">A value of <see cref="HelpGroups"/>.</param>
public sealed record HelpChapterInfoDto(string Slug, string Title, IReadOnlyList<string> Audience, string Group, int Order, IReadOnlyList<HelpHeadingDto> Headings);

/// <summary>A heading of a chapter (levels 2 and 3), with the id it can be linked by.</summary>
public sealed record HelpHeadingDto(string Id, string Text, int Level);

/// <summary>The help of one console page, shown in the help drawer.</summary>
/// <param name="Routes">The page's route templates, as written in its <c>@page</c> directives.</param>
/// <param name="IntroHtml">What the page is for (rendered Markdown).</param>
/// <param name="Tips">Tips per audience, Everyone first.</param>
/// <param name="Manual">The section "Read more" opens: <c>chapter</c> or <c>chapter#anchor</c>.</param>
public sealed record HelpPageTopicDto(string Key, string Title, IReadOnlyList<string> Routes, string IntroHtml, IReadOnlyList<HelpTipsDto> Tips, string? Manual);

/// <summary>The tips of a page for one audience, each rendered as inline HTML.</summary>
public sealed record HelpTipsDto(string Audience, IReadOnlyList<string> Html);

/// <summary>A glossary entry.</summary>
/// <param name="Id">Its anchor in the glossary (the key of a <c>Term</c> in the console).</param>
/// <param name="Summary">Its first paragraph as plain text: the tooltip.</param>
/// <param name="Html">The whole entry, rendered.</param>
public sealed record HelpTermDto(string Id, string Term, string Summary, string Html);

/// <summary>A stop of the guided tour.</summary>
/// <param name="Id">The <c>data-tour</c> value of the element it points at; "welcome" and other ids without an element are shown in the middle.</param>
/// <param name="Text">Plain text.</param>
public sealed record HelpTourStepDto(string Id, string Title, string Text);

/// <summary>A chapter or one section of it, rendered.</summary>
/// <param name="Section">The anchor of the section when only that section was asked for.</param>
public sealed record HelpChapterDto(string Slug, string Title, IReadOnlyList<string> Audience, string Group, string Html, IReadOnlyList<HelpHeadingDto> Headings, string? Section);

/// <summary>A search hit: a section of a chapter or a glossary entry.</summary>
public sealed record HelpSearchHitDto(string Slug, string ChapterTitle, string? Anchor, string Title, string Snippet);

/// <summary>Whether the signed-in user has seen (or closed) the guided tour.</summary>
public sealed record HelpTourStateDto(bool Seen);

/// <summary>The language the signed-in user reads the manual in, and the languages it has.</summary>
/// <param name="Language">Two letters (<c>en</c>, <c>de</c>); English unless the user chose another.</param>
/// <param name="Languages">The manual's languages; null when saving.</param>
public sealed record HelpLanguageDto(string Language, IReadOnlyList<HelpLanguageOptionDto>? Languages = null);

/// <summary>A language of the manual, named in itself (English, Deutsch).</summary>
public sealed record HelpLanguageOptionDto(string Code, string Name);

/// <summary>The getting-started card on Home: the first steps of a new installation, for administrators.</summary>
/// <param name="Hidden">An administrator hid the card (it stays hidden for everyone).</param>
public sealed record GettingStartedDto(IReadOnlyList<GettingStartedStepDto> Steps, bool Hidden)
{
    public int DoneCount => Steps.Count(s => s.Done);

    /// <summary>Every step that is not optional is done: the card goes away by itself.</summary>
    public bool Complete => Steps.All(s => s.Done || s.Optional);
}

/// <param name="Href">The console page where the step is done.</param>
/// <param name="Manual">The manual section that explains it (<c>chapter#anchor</c>).</param>
/// <param name="Checked">The catalog says whether it is done; otherwise an administrator marks it done by hand.</param>
/// <param name="Marked">Marked done by hand.</param>
public sealed record GettingStartedStepDto(string Id, string Title, string Text, string Href, string Manual, bool Done, bool Optional, bool Checked, bool Marked);

/// <summary>Changes of the getting-started card: hide or show it, mark a step done by hand or take the mark back.</summary>
public sealed record GettingStartedUpdateDto(bool? Hidden = null, string? Step = null, bool? Marked = null);
