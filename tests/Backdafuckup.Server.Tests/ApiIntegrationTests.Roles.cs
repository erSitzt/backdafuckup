using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Backdafuckup.Server.Tests;

/// <summary>Roles and policies (spec 2026-11-22-2200, phase A).</summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task Every_endpoint_allows_anonymous_access_or_has_a_role_and_every_listed_role_has_its_endpoint()
    {
        await SignedInClientAsync();
        var source = _factory!.Services.GetRequiredService<EndpointDataSource>();
        var problems = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var endpoint in source.Endpoints.OfType<RouteEndpoint>())
        {
            var key = RoleEndpointDataSource.KeyOf(endpoint);
            var anonymous = endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null;
            var policies = endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Where(a => a.Policy is not null).Select(a => a.Policy!).ToList();
            if (key is not null)
            {
                seen.Add(key);
            }

            if (!anonymous && policies.Count == 0)
            {
                problems.Add($"no role: {key ?? endpoint.DisplayName}");
            }

            if (key is not null && EndpointRoles.Policies.TryGetValue(key, out var listed) && listed == EndpointRoles.Anonymous && !anonymous)
            {
                problems.Add($"listed as anonymous but asks for a sign-in: {key}");
            }
        }

        problems.AddRange(EndpointRoles.Policies.Keys.Where(k => !seen.Contains(k)).Select(k => $"listed, no such endpoint: {k}"));
        Assert.True(problems.Count == 0, string.Join("\n", problems.Order(StringComparer.Ordinal)));

    }

    [Fact]
    public async Task Each_role_reaches_what_it_may_and_gets_a_403_naming_the_role_it_needs_otherwise()
    {
        var admin = await SignedInClientAsync();
        var viewer = await ClientWithRoleAsync("viewer", AppRoles.ReadOnly);
        var restorer = await ClientWithRoleAsync("restorer", AppRoles.RestoreOperator);
        var operatorClient = await ClientWithRoleAsync("operator", AppRoles.Operator);
        var nobody = Guid.NewGuid();

        // Read-only and up see the jobs; the enrollment secret only an administrator.
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/jobs", Ct)).StatusCode);
        foreach (var client in new[] { viewer, restorer, operatorClient })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/agents/settings", Ct)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/agents/settings", Ct)).StatusCode);

        // Running a job needs Operator: the others get a 403 that names their role and the one needed; an operator gets
        // through to the job (which does not exist).
        using (var refused = await viewer.PostAsJsonAsync($"/api/jobs/{nobody}/run", new RunJobDto(), Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Contains("Your role Read-only does not allow POST /api/jobs/{id:guid}/run; it needs Operator (or Operator on an object group).", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await restorer.PostAsJsonAsync($"/api/jobs/{nobody}/run", new RunJobDto(), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await operatorClient.PostAsJsonAsync($"/api/jobs/{nobody}/run", new RunJobDto(), Ct)).StatusCode);

        // Restores need Restore operator; deleting a restore point Administrator.
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/restores", new RestoreRequestDto { RestorePointId = nobody }, Ct)).StatusCode);
        Assert.NotEqual(HttpStatusCode.Forbidden, (await restorer.PostAsJsonAsync("/api/restores", new RestoreRequestDto { RestorePointId = nobody }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/file-restore/mounts", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await restorer.GetAsync("/api/file-restore/mounts", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await operatorClient.DeleteAsync($"/api/restore-points/{nobody}", Ct)).StatusCode);
        Assert.NotEqual(HttpStatusCode.Forbidden, (await admin.DeleteAsync($"/api/restore-points/{nobody}", Ct)).StatusCode);

        // Everyone signed in has the live updates, the API reference and their own tokens.
        Assert.Equal(HttpStatusCode.OK, (await viewer.PostAsync("/hubs/live/negotiate?negotiateVersion=1", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/tokens", Ct)).StatusCode);

        // A read-only user's token acts with that role: it reads, but cannot run a job.
        var token = await Read<CreatedApiTokenDto>(viewer.PostAsJsonAsync("/api/tokens", new CreateApiTokenDto("script", 1), Ct));
        using var script = _factory!.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        script.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        Assert.Equal(HttpStatusCode.OK, (await script.GetAsync("/api/jobs", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await script.PostAsJsonAsync($"/api/jobs/{nobody}/run", new RunJobDto(), Ct)).StatusCode);

        // A restore operator stops restores, not backups.
        Guid backup, restore;
        await using (var db = await _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(Ct))
        {
            var sessions = new[] { SessionKind.Backup, SessionKind.FileRestore }.Select(kind => new SessionEntity
            {
                Kind = kind, Name = $"{kind} for the role test", TriggeredBy = "test", State = SessionState.Running, CreatedUtc = DateTimeOffset.UtcNow,
            }).ToList();
            db.Sessions.AddRange(sessions);
            await db.SaveChangesAsync(Ct);
            (backup, restore) = (sessions[0].Id, sessions[1].Id);
        }

        using (var refused = await restorer.PostAsync($"/api/sessions/{backup}/stop", null, Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Contains("stops restore sessions only; this is a Backup session, which needs Operator.", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        Assert.NotEqual(HttpStatusCode.Forbidden, (await restorer.PostAsync($"/api/sessions/{restore}/stop", null, Ct)).StatusCode);
        Assert.NotEqual(HttpStatusCode.Forbidden, (await operatorClient.PostAsync($"/api/sessions/{backup}/stop", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync($"/api/sessions/{restore}/stop", null, Ct)).StatusCode);
    }

    [Fact]
    public async Task Administrators_manage_users_and_the_last_local_administrator_stays_able_to_sign_in()
    {
        var admin = await SignedInClientAsync();
        var me = Assert.Single((await admin.GetFromJsonAsync<List<UserDto>>("/api/users", Ct))!);
        Assert.Equal(("admin", UserSources.Local, UserRoles.Administrator, true, false), (me.UserName, me.Source, me.Role, me.IsYou, me.Locked));
        Assert.NotNull(me.LastSignInUtc);

        // A new read-only user signs in; users are for administrators only.
        var created = await Read<UserDto>(admin.PostAsJsonAsync("/api/users", new CreateUserDto("viewer", "Vera Viewer", "correct horse battery", UserRoles.ReadOnly), Ct));
        using (var weak = await admin.PostAsJsonAsync("/api/users", new CreateUserDto("weak", null, "short", UserRoles.ReadOnly), Ct))
        {
            Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
        }

        var viewer = await SignInAsync("viewer", "correct horse battery");
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/users", Ct)).StatusCode);
        var token = await Read<CreatedApiTokenDto>(viewer.PostAsJsonAsync("/api/tokens", new CreateApiTokenDto("script", 1), Ct));
        using var script = _factory!.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        script.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        Assert.Equal(HttpStatusCode.Forbidden, (await script.PostAsJsonAsync($"/api/jobs/{Guid.NewGuid()}/run", new RunJobDto(), Ct)).StatusCode);

        // A new role: the token acts with it at once, a new sign-in too.
        (await admin.PutAsJsonAsync($"/api/users/{created.Id}/role", new SetUserRoleDto(UserRoles.Operator), Ct)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await script.PostAsJsonAsync($"/api/jobs/{Guid.NewGuid()}/run", new RunJobDto(), Ct)).StatusCode);
        viewer = await SignInAsync("viewer", "correct horse battery");
        Assert.Equal(HttpStatusCode.NotFound, (await viewer.PostAsJsonAsync($"/api/jobs/{Guid.NewGuid()}/run", new RunJobDto(), Ct)).StatusCode);

        // The last local administrator keeps the role, cannot be locked, and nobody deletes themselves.
        using (var demote = await admin.PutAsJsonAsync($"/api/users/{me.Id}/role", new SetUserRoleDto(UserRoles.Operator), Ct))
        {
            Assert.Equal(HttpStatusCode.Conflict, demote.StatusCode);
            Assert.Contains("admin is the last local administrator that can sign in, and cannot get another role", await demote.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/users/{me.Id}/lock", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.DeleteAsync($"/api/users/{me.Id}", Ct)).StatusCode);
        (await admin.PutAsJsonAsync($"/api/users/{created.Id}/role", new SetUserRoleDto(UserRoles.Administrator), Ct)).EnsureSuccessStatusCode();
        (await admin.PutAsJsonAsync($"/api/users/{me.Id}/role", new SetUserRoleDto(UserRoles.Operator), Ct)).EnsureSuccessStatusCode();
        admin = await SignInAsync("viewer", "correct horse battery");
        (await admin.PutAsJsonAsync($"/api/users/{me.Id}/role", new SetUserRoleDto(UserRoles.Administrator), Ct)).EnsureSuccessStatusCode();
        admin = await SignInAsync("admin", "correct horse battery");
        (await admin.PutAsJsonAsync($"/api/users/{created.Id}/role", new SetUserRoleDto(UserRoles.ReadOnly), Ct)).EnsureSuccessStatusCode();

        // Locked: no sign-in, no token. Unlocked, a new password from the administrator, then the user's own.
        (await admin.PostAsync($"/api/users/{created.Id}/lock", null, Ct)).EnsureSuccessStatusCode();
        Assert.True((await admin.GetFromJsonAsync<List<UserDto>>("/api/users", Ct))!.Single(u => u.UserName == "viewer").Locked);
        Assert.Equal(HttpStatusCode.Unauthorized, (await script.GetAsync("/api/jobs", Ct)).StatusCode);
        using (var anonymous = NewClient())
        {
            Assert.Equal(HttpStatusCode.Locked, (await anonymous.PostAsJsonAsync("/api/auth/login", new LoginRequestDto("viewer", "correct horse battery"), Ct)).StatusCode);
        }

        (await admin.PostAsync($"/api/users/{created.Id}/unlock", null, Ct)).EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync($"/api/users/{created.Id}/password", new ResetPasswordDto("battery staple horse"), Ct)).EnsureSuccessStatusCode();
        viewer = await SignInAsync("viewer", "battery staple horse");
        using (var wrong = await viewer.PostAsJsonAsync("/api/auth/password", new ChangePasswordDto("not the password", "another long password"), Ct))
        {
            Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        }

        (await viewer.PostAsJsonAsync("/api/auth/password", new ChangePasswordDto("battery staple horse", "another long password"), Ct)).EnsureSuccessStatusCode();
        await SignInAsync("viewer", "another long password");

        // Deleted with its tokens.
        (await admin.DeleteAsync($"/api/users/{created.Id}", Ct)).EnsureSuccessStatusCode();
        Assert.DoesNotContain((await admin.GetFromJsonAsync<List<UserDto>>("/api/users", Ct))!, u => u.UserName == "viewer");
        Assert.Equal(HttpStatusCode.Unauthorized, (await script.GetAsync("/api/jobs", Ct)).StatusCode);

        // On the host, reset-admin makes a local administrator with a new password, printed once.
        var output = new StringWriter();
        var console = Console.Out;
        Console.SetOut(output);
        try
        {
            Assert.Equal(0, await ResetAdmin.RunAsync(_factory.Services, "rescue", _factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger("test")));
        }
        finally
        {
            Console.SetOut(console);
        }

        var password = output.ToString().Trim().Split(' ').Last();
        var rescue = await SignInAsync("rescue", password);
        Assert.Equal(UserRoles.Administrator, (await rescue.GetFromJsonAsync<List<UserDto>>("/api/users", Ct))!.Single(u => u.IsYou).Role);
    }

    private HttpClient NewClient()
    {
        var client = _factory!.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true, BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Add(ApiHeaders.Csrf, "1");
        return client;
    }

    private async Task<HttpClient> SignInAsync(string name, string password)
    {
        var client = NewClient();
        await Ok(client.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(name, password), Ct));
        return client;
    }

    /// <summary>A local user with this role, signed in (after <see cref="SignedInClientAsync"/> has set the server up).</summary>
    private async Task<HttpClient> ClientWithRoleAsync(string name, string role)
    {
        using (var scope = _factory!.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            var user = new AppUser { UserName = name };
            Assert.True((await users.CreateAsync(user, "correct horse battery")).Succeeded);
            Assert.True((await users.AddToRoleAsync(user, role)).Succeeded);
        }

        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true, BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Add(ApiHeaders.Csrf, "1");
        await Ok(client.PostAsJsonAsync("/api/auth/login", new LoginRequestDto(name, "correct horse battery"), Ct));
        return client;
    }
}
