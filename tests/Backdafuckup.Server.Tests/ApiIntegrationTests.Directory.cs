using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>Sign-in through Active Directory (spec 2026-11-22-2200, phase D) against a fake directory.</summary>
public sealed partial class ApiIntegrationTests
{
    private const string Ro = "CN=bdfu-ReadOnly,OU=Groups,DC=corp,DC=example";
    private const string Ops = "CN=bdfu-Operators,OU=Groups,DC=corp,DC=example";
    private const string Devs = "CN=Developers,OU=Groups,DC=corp,DC=example";

    private readonly FakeDirectory _directory = new();

    [Fact]
    public async Task Directory_accounts_sign_in_with_the_role_of_their_groups_and_lose_it_at_the_re_check()
    {
        var admin = await SignedInClientAsync();
        var dev = await Read<ObjectGroupDto>(admin.PostAsJsonAsync("/api/object-groups", new SaveObjectGroupDto("dev-sql", null, [new ObjectGroupMemberDto("vm-dev", "SQLEXPRESS")], []), Ct));
        AdSettingsDto Settings(Guid? lookup = null) => new(true, "corp.example", ["dc1.corp.example"], false, null,
            new Dictionary<string, string> { [UserRoles.ReadOnly] = Ro, [UserRoles.Operator] = Ops }, [new ScopedRoleValueDto(Devs, UserRoles.SqlPublisher, dev.Id)], lookup);

        // Checked before saving.
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/sign-in-sources/ad", Settings() with { Domain = "not a domain" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/sign-in-sources/ad",
            Settings() with { ScopedGroups = [new ScopedRoleValueDto(Devs, UserRoles.SqlPublisher, Guid.NewGuid())] }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/sign-in-sources/ad", Settings() with { PinnedKeys = ["abc"] }, Ct)).StatusCode);
        var saved = await Read<AdSettingsDto>(admin.PutAsJsonAsync("/api/sign-in-sources/ad", Settings(), Ct));
        Assert.Equal("dev-sql", Assert.Single(saved.ScopedGroups!).GroupName);
        Assert.Equal("corp.example", (await admin.GetFromJsonAsync<SignInSourcesDto>("/api/auth/sources", Ct))!.DirectoryDomain);
        Assert.Contains("directory group " + Devs + ": SQL publisher", (await admin.GetFromJsonAsync<List<ObjectGroupDto>>("/api/object-groups", Ct))!.Single().UsedBy);

        _directory.Add("olaf", "olaf-password", [Ops]);
        _directory.Add("vera", "vera-password", [Ro]);
        _directory.Add("dora", "dora-password", [Devs]);
        _directory.Add("nina", "nina-password", []);
        _directory.Add("dis", "dis-password", [Ro], disabled: true);

        // Olaf, in the operators' group, signs in as DOMAIN\user and becomes olaf@corp.example with that role.
        var olaf = await DirectorySignInAsync(@"CORP\olaf", "olaf-password");
        Assert.Equal(UserRoles.Operator, UserRoles.Highest((await olaf.GetFromJsonAsync<CurrentUserDto>("/api/auth/me", Ct))!.Roles));
        var olafRow = (await admin.GetFromJsonAsync<List<UserDto>>("/api/users", Ct))!.Single(u => u.UserName == "olaf@corp.example");
        Assert.Equal((UserSources.ActiveDirectory, UserRoles.Operator, "Olaf (directory)"), (olafRow.Source, olafRow.Role, olafRow.DisplayName));

        // Dora's only group gives SQL publisher on dev-sql: no global role.
        var dora = await DirectorySignInAsync("dora@corp.example", "dora-password");
        var me = (await dora.GetFromJsonAsync<CurrentUserDto>("/api/auth/me", Ct))!;
        Assert.Empty(me.Roles);
        Assert.Equal([UserRoles.SqlPublisher], me.ScopedRoles);
        Assert.Equal(ScopedRoleSources.Directory, (await admin.GetFromJsonAsync<List<UserDto>>("/api/users", Ct))!.Single(u => u.UserName == "dora@corp.example").Scoped!.Single().Source);

        // Refused: in no group, disabled, wrong password; the local administrator still signs in locally.
        await RefusedAsync("nina", "nina-password", HttpStatusCode.Forbidden, "is not in any backdafuckup group of the directory");
        await RefusedAsync("dis", "dis-password", HttpStatusCode.Forbidden, "is disabled");
        await RefusedAsync("vera", "wrong", HttpStatusCode.Unauthorized, "Invalid user name or password.");
        Assert.DoesNotContain((await admin.GetFromJsonAsync<List<UserDto>>("/api/users", Ct))!, u => u.UserName is "nina@corp.example" or "dis@corp.example");
        await SignInAsync("admin", "correct horse battery");

        // Without a lookup account a directory user gets no API token.
        using (var refused = await olaf.PostAsJsonAsync("/api/tokens", new CreateApiTokenDto("script", 1), Ct))
        {
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Contains("only when a lookup account re-checks", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        // With one, Olaf gets a token; taken out of the operators' group, the re-check takes his role away and the token stops acting.
        var lookup = await Read<WindowsCredentialDto>(admin.PostAsJsonAsync("/api/credentials", new SaveWindowsCredentialDto(@"CORP\bdfu-lookup", "lookup-password", "directory lookup"), Ct));
        _directory.Add("bdfu-lookup", "lookup-password", []);
        await Ok(admin.PutAsJsonAsync("/api/sign-in-sources/ad", Settings(lookup.Id), Ct));
        var token = await Read<CreatedApiTokenDto>(olaf.PostAsJsonAsync("/api/tokens", new CreateApiTokenDto("script", 1), Ct));
        using var script = _factory!.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        script.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        Assert.Equal(HttpStatusCode.OK, (await script.GetAsync("/api/jobs", Ct)).StatusCode);

        var recheck = _factory.Services.GetRequiredService<DirectoryRecheck>();
        Assert.Equal(0, await recheck.RunOnceAsync(Ct));
        _directory.SetGroups("olaf", []);
        _directory.SetGroups("dora", [Devs, Ro]);
        Assert.Equal(2, await recheck.RunOnceAsync(Ct));
        Assert.Equal(HttpStatusCode.Forbidden, (await script.GetAsync("/api/jobs", Ct)).StatusCode);
        var rows = (await admin.GetFromJsonAsync<List<UserDto>>("/api/users", Ct))!;
        Assert.Null(rows.Single(u => u.UserName == "olaf@corp.example").Role);
        Assert.Equal(UserRoles.ReadOnly, rows.Single(u => u.UserName == "dora@corp.example").Role);
        Assert.Equal(@"CORP\bdfu-lookup", _directory.LastLookupBy);

        // A disabled account loses its roles at the next re-check too.
        _directory.Disable("dora");
        Assert.Equal(1, await recheck.RunOnceAsync(Ct));
        rows = (await admin.GetFromJsonAsync<List<UserDto>>("/api/users", Ct))!;
        Assert.Null(rows.Single(u => u.UserName == "dora@corp.example").Role);
        Assert.Empty(rows.Single(u => u.UserName == "dora@corp.example").Scoped!);

        // Too many failures for one name (one above, nine here): it waits, even with the right password.
        for (var i = 0; i < 9; i++)
        {
            await RefusedAsync("vera", "wrong", HttpStatusCode.Unauthorized, "Invalid");
        }

        await RefusedAsync("vera", "vera-password", HttpStatusCode.TooManyRequests, "Too many failed sign-ins for vera");

        var audit = await AuditAsync(admin, page => page.Entries.Any(e => e.Action == "users.directory-recheck"));
        Assert.Contains(audit, e => (e.Action, e.Via, e.UserName, e.Result, e.Role) == ("auth.sign-in", "ad", "olaf@corp.example", "succeeded", UserRoles.Operator));
        Assert.Contains(audit, e => (e.Action, e.Via, e.UserName, e.Result) == ("auth.sign-in", "ad", "nina", "failed"));
        Assert.Contains(audit, e => e.Action == "users.directory-recheck" && e.TargetName == "olaf@corp.example");
    }

    private async Task<HttpClient> DirectorySignInAsync(string name, string password)
    {
        var client = NewClient();
        using var response = await client.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(name, password), Ct);
        Assert.True(response.StatusCode == HttpStatusCode.NoContent, $"{name}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
        return client;
    }

    private async Task RefusedAsync(string name, string password, HttpStatusCode status, string reason)
    {
        using var response = await NewClient().PostAsJsonAsync("/api/auth/login", new LoginRequestDto(name, password), Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == status, $"{name}: {(int)response.StatusCode} {text}");
        Assert.Contains(reason, text, StringComparison.Ordinal);
    }

    /// <summary>A directory in memory: users with a password, groups (as DNs) and a disabled flag.</summary>
    private sealed class FakeDirectory : IDirectoryClient
    {
        private readonly ConcurrentDictionary<string, (string Password, DirectoryUser User)> _users = new(StringComparer.OrdinalIgnoreCase);

        public string? LastLookupBy { get; private set; }

        public void Add(string sam, string password, IReadOnlyList<string> groups, bool disabled = false) =>
            _users[sam] = (password, new DirectoryUser(Guid.NewGuid(), $"CN={sam},OU=Users,DC=corp,DC=example", sam, $"{sam}@corp.example",
                $"{char.ToUpperInvariant(sam[0])}{sam[1..]} (directory)", disabled, groups));

        public void SetGroups(string sam, IReadOnlyList<string> groups) => _users[sam] = (_users[sam].Password, _users[sam].User with { Groups = groups });

        public void Disable(string sam) => _users[sam] = (_users[sam].Password, _users[sam].User with { Disabled = true });

        public Task<DirectoryUser> SignInAsync(AdSettings settings, string userName, string password, CancellationToken cancellationToken)
        {
            var sam = LdapDirectoryClient.Names(userName, settings.Domain).Sam;
            return _users.TryGetValue(sam, out var found) && found.Password == password
                ? Task.FromResult(found.User with { Groups = Configured(settings, found.User.Groups) })
                : throw new DirectoryException(DirectoryFailure.Credentials, "Invalid user name or password.");
        }

        public Task<DirectoryUser?> LookupAsync(AdSettings settings, string bindName, string password, Guid objectGuid, CancellationToken cancellationToken)
        {
            if (!_users.TryGetValue(LdapDirectoryClient.Names(bindName, settings.Domain).Sam, out var lookup) || lookup.Password != password)
            {
                throw new DirectoryException(DirectoryFailure.Credentials, "Invalid user name or password.");
            }

            LastLookupBy = bindName;
            var user = _users.Values.Select(v => v.User).FirstOrDefault(u => u.ObjectGuid == objectGuid);
            return Task.FromResult(user is null ? null : user with { Groups = Configured(settings, user.Groups) });
        }

        public Task<AdTestResultDto> TestAsync(AdSettings settings, string? bindName, string? password, CancellationToken cancellationToken) =>
            Task.FromResult(new AdTestResultDto(true, ["fake directory"], []));

        private static List<string> Configured(AdSettings settings, IReadOnlyList<string> groups) =>
            [.. settings.GroupDns().Where(dn => groups.Contains(dn, StringComparer.OrdinalIgnoreCase))];
    }
}
