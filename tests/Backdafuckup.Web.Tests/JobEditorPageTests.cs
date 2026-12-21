using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Backdafuckup.Contracts;
using Backdafuckup.Web.Components;
using Backdafuckup.Web.Pages;
using Backdafuckup.Web.Services;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;

namespace Backdafuckup.Web.Tests;

/// <summary>The job editor's list of the selected VMs: their start order and their own settings (spec 2026-12-02-1238).</summary>
public sealed class JobEditorPageTests : BunitContext
{
    private static readonly Guid JobId = Guid.Parse("01a20000-0000-7000-8000-0000000000a1");
    private static readonly Guid PoolId = Guid.Parse("01a20000-0000-7000-8000-0000000000b1");
    private static readonly Guid ComputersId = Guid.Parse("01a20000-0000-7000-8000-0000000000b2");
    private static readonly Guid RepositoryId = Guid.Parse("01a20000-0000-7000-8000-0000000000c1");
    private static readonly Guid SqlLogin = Guid.Parse("01a20000-0000-7000-8000-0000000000d1");
    private readonly FakeApi _api = new();

    public JobEditorPageTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddSingleton(new ApiClient(new HttpClient(_api) { BaseAddress = new Uri("https://backup.test/") }));
        Services.AddScoped<HelpState>();
        TestAuth.SignedIn(Services);
        _api.Answers["api/connections"] = new List<ConnectionDto>
        {
            new(PoolId, "XenServer", "Lab pool", "xcp1.corp.example", 443, "192.0.2.11", null, "XCP-ng", "8.3.0", "Connected", null, null, "root", false, []),
        };
        _api.Answers["api/repositories"] = new List<RepositoryDto>
        {
            new(RepositoryId, "Local", "Local", "/backups", Guid.NewGuid(), 4 << 20, 3, 4, "Online", 1L << 40, 1L << 39, 0, 0, null),
        };
        _api.Answers["api/credentials"] = new List<WindowsCredentialDto>();
        _api.Answers["api/proxies"] = new List<ProxyDto>();
        _api.Answers["api/credentials/sql"] = new List<SqlCredentialDto> { new(SqlLogin, "bdfu_sql", null, DateTimeOffset.UtcNow) };
        _api.Answers["api/computers/connection"] = new ComputerConnectionDto(ComputersId);
        _api.Answers["api/sql/databases"] = new List<SqlCatalogDatabaseDto>();
        _api.Answers[$"api/connections/{PoolId}/inventory"] = new List<InventoryItemDto>
        {
            Vm("vm-1", "app01"), Vm("vm-2", "app02"), Vm("vm-3", "app03"),
        };
    }

    [Fact]
    public void The_selected_vms_show_in_start_order_with_what_differs_and_a_save_sends_the_new_order_and_every_vm_s_settings()
    {
        Job(PoolId,
            new JobObjectDto("vm-1", "app01", Settings: new JobObjectSettingsDto { GuestFailurePolicy = GuestFailurePolicies.FailVm }),
            new JobObjectDto("vm-2", "app02"),
            new JobObjectDto("vm-3", "app03"));
        Render<MudPopoverProvider>();
        var cut = Render<JobEditor>(p => p.Add(e => e.Id, JobId));
        cut.WaitForAssertion(() => Assert.Contains("Nightly", cut.Markup, StringComparison.Ordinal));

        Button(cut, "Next").Click();
        cut.WaitForAssertion(() => Button(cut, "Selected (3)").Click());

        Assert.Equal(["app01", "app02", "app03"], SelectedNames(cut));
        Assert.Contains("Fails if not frozen", Row(cut, "app01").TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain("Fails if not frozen", Row(cut, "app02").TextContent, StringComparison.Ordinal);

        // app01 starts later, app03 earlier.
        Row(cut, "app01").QuerySelector("button[aria-label='Start later']")!.Click();
        Row(cut, "app03").QuerySelector("button[aria-label='Start earlier']")!.Click();
        Assert.Equal(["app02", "app03", "app01"], SelectedNames(cut));

        for (var step = 0; step < 3; step++)
        {
            Button(cut, "Next").Click();
        }

        Assert.Contains("app01: Fails if not frozen", cut.Markup, StringComparison.Ordinal);
        Button(cut, "Save job").Click();
        cut.WaitForAssertion(() => Assert.Contains(_api.Changes, c => c.StartsWith($"PUT api/jobs/{JobId} ", StringComparison.Ordinal)));

        var objects = JsonNode.Parse(_api.Changes.Single(c => c.StartsWith("PUT", StringComparison.Ordinal)).Split(' ', 3)[2])!["objects"]!.AsArray();
        Assert.Equal(["app02", "app03", "app01"], objects.Select(o => o!["name"]!.GetValue<string>()));
        Assert.Equal(GuestFailurePolicies.FailVm, objects[2]!["settings"]!["guestFailurePolicy"]!.GetValue<string>());
        // A VM without settings of its own is sent with an empty object: what the editor shows is what is stored.
        Assert.Null(objects[0]!["settings"]!["guestFailurePolicy"]);
    }

    [Fact]
    public void A_vm_of_the_job_that_the_source_no_longer_lists_is_named_and_can_be_removed()
    {
        Job(PoolId, new JobObjectDto("vm-1", "app01"), new JobObjectDto("vm-9", "old01", WithMemory: true), new JobObjectDto("vm-2", "app02"));
        Render<MudPopoverProvider>();
        var cut = Render<JobEditor>(p => p.Add(e => e.Id, JobId));
        cut.WaitForAssertion(() => Assert.Contains("Nightly", cut.Markup, StringComparison.Ordinal));
        Button(cut, "Next").Click();

        // All VMs: a warning names it, and it is listed, ticked, with what is wrong.
        cut.WaitForAssertion(() => Assert.Contains("The VM old01 of the job is not in Lab pool any more.", cut.Markup, StringComparison.Ordinal));
        var listed = cut.FindAll("tbody tr").Single(r => r.TextContent.Contains("old01", StringComparison.Ordinal));
        Assert.Contains("not in Lab pool", listed.TextContent, StringComparison.Ordinal);

        // Selected: marked, and each VM can be removed.
        Button(cut, "Selected (3)").Click();
        Assert.Equal(["app01", "old01", "app02"], SelectedNames(cut));
        Assert.Contains("not in Lab pool", Row(cut, "old01").TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain("not in Lab pool", Row(cut, "app01").TextContent, StringComparison.Ordinal);
        Row(cut, "app02").QuerySelector("button[aria-label='Remove app02 from the job']")!.Click();
        Assert.Equal(["app01", "old01"], SelectedNames(cut));

        // The warning's button removes what is missing.
        Button(cut, "Remove from the job").Click();
        Assert.Equal(["app01"], SelectedNames(cut));
        Assert.DoesNotContain("any more", cut.Markup, StringComparison.Ordinal);
        Assert.Contains("Selected (1)", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void Computers_have_their_order_but_no_settings_of_their_own()
    {
        _api.Answers["api/computers"] = new List<ComputerDto>();
        Job(ComputersId, new JobObjectDto("computer-1", "PC-01"), new JobObjectDto("computer-2", "PC-02"));
        Render<MudPopoverProvider>();
        var cut = Render<JobEditor>(p => p.Add(e => e.Id, JobId));
        cut.WaitForAssertion(() => Assert.Contains("Nightly", cut.Markup, StringComparison.Ordinal));

        Button(cut, "Next").Click();
        cut.WaitForAssertion(() => Button(cut, "Selected (2)").Click());

        Assert.Equal(["PC-01", "PC-02"], SelectedNames(cut));
        Assert.NotNull(Row(cut, "PC-01").QuerySelector("button[aria-label='Start later']"));
        Assert.DoesNotContain(cut.FindAll("button"), b => b.TextContent.Trim() == "Settings");
        Assert.DoesNotContain("Differs from the job", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_folder_job_offers_the_known_folders_of_every_profile_and_needs_one_folder_at_least()
    {
        _api.Answers["api/computers"] = new List<ComputerDto>();
        Job(ComputersId, new JobObjectDto("computer-1", "PC-01"));
        var job = (JobDto)_api.Answers[$"api/jobs/{JobId}"];
        _api.Answers[$"api/jobs/{JobId}"] = job with { Computer = new ComputerBackupSettingsDto(Folders: [@"D:\Data"], KnownFolders: ["Documents", "Desktop"]) };
        Render<MudPopoverProvider>();
        var cut = Render<JobEditor>(p => p.Add(e => e.Id, JobId));
        cut.WaitForAssertion(() => Assert.Contains("Nightly", cut.Markup, StringComparison.Ordinal));
        await Button(cut, "Next").ClickAsync(new MouseEventArgs());
        await Button(cut, "Next").ClickAsync(new MouseEventArgs());

        // Desktop and Documents are on; Downloads goes on, Desktop off.
        var known = cut.Find("[data-testid='known-folders']");
        Assert.Contains("also when moved to OneDrive", known.TextContent, StringComparison.Ordinal);
        Assert.Equal(["Desktop", "Documents"], Checked(cut));
        await Box(cut, "Desktop").ChangeAsync(new ChangeEventArgs { Value = false });
        await Box(cut, "Downloads").ChangeAsync(new ChangeEventArgs { Value = true });
        Assert.Equal(["Documents", "Downloads"], Checked(cut));

        // Without any folder the step does not go on.
        await Box(cut, "Documents").ChangeAsync(new ChangeEventArgs { Value = false });
        await Box(cut, "Downloads").ChangeAsync(new ChangeEventArgs { Value = false });
        await cut.FindAll("textarea").First(t => t.TextContent.Contains("Data", StringComparison.Ordinal) || t.GetAttribute("value")?.Contains("Data", StringComparison.Ordinal) == true).ChangeAsync(new ChangeEventArgs { Value = string.Empty });
        await Button(cut, "Next").ClickAsync(new MouseEventArgs());
        Assert.Contains("Choose a known folder or enter a folder.", cut.Markup, StringComparison.Ordinal);

        await Box(cut, "Documents").ChangeAsync(new ChangeEventArgs { Value = true });
        await Box(cut, "Downloads").ChangeAsync(new ChangeEventArgs { Value = true });
        await Button(cut, "Next").ClickAsync(new MouseEventArgs());
        await Button(cut, "Next").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Assert.Contains("folders, file by file: Documents, Downloads of every profile", cut.Markup, StringComparison.Ordinal));
        await Button(cut, "Save job").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Assert.Contains(_api.Changes, c => c.StartsWith($"PUT api/jobs/{JobId} ", StringComparison.Ordinal)));
        var computer = JsonNode.Parse(_api.Changes.Single(c => c.StartsWith("PUT", StringComparison.Ordinal)).Split(' ', 3)[2])!["computer"]!;
        Assert.Equal(["Documents", "Downloads"], computer["knownFolders"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Empty(computer["folders"]!.AsArray());
    }

    private static List<string> Checked(IRenderedComponent<JobEditor> cut) =>
        [.. cut.Find("[data-testid='known-folders']").QuerySelectorAll("label").Where(l => l.QuerySelector("input")?.HasAttribute("checked") == true).Select(l => l.TextContent.Trim())];

    private static AngleSharp.Dom.IElement Box(IRenderedComponent<JobEditor> cut, string name) =>
        cut.Find("[data-testid='known-folders']").QuerySelectorAll("label").Single(l => l.TextContent.Trim() == name).QuerySelector("input")!;

    [Fact]
    public void The_settings_dialog_starts_from_the_job_resets_to_it_and_refuses_sql_server_backups_without_an_account()
    {
        var job = new JobVmDefaults(true, GuestFailurePolicies.CrashConsistentWithWarning, GuestProcessingModes.Vss, null, null, false, false, 60, []);
        JobObjectSettingsDto? applied = new();
        Render<MudPopoverProvider>();
        var dialogs = Render<MudDialogProvider>();
        Render<VmSettingsDialog>(p => p
            .Add(d => d.Visible, true)
            .Add(d => d.VmName, "app01")
            .Add(d => d.Job, job)
            .Add(d => d.Settings, new JobObjectSettingsDto { GuestFailurePolicy = GuestFailurePolicies.FailVm, SqlLogBackup = true })
            .Add(d => d.SqlAccounts, new List<(Guid, string)> { (SqlLogin, "bdfu_sql (SQL login)") })
            .Add(d => d.OnApply, s => applied = s));

        // The dialog shows in the provider.
        dialogs.WaitForAssertion(() => Assert.Contains("Settings of app01", dialogs.Markup, StringComparison.Ordinal));
        Assert.Contains("As in the job (on)", dialogs.Markup, StringComparison.Ordinal);

        // Log backups on for the VM, no account anywhere: Apply is off and the account field says why.
        dialogs.FindAll(".mud-tab").Single(t => t.TextContent.Trim() == "SQL Server").Click();
        dialogs.WaitForAssertion(() => Assert.Contains("SQL Server backups need an account", dialogs.Markup, StringComparison.Ordinal));
        Assert.True(dialogs.FindAll("button").Single(b => b.TextContent.Trim() == "Apply").HasAttribute("disabled"));

        // Back to the job: nothing differs, so nothing is kept.
        dialogs.FindAll("button").Single(b => b.TextContent.Trim() == "Reset to the job").Click();
        dialogs.WaitForAssertion(() => Assert.False(dialogs.FindAll("button").Single(b => b.TextContent.Trim() == "Apply").HasAttribute("disabled")));
        dialogs.FindAll("button").Single(b => b.TextContent.Trim() == "Apply").Click();
        Assert.Null(applied);
    }

    [Fact]
    public void The_disks_tab_lists_the_vms_disks_from_its_platform_and_applies_the_ones_left_out()
    {
        _api.Answers[$"api/connections/{PoolId}/vms/vm-1/disks"] = new List<VmDiskDto>
        {
            new("0", "vdi-0", "app01 system", 32L << 30, true, "SR 1", null),
            new("1", "vdi-1", "app01 data", 100L << 30, false, "SR 1", null),
            new("2", "vdi-2", "app01 swap [NOBAK]", 4L << 30, false, "SR 1", "its name contains [NOBAK]"),
        };
        var job = new JobVmDefaults(false, GuestFailurePolicies.CrashConsistentWithWarning, GuestProcessingModes.Vss, null, null, false, false, 60, []);
        JobObjectSettingsDto? applied = null;
        Render<MudPopoverProvider>();
        var dialogs = Render<MudDialogProvider>();
        Render<VmSettingsDialog>(p => p
            .Add(d => d.Visible, true)
            .Add(d => d.VmName, "app01")
            .Add(d => d.Job, job)
            .Add(d => d.ConnectionId, PoolId)
            .Add(d => d.VmId, "vm-1")
            .Add(d => d.OnApply, s => applied = s));
        dialogs.WaitForAssertion(() => Assert.Contains("Settings of app01", dialogs.Markup, StringComparison.Ordinal));

        dialogs.FindAll(".mud-tab").Single(t => t.TextContent.Trim() == "Disks").Click();
        dialogs.WaitForAssertion(() => Assert.Contains("app01 data", dialogs.Markup, StringComparison.Ordinal));
        Assert.Contains("Never backed up: its name contains [NOBAK].", dialogs.Markup, StringComparison.Ordinal);
        Assert.Contains("System disk", DiskRow(dialogs, "app01 system").TextContent, StringComparison.Ordinal);

        // Leave out selected disks: nothing is chosen yet, so Apply waits.
        dialogs.FindAll("input[type=radio]").Single(r => r.ParentElement!.ParentElement!.TextContent.Contains("Leave out selected disks", StringComparison.Ordinal)).Click();
        dialogs.WaitForAssertion(() => Assert.Contains("Choose the disks to leave out", dialogs.Markup, StringComparison.Ordinal));
        Assert.True(DialogButton(dialogs, "Apply").HasAttribute("disabled"));
        Assert.True(DiskRow(dialogs, "app01 swap [NOBAK]").QuerySelector("input[type=checkbox]")!.HasAttribute("disabled"));

        // The system disk left out: the dialog warns that the VM would not start after a restore.
        DiskRow(dialogs, "app01 system").QuerySelector("input[type=checkbox]")!.Change(true);
        dialogs.WaitForAssertion(() => Assert.Contains("The system disk is left out", dialogs.Markup, StringComparison.Ordinal));
        DiskRow(dialogs, "app01 system").QuerySelector("input[type=checkbox]")!.Change(false);
        DiskRow(dialogs, "app01 data").QuerySelector("input[type=checkbox]")!.Change(true);
        dialogs.WaitForAssertion(() => Assert.DoesNotContain("The system disk is left out", dialogs.Markup, StringComparison.Ordinal));
        Assert.Contains("Left out", DiskRow(dialogs, "app01 data").TextContent, StringComparison.Ordinal);

        DialogButton(dialogs, "Apply").Click();

        Assert.NotNull(applied);
        Assert.Equal(DiskSelections.Exclude, applied.Disks);
        Assert.Equal([new JobExcludedDiskDto("1", "vdi-1", "app01 data", 100L << 30)], applied.ExcludedDisks!);
    }

    [Fact]
    public void The_settings_dialog_of_a_vm_closes_with_cancel_and_with_apply()
    {
        Job(PoolId, new JobObjectDto("vm-1", "app01"), new JobObjectDto("vm-2", "app02"));
        Render<MudPopoverProvider>();
        var dialogs = Render<MudDialogProvider>();
        var cut = Render<JobEditor>(p => p.Add(e => e.Id, JobId));
        cut.WaitForAssertion(() => Assert.Contains("Nightly", cut.Markup, StringComparison.Ordinal));
        Button(cut, "Next").Click();
        cut.WaitForAssertion(() => Button(cut, "Selected (2)").Click());

        foreach (var close in new[] { "Cancel", "Apply", "Cancel" })
        {
            Row(cut, "app01").QuerySelectorAll("button").Single(b => b.TextContent.Trim() == "Settings").Click();
            dialogs.WaitForAssertion(() => Assert.Contains("Settings of app01", dialogs.Markup, StringComparison.Ordinal));

            dialogs.FindAll("button").Single(b => b.TextContent.Trim() == close).Click();

            dialogs.WaitForAssertion(() => Assert.DoesNotContain("Settings of app01", dialogs.Markup, StringComparison.Ordinal));
        }
    }

    private static AngleSharp.Dom.IElement DiskRow(IRenderedComponent<MudDialogProvider> dialogs, string name) =>
        dialogs.FindAll("tbody tr").Single(r => r.Children.Any(c => c.TextContent.Trim().StartsWith(name, StringComparison.Ordinal)));

    private static AngleSharp.Dom.IElement DialogButton(IRenderedComponent<MudDialogProvider> dialogs, string text) =>
        dialogs.FindAll("button").Single(b => b.TextContent.Trim() == text);

    private void Job(Guid connection, params JobObjectDto[] objects) =>
        _api.Answers[$"api/jobs/{JobId}"] = new JobDto(
            JobId, "Nightly", null, true, connection, "Lab pool", RepositoryId, "Local", 7, new ScheduleDto("Daily", "22:00", [], "UTC"), objects, null, null, null, false,
            2, 4, 2, "Automatic", 2, true, GuestFailurePolicies.CrashConsistentWithWarning, null);

    private static InventoryItemDto Vm(string id, string name) =>
        new("Vm", id, name, null, new Dictionary<string, string> { ["powerState"] = "Running", ["diskCount"] = "1", ["diskBytes"] = (8L << 30).ToString(System.Globalization.CultureInfo.InvariantCulture) });

    private static AngleSharp.Dom.IElement Button(IRenderedComponent<JobEditor> cut, string text) =>
        cut.FindAll("button").First(b => b.TextContent.Trim() == text);

    private static List<string> SelectedNames(IRenderedComponent<JobEditor> cut) =>
        [.. cut.FindAll("tbody tr").Where(r => r.QuerySelector("button[aria-label='Start later']") is not null).Select(r => Text(r.Children[1]))];

    private static AngleSharp.Dom.IElement Row(IRenderedComponent<JobEditor> cut, string name) =>
        cut.FindAll("tbody tr").Single(r => r.QuerySelector("button[aria-label='Start later']") is not null && Text(r.Children[1]) == name);

    /// <summary>The name in a cell, without the chips after it.</summary>
    private static string Text(AngleSharp.Dom.IElement cell) => cell.ChildNodes.OfType<AngleSharp.Dom.IText>().FirstOrDefault(t => t.Text.Trim().Length > 0)?.Text.Trim() ?? string.Empty;

    private sealed class FakeApi : HttpMessageHandler
    {
        public Dictionary<string, object> Answers { get; } = new(StringComparer.Ordinal);

        public List<string> Changes { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            if (request.Method != HttpMethod.Get)
            {
                lock (Changes)
                {
                    Changes.Add($"{request.Method} {path} {request.Content?.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult()}");
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }

            return Task.FromResult(Answers.TryGetValue(path, out var answer)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(answer, answer.GetType()) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
