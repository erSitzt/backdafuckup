using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Security;
using Backdafuckup.Testing;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>Sign-in through an identity provider (spec 2026-11-22-2200, phase E) against Keycloak in a container.</summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task A_user_signs_in_through_the_identity_provider_with_the_role_of_their_group_and_one_without_a_mapped_group_is_refused()
    {
        var admin = await SignedInClientAsync();
        await using var keycloak = await KeycloakTestServer.StartAsync(Ct);

        // Not set up: the sign-in page offers nothing, a start goes back with the reason.
        Assert.Null((await admin.GetFromJsonAsync<SignInSourcesDto>("/api/auth/sources", Ct))!.OidcDisplayName);
        var settings = new OidcSettingsDto(true, "Keycloak", keycloak.Authority, KeycloakTestServer.ClientId, KeycloakTestServer.ClientSecret, false, "groups",
            new Dictionary<string, string> { [UserRoles.Operator] = "bdfu-operators", [UserRoles.Administrator] = "bdfu-admins" });
        var test = await Read<OidcTestResultDto>(admin.PostAsJsonAsync("/api/sign-in-sources/oidc/test", settings, Ct));
        Assert.True(test.Ok, test.Message);
        var saved = await Read<OidcSettingsDto>(admin.PutAsJsonAsync("/api/sign-in-sources/oidc", settings, Ct));
        Assert.Equal((true, null, "https://localhost/signin-oidc"), (saved.HasClientSecret, saved.ClientSecret, saved.CallbackUrl));
        var sources = (await admin.GetFromJsonAsync<SignInSourcesDto>("/api/auth/sources", Ct))!;
        Assert.Equal(("Keycloak", "/api/auth/oidc/start"), (sources.OidcDisplayName, sources.OidcStartUrl));

        // Olga's group maps to Operator: she gets the console's cookie with that role, and an API token.
        var olga = await OidcSignInAsync("olga", "olga-password");
        Assert.Equal("/", olga.Landing);
        var me = (await olga.Client.GetFromJsonAsync<CurrentUserDto>("/api/auth/me", Ct))!;
        Assert.Equal(("olga", UserRoles.Operator), (me.UserName, UserRoles.Highest(me.Roles)));
        Assert.Equal(HttpStatusCode.NotFound, (await olga.Client.PostAsJsonAsync($"/api/jobs/{Guid.NewGuid()}/run", new RunJobDto(), Ct)).StatusCode);
        var user = (await admin.GetFromJsonAsync<List<UserDto>>("/api/users", Ct))!.Single(u => u.UserName == "olga");
        Assert.Equal((UserSources.Oidc, UserRoles.Operator, "Olga Operator"), (user.Source, user.Role, user.DisplayName));
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"/api/users/{user.Id}/password", new ResetPasswordDto("battery staple horse"), Ct)).StatusCode);

        // Nora has no mapped group: refused, back on the sign-in page with the reason; no user is made.
        var nora = await OidcSignInAsync("nora", "nora-password");
        Assert.StartsWith("/?signin-error=", nora.Landing, StringComparison.Ordinal);
        Assert.Contains("has none of the values that map to a backdafuckup role in the claim 'groups'", Uri.UnescapeDataString(nora.Landing), StringComparison.Ordinal);
        Assert.DoesNotContain((await admin.GetFromJsonAsync<List<UserDto>>("/api/users", Ct))!, u => u.UserName == "nora");

        // A provider user's token stops working after the idle time without a sign-in.
        var token = await Read<CreatedApiTokenDto>(olga.Client.PostAsJsonAsync("/api/tokens", new CreateApiTokenDto("script", 1), Ct));
        using var script = _factory!.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        script.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        Assert.Equal(HttpStatusCode.OK, (await script.GetAsync("/api/jobs", Ct)).StatusCode);
        await using (var db = await _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(Ct))
        {
            await db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.LastSignInUtc, DateTimeOffset.UtcNow.AddDays(-31)), Ct);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await script.GetAsync("/api/jobs", Ct)).StatusCode);

        var audit = await AuditAsync(admin, page => page.Entries.Count(e => e.Action == "auth.sign-in" && e.Via == "oidc") >= 2);
        Assert.Contains(audit, e => (e.Action, e.Via, e.UserName, e.Result, e.Role) == ("auth.sign-in", "oidc", "olga", "succeeded", UserRoles.Operator));
        Assert.Contains(audit, e => (e.Action, e.Via, e.UserName, e.Result) == ("auth.sign-in", "oidc", "nora", "failed"));
        var change = Assert.Single(audit, e => e.Action == "sign-in-sources.oidc.update");
        Assert.True(System.Text.Json.JsonDocument.Parse(change.Detail!).RootElement.GetProperty("secretChanged").GetBoolean());
        Assert.DoesNotContain(KeycloakTestServer.ClientSecret, change.Detail, StringComparison.Ordinal);
    }

    /// <summary>
    /// A browser's sign-in: the console's start redirects to Keycloak, whose login form is filled in; Keycloak posts the
    /// code back (form_post) to the server's callback, which issues the console's cookie and redirects.
    /// </summary>
    private async Task<(HttpClient Client, string Landing)> OidcSignInAsync(string user, string password)
    {
        var console = _factory!.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true, AllowAutoRedirect = false, BaseAddress = new Uri("https://localhost") });
        console.DefaultRequestHeaders.Add(ApiHeaders.Csrf, "1");
        using var start = await console.GetAsync("/api/auth/oidc/start", Ct);
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        // Keycloak marks its session cookies Secure; a browser keeps them for http://localhost, .NET's cookie container does not:
        // they are passed on by hand.
        using var browser = new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
        using var loginPage = await browser.GetAsync(start.Headers.Location, Ct);
        var page = await loginPage.Content.ReadAsStringAsync(Ct);
        var cookies = string.Join("; ", loginPage.Headers.Where(h => h.Key == "Set-Cookie").SelectMany(h => h.Value).Select(c => c.Split(';')[0]));
        var form = Regex.Match(page, "<form[^>]*id=\"kc-form-login\"[^>]*>").Value;
        var action = WebUtility.HtmlDecode(Regex.Match(form, "action=\"([^\"]+)\"").Groups[1].Value);
        using var post = new HttpRequestMessage(HttpMethod.Post, action)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["username"] = user, ["password"] = password, ["credentialId"] = string.Empty }),
        };
        post.Headers.Add("Cookie", cookies);
        using var login = await browser.SendAsync(post, Ct);
        var back = await login.Content.ReadAsStringAsync(Ct);
        var callback = WebUtility.HtmlDecode(Regex.Match(back, "<form[^>]*action=\"([^\"]+)\"", RegexOptions.IgnoreCase).Groups[1].Value);
        Assert.True(callback.StartsWith("https://localhost/signin-oidc", StringComparison.Ordinal), $"Keycloak did not post back: {(int)login.StatusCode} {back[..Math.Min(300, back.Length)]}");
        var fields = Regex.Matches(back, "<input type=\"hidden\" name=\"([^\"]+)\" value=\"([^\"]*)\"", RegexOptions.IgnoreCase).ToDictionary(m => m.Groups[1].Value, m => WebUtility.HtmlDecode(m.Groups[2].Value));
        using var signedIn = await console.PostAsync("/signin-oidc", new FormUrlEncodedContent(fields), Ct);
        Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
        return (console, signedIn.Headers.Location!.OriginalString);
    }
}
