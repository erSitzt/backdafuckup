using System.Net;
using AngleSharp.Dom;
using System.Net.Http.Json;
using System.Text.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Web.Pages;
using Backdafuckup.Web.Services;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;

namespace Backdafuckup.Web.Tests;

/// <summary>Settings: the sign-in sources (Active Directory, identity provider) on tabs of their own, apart from Users &amp; Roles.</summary>
public sealed class SettingsPageTests : BunitContext
{
    private static readonly Guid Group = Guid.Parse("01a1f31e-0000-7000-8000-0000000000d1");
    private readonly FakeApi _api = new();

    public SettingsPageTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddSingleton(new ApiClient(new HttpClient(_api) { BaseAddress = new Uri("https://backup.test/") }));
        Services.AddScoped<HelpState>();
        TestAuth.SignedIn(Services);
    }

    [Fact]
    public void The_key_ring_tab_says_that_the_last_export_lacks_a_key_and_exports_only_with_a_long_enough_passphrase_given_twice()
    {
        Render<MudPopoverProvider>();
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo("/administration/settings?tab=key-ring");
        var cut = Render<Settings>();
        cut.WaitForAssertion(() => Assert.Contains("The key ring has a key that the last export lacks", cut.Markup, StringComparison.Ordinal));
        Assert.Contains("1 key(s)", cut.Markup, StringComparison.Ordinal);
        IElement Export() => cut.FindAll("button").Single(b => b.TextContent.Trim() == "Export");
        Assert.True(Export().HasAttribute("disabled"));

        var fields = cut.FindAll("input[type=password]");
        fields[0].Input("correct horse battery");
        cut.FindAll("input[type=password]")[1].Input("correct horse batter");
        Assert.True(Export().HasAttribute("disabled"));
        Assert.Contains("The two passphrases differ.", cut.Markup, StringComparison.Ordinal);
        cut.FindAll("input[type=password]")[1].Input("correct horse battery");
        Assert.False(Export().HasAttribute("disabled"));
    }

    [Fact]
    public void The_sign_in_sources_are_tabs_and_save_their_own_settings()
    {
        Render<MudPopoverProvider>();
        var cut = Render<Settings>();
        cut.WaitForAssertion(() => Assert.Contains("Sign-in through Active Directory", cut.Markup, StringComparison.Ordinal));
        Assert.Equal(["Active Directory sign-in (on)", "Identity provider sign-in", "Sessions", "Key ring (not exported)", "Keys", "Updates"], cut.FindAll(".mud-tab").Select(t => t.TextContent.Trim()));
        Assert.Equal("corp.example", cut.Find("input[placeholder='corp.example']").GetAttribute("value"));

        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Save").Click();
        cut.WaitForAssertion(() => Assert.NotNull(_api.SavedAd));
        var saved = _api.SavedAd!.RootElement;
        Assert.Equal("corp.example", saved.GetProperty("domain").GetString());
        Assert.Equal("CN=Developers,OU=Groups,DC=corp,DC=example", saved.GetProperty("scopedGroups")[0].GetProperty("value").GetString());

        cut.FindAll(".mud-tab").Single(t => t.TextContent.Contains("Identity provider", StringComparison.Ordinal)).Click();
        cut.WaitForAssertion(() => Assert.Contains("Sign-in through an identity provider", cut.Markup, StringComparison.Ordinal));
        Assert.Contains("https://backup.test/signin-oidc", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void The_updates_tab_switches_the_check_off_and_saves_another_repository()
    {
        Render<MudPopoverProvider>();
        Render<MudSnackbarProvider>();
        var cut = Render<Settings>();
        cut.WaitForAssertion(() => Assert.Contains(cut.FindAll(".mud-tab"), t => t.TextContent.Trim() == "Updates"));
        cut.FindAll(".mud-tab").Single(t => t.TextContent.Trim() == "Updates").Click();
        cut.WaitForAssertion(() => Assert.Contains("asks GitHub for the newest release", cut.Find("[data-testid='updates-tab']").TextContent, StringComparison.Ordinal));
        IElement Save() => cut.Find("[data-testid='updates-tab']").QuerySelectorAll("button").Single(b => b.TextContent.Trim() == "Save");
        Assert.True(Save().HasAttribute("disabled"));
        Assert.Equal("Not checked yet.", cut.Find("[data-testid='updates-last-check']").TextContent.Replace("Check now", string.Empty).Trim());
        cut.Find("[data-testid='updates-last-check'] button").Click();
        cut.WaitForAssertion(() => Assert.Contains("newest release 0.4.0, newer than this server", cut.Find("[data-testid='updates-last-check']").TextContent, StringComparison.Ordinal));

        cut.Find("[data-testid='updates-tab'] input[type=checkbox]").Change(false);
        cut.WaitForAssertion(() => Assert.Equal(new UpdateSettingsDto(false, "erSitzt/backdafuckup"), _api.SavedUpdates));
        cut.WaitForAssertion(() => Assert.Contains(cut.FindAll(".mud-tab"), t => t.TextContent.Trim() == "Updates (off)"));

        cut.Find("[data-testid='updates-tab'] input:not([type=checkbox])").Change("example/fork");
        Assert.False(Save().HasAttribute("disabled"));
        Save().Click();
        cut.WaitForAssertion(() => Assert.Equal(new UpdateSettingsDto(false, "example/fork"), _api.SavedUpdates));
    }

    [Fact]
    public void The_keys_tab_lists_what_uses_each_key_warns_of_undownloaded_key_files_and_names_the_keys_repositories_ask_for()
    {
        Render<MudPopoverProvider>();
        Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().NavigateTo("/administration/settings?tab=keys");
        var cut = Render<Settings>();
        cut.WaitForAssertion(() => Assert.Contains("Vault", cut.Find("[data-testid='keys-tab']").TextContent, StringComparison.Ordinal));
        var tab = cut.Find("[data-testid='keys-tab']").TextContent;
        Assert.Contains("pool Weekly, repository Offsite", tab, StringComparison.Ordinal);
        Assert.Contains("not used", tab, StringComparison.Ordinal);
        Assert.Contains("Spare: the key file was not downloaded yet", tab, StringComparison.Ordinal);
        Assert.Contains("need the key(s) 9C1D-0000-0000-0002", cut.Find("[data-testid='keys-wanted']").TextContent, StringComparison.Ordinal);
        Assert.Single(cut.FindAll("[data-testid='keys-tab'] button"), b => b.TextContent.Contains("Key file (once)", StringComparison.Ordinal));
    }

    [Fact]
    public void A_refusal_is_shown_instead_of_the_settings()
    {
        _api.Refuse = true;
        var cut = Render<Settings>();
        cut.WaitForAssertion(() => Assert.Contains("it needs Administrator", cut.Markup, StringComparison.Ordinal));
        Assert.Empty(cut.FindAll(".mud-tab"));
    }

    private sealed class FakeApi : HttpMessageHandler
    {
        public bool Refuse { get; set; }

        public JsonDocument? SavedAd { get; private set; }

        public UpdateSettingsDto? SavedUpdates { get; private set; }

        private static UpdateStatusDto Status(bool checkedNow) =>
            new("0.3.0", false, true, "erSitzt/backdafuckup", checkedNow ? "0.4.0" : null, null, null, null, null, checkedNow,
                checkedNow ? new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.Zero) : null, null);


        public KeyRingStatusDto KeyRing { get; set; } = new(2, DateTimeOffset.Parse("2026-11-02T08:00:00Z"), false, DateTimeOffset.Parse("2026-10-01T08:00:00Z"), "admin", 1, false, 12);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            if (Refuse && path.StartsWith("api/sign-in-sources", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = JsonContent.Create(new { title = "Your role Read-only does not allow GET /api/sign-in-sources/ad; it needs Administrator." }),
                };
            }

            var ad = new AdSettingsDto(true, "corp.example", ["dc1.corp.example"], false, null,
                new Dictionary<string, string> { [UserRoles.Operator] = "CN=bdfu-Operator,OU=Groups,DC=corp,DC=example" },
                [new ScopedRoleValueDto("CN=Developers,OU=Groups,DC=corp,DC=example", UserRoles.SqlPublisher, Group, "dev-sql")]);
            object? answer = (request.Method.Method, path) switch
            {
                ("GET", "api/object-groups") => new List<ObjectGroupDto> { new(Group, "dev-sql", null, [], [], 0, []) },
                ("GET", "api/credentials") => new List<WindowsCredentialDto>(),
                ("GET", "api/settings/data-path") => new DataPathSettingsDto(true),
                ("GET", "api/settings/key-ring") => KeyRing,
                ("GET", "api/settings/updates") => SavedUpdates ?? new UpdateSettingsDto(true, "erSitzt/backdafuckup"),
                ("GET", "api/about/update") => Status(checkedNow: false),
                ("POST", "api/about/update/check") => Status(checkedNow: true),
                ("GET", "api/sign-in-sources/ad") => ad,
                ("GET", "api/sign-in-sources/oidc") => new OidcSettingsDto(false, "Entra ID", string.Empty, string.Empty, null, false, "roles",
                    new Dictionary<string, string>(), null, "https://backup.test/signin-oidc"),
                ("PUT", "api/sign-in-sources/ad") => ad,
                ("GET", "api/keys") => new List<TapeKeyDto>
                {
                    new(Guid.CreateVersion7(), "Vault", "9C1D-0000-0000-0001", DateTimeOffset.Parse("2026-12-01T08:00:00Z"), true, ["Weekly"]) { Repositories = ["Offsite"] },
                    new(Guid.CreateVersion7(), "Spare", "9C1D-0000-0000-0003", DateTimeOffset.Parse("2026-12-02T08:00:00Z"), false, []),
                },
                ("GET", "api/keys/wanted") => new List<WantedKeyDto> { new("9C1D-0000-0000-0002") },
                _ => null,
            };
            if (request.Method == HttpMethod.Put && path == "api/settings/updates")
            {
                SavedUpdates = await request.Content!.ReadFromJsonAsync<UpdateSettingsDto>(cancellationToken);
                answer = SavedUpdates;
            }

            if (request.Method == HttpMethod.Put && path == "api/sign-in-sources/ad")
            {
                SavedAd = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            }

            return answer is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(answer, answer.GetType()) };
        }
    }
}
