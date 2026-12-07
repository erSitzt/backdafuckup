using Backdafuckup.Contracts;
using Backdafuckup.Server.Help;

namespace Backdafuckup.Server.Tests;

/// <summary>The manual's library on small made-up files: front matter, titles, links, page help, glossary, tour, search and languages.</summary>
public sealed class ManualLibraryTests
{
    private static readonly Dictionary<string, string> Files = new()
    {
        ["index.md"] = "---\naudience: [everyone]\ngroup: start\n---\n# The manual\n\nStart with [jobs](backup-jobs.md#run-a-job-now).\n",
        ["backup-jobs.md"] = "---\naudience: [administrator, operator]\ngroup: back-up\norder: 20\n---\n# Backup jobs\n\nIntro with a [CBT](glossary.md#cbt) link and [a site](https://example.com/x).\n\n## Create a backup job\n\nSteps: **New job**.\n\n### Schedule\n\nDaily at a time.\n\n## Run a job now\n\nThe play button runs it. See [above](#create-a-backup-job).\n",
        ["glossary.md"] = "---\naudience: [everyone]\ngroup: reference\n---\n# Glossary\n\n## CBT\n\nChanged block tracking: the hypervisor notes what changed.\n\nMore detail here.\n\n## NBD\n\nNetwork Block Device.\n",
        ["pages/jobs.md"] = "---\nroutes: [/jobs]\nmanual: backup-jobs#run-a-job-now\n---\n# Backup Jobs\n\nWhat is backed up.\n\n## Everyone\n- See **Last result**.\n\n## Administrator\n- **New job** creates one; see [jobs](../backup-jobs.md).\n\n## Operator\n- The play button runs a job.\n- **Disable** pauses it.\n",
        ["tour.md"] = "# Tour\n\n## Welcome\n\nThis is the console.\n\n## Backup jobs\n\nWhat is backed up\nand when.\n",
    };

    private static ManualContent Content(Dictionary<string, string>? files = null) => new ManualLibrary(files ?? Files).For(null);

    [Fact]
    public void Chapters_take_their_title_from_the_heading_and_their_place_from_the_front_matter()
    {
        var manual = Content();
        Assert.Empty(manual.Problems);
        Assert.Equal("The manual", manual.Index.Title);
        Assert.Equal(["backup-jobs", "glossary"], manual.Chapters.Select(c => c.Slug));
        var jobs = manual.Chapters[0];
        Assert.Equal("Backup jobs", jobs.Title);
        Assert.Equal([HelpAudiences.Administrator, HelpAudiences.Operator], jobs.Audience);
        Assert.Equal(HelpGroups.BackUp, jobs.Group);
        Assert.Equal(20, jobs.Order);
        Assert.Equal([("create-a-backup-job", 2), ("schedule", 3), ("run-a-job-now", 2)], jobs.Headings.Select(h => (h.Id, h.Level)));
    }

    [Fact]
    public void Links_between_files_become_console_addresses_and_links_to_sites_open_a_new_tab()
    {
        var chapter = Content().Chapter("backup-jobs")!;
        Assert.DoesNotContain("<h1", chapter.Html, StringComparison.Ordinal);
        Assert.Contains("href=\"/help/glossary#cbt\"", chapter.Html, StringComparison.Ordinal);
        Assert.Contains("href=\"/help/backup-jobs#create-a-backup-job\"", chapter.Html, StringComparison.Ordinal);
        Assert.Contains("href=\"https://example.com/x\" target=\"_blank\" rel=\"noopener noreferrer\"", chapter.Html, StringComparison.Ordinal);
        Assert.Contains("id=\"run-a-job-now\"", chapter.Html, StringComparison.Ordinal);
        Assert.Contains("href=\"/help/backup-jobs#run-a-job-now\"", Content().Chapter("index")!.Html, StringComparison.Ordinal);
    }

    [Fact]
    public void Pictures_of_the_images_folder_are_shown_from_the_server_and_others_or_ones_without_alt_text_are_reported()
    {
        var files = new Dictionary<string, string>(Files)
        {
            ["home.md"] = "---\naudience: [everyone]\ngroup: start\n---\n# Home\n\n![Home with its cards](images/home.png)\n\n![](images/home.png)\n\n![Missing](images/none.png)\n\n![Outside](../secret.png)\n",
        };
        var library = new ManualLibrary(files, [new("home.png", [0x89, 0x50, 0x4e, 0x47])]);
        var manual = library.For(null);

        Assert.Contains("<img src=\"/api/help/images/home.png\" alt=\"Home with its cards\"", manual.Chapter("home")!.Html, StringComparison.Ordinal);
        Assert.Equal(["home.png"], manual.UsedImages);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4e, 0x47 }, library.Image("home.png"));
        Assert.Null(library.Image("../home.png"));
        Assert.Null(library.Image("none.png"));
        Assert.Equal(
            [
                "home.md: image 'images/home.png' has no alt text (say in the brackets what it shows).",
                "home.md: image 'images/none.png' is not a picture in images/.",
                "home.md: image '../secret.png' is not a picture in images/.",
            ],
            manual.Problems);
    }

    [Fact]
    public void A_section_is_its_heading_and_what_follows_up_to_the_next_heading_of_its_level()
    {
        var manual = Content();
        var create = manual.Chapter("backup-jobs", "create-a-backup-job")!;
        Assert.Equal("create-a-backup-job", create.Section);
        Assert.Contains("New job", create.Html, StringComparison.Ordinal);
        Assert.Contains("Daily at a time", create.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("play button", create.Html, StringComparison.Ordinal);
        Assert.Null(manual.Chapter("backup-jobs", "no-such-section"));
        Assert.Null(manual.Chapter("no-such-chapter"));
    }

    [Fact]
    public void Page_help_has_an_intro_and_tips_per_audience_in_order_of_rights()
    {
        var page = Assert.Single(Content().Pages);
        Assert.Equal("jobs", page.Key);
        Assert.Equal("Backup Jobs", page.Title);
        Assert.Equal(["/jobs"], page.Routes);
        Assert.Equal("backup-jobs#run-a-job-now", page.Manual);
        Assert.Equal("<p>What is backed up.</p>", page.IntroHtml);
        Assert.Equal([HelpAudiences.Everyone, HelpAudiences.Operator, HelpAudiences.Administrator], page.Tips.Select(t => t.Audience));
        Assert.Equal(["The play button runs a job.", "<strong>Disable</strong> pauses it."], page.Tips[1].Html);
        Assert.Equal("<strong>New job</strong> creates one; see <a href=\"/help/backup-jobs\">jobs</a>.", page.Tips[2].Html[0]);
    }

    [Fact]
    public void Glossary_entries_have_their_first_paragraph_as_the_tooltip_and_the_tour_its_steps()
    {
        var manual = Content();
        Assert.Equal(["cbt", "nbd"], manual.Glossary.Select(t => t.Id));
        var cbt = manual.Glossary[0];
        Assert.Equal("CBT", cbt.Term);
        Assert.Equal("Changed block tracking: the hypervisor notes what changed.", cbt.Summary);
        Assert.Contains("More detail here.", cbt.Html, StringComparison.Ordinal);
        Assert.Equal([("welcome", "Welcome", "This is the console."), ("backup-jobs", "Backup jobs", "What is backed up and when.")],
            manual.Tour.Select(s => (s.Id, s.Title, s.Text)));
    }

    [Fact]
    public void Search_finds_sections_with_every_word_the_best_first()
    {
        var manual = Content();
        var hits = manual.Search("play button");
        var first = hits[0];
        Assert.Equal(("backup-jobs", "run-a-job-now", "Run a job now"), (first.Slug, first.Anchor, first.Title));
        Assert.Contains("play button", first.Snippet, StringComparison.Ordinal);
        Assert.Contains(manual.Search("changed block"), h => h.Slug == "glossary" && h.Anchor == "cbt");
        Assert.Empty(manual.Search("play nothing-like-this"));
        Assert.Empty(manual.Search(" a "));
    }

    [Fact]
    public void Broken_links_missing_front_matter_and_raw_html_are_reported_or_not_rendered()
    {
        var files = new Dictionary<string, string>(Files)
        {
            ["copy-jobs.md"] = "---\naudience: [nobody]\ngroup: elsewhere\n---\nNo title. [x](missing.md) [y](backup-jobs.md#missing) <script>alert(1)</script>\n",
            ["pages/broken.md"] = "---\nmanual: glossary#nope\n---\n# Broken\n\n## Admins\n- x\n",
        };
        var manual = Content(files);
        Assert.Contains(manual.Problems, p => p.Contains("copy-jobs.md: has no title", StringComparison.Ordinal));
        Assert.Contains(manual.Problems, p => p.Contains("unknown audience 'nobody'", StringComparison.Ordinal));
        Assert.Contains(manual.Problems, p => p.Contains("group 'elsewhere'", StringComparison.Ordinal));
        Assert.Contains(manual.Problems, p => p.Contains("'missing', which is no chapter", StringComparison.Ordinal));
        Assert.Contains(manual.Problems, p => p.Contains("'backup-jobs#missing', which is no heading", StringComparison.Ordinal));
        Assert.Contains(manual.Problems, p => p.Contains("pages/broken.md: front matter names no routes", StringComparison.Ordinal));
        Assert.Contains(manual.Problems, p => p.Contains("'glossary#nope', which is no heading", StringComparison.Ordinal));
        Assert.Contains(manual.Problems, p => p.Contains("section 'Admins' is not an audience", StringComparison.Ordinal));
        Assert.DoesNotContain("<script>", manual.Chapter("copy-jobs")!.Html, StringComparison.Ordinal);
    }

    [Fact]
    public void A_translation_replaces_the_files_it_has_and_English_fills_the_rest()
    {
        var files = new Dictionary<string, string>(Files)
        {
            ["de/backup-jobs.md"] = Files["backup-jobs.md"].Replace("# Backup jobs", "# Sicherungsaufträge", StringComparison.Ordinal),
        };
        var library = new ManualLibrary(files);
        Assert.Equal(["de", "en"], library.Languages);
        Assert.Equal("Sicherungsaufträge", library.For("de-DE").Chapter("backup-jobs")!.Title);
        Assert.Equal("de", library.For("de").Language);
        Assert.Equal("Glossary", library.For("de").Chapter("glossary")!.Title);
        Assert.Equal("Backup jobs", library.For("fr").Chapter("backup-jobs")!.Title);
        Assert.Equal("en", library.For("fr").Language);
    }

    [Fact]
    public void A_translated_heading_keeps_the_English_id_it_names_and_shows_only_its_text()
    {
        var files = new Dictionary<string, string>(Files)
        {
            ["de/backup-jobs.md"] = "---\naudience: [administrator, operator]\ngroup: back-up\norder: 20\ntranslated-from: 0123456789ab\n---\n# Backup-Jobs\n\n"
                                    + "## Einen Backup-Job anlegen {#create-a-backup-job}\n\nSchritte.\n\n### Zeitplan {#schedule}\n\nTäglich.\n\n"
                                    + "## Einen Job sofort starten {#run-a-job-now}\n\nSiehe [oben](#create-a-backup-job) und `{#kein-id}` im Text.\n\n## Backups & Restore {#backups--restore}\n\nMehr.\n",
            ["de/glossary.md"] = "---\naudience: [everyone]\ngroup: reference\n---\n# Glossar\n\n## Änderungsverfolgung (CBT) {#cbt}\n\nDer Hypervisor merkt sich, was sich geändert hat.\n\n## NBD {#nbd}\n\nNetwork Block Device.\n",
            ["de/pages/jobs.md"] = "---\nroutes: [/jobs]\nmanual: backup-jobs#run-a-job-now\n---\n# Backup Jobs\n\nWas gesichert wird.\n\n## Alle {#everyone}\n- **Last result** ansehen.\n\n## Operator {#operator}\n- Der Play-Knopf startet einen Job.\n",
            ["de/tour.md"] = "---\ntranslated-from: 0123456789ab\n---\n# Tour\n\n## Willkommen {#welcome}\n\nDas ist die Konsole.\n\n## Backup-Jobs {#backup-jobs}\n\nWas gesichert wird.\n",
        };
        var manual = new ManualLibrary(files).For("de");
        Assert.Empty(manual.Problems);
        var jobs = manual.Chapters.Single(c => c.Slug == "backup-jobs");
        Assert.Equal([("create-a-backup-job", "Einen Backup-Job anlegen"), ("schedule", "Zeitplan"), ("run-a-job-now", "Einen Job sofort starten"), ("backups--restore", "Backups & Restore")],
            jobs.Headings.Select(h => (h.Id, h.Text)));
        Assert.True(manual.Resolves("backup-jobs", "run-a-job-now"));
        Assert.Contains("Schritte.", manual.Chapter("backup-jobs", "create-a-backup-job")!.Html, StringComparison.Ordinal);
        Assert.Contains("<code>{#kein-id}</code>", manual.Chapter("backup-jobs")!.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("{#", string.Join("", jobs.Headings.Select(h => h.Text)), StringComparison.Ordinal);
        Assert.Equal([("cbt", "Änderungsverfolgung (CBT)"), ("nbd", "NBD")], manual.Glossary.Select(t => (t.Id, t.Term)));
        Assert.Equal([("welcome", "Willkommen"), ("backup-jobs", "Backup-Jobs")], manual.Tour.Select(t => (t.Id, t.Title)));
        var page = Assert.Single(manual.Pages);
        Assert.Equal([HelpAudiences.Everyone, HelpAudiences.Operator], page.Tips.Select(t => t.Audience));
        Assert.Contains(manual.Search("Zeitplan"), h => h.Slug == "backup-jobs" && h.Anchor == "schedule" && h.Title == "Zeitplan");
    }

    [Fact]
    public void Groups_and_audiences_are_named_in_the_manual_s_language()
    {
        Assert.Equal(("Start here", "Erste Schritte"), (HelpGroups.Display(HelpGroups.Start), HelpGroups.Display(HelpGroups.Start, "de")));
        Assert.Equal("Installation und Referenz", HelpGroups.Display(HelpGroups.Reference, "de-DE"));
        Assert.Equal(("As restore operator", "Als Restore operator"), (HelpAudiences.Caption(HelpAudiences.RestoreOperator), HelpAudiences.Caption(HelpAudiences.RestoreOperator, "de")));
        Assert.Equal(("As everyone", "Für alle"), (HelpAudiences.Caption(HelpAudiences.Everyone, "en"), HelpAudiences.Caption(HelpAudiences.Everyone, "de")));
        Assert.Equal([new HelpLanguageOptionDto("en", "English"), new HelpLanguageOptionDto("de", "Deutsch")],
            new ManualLibrary(new Dictionary<string, string>(Files) { ["de/index.md"] = Files["index.md"] }).LanguageOptions);
    }
}
