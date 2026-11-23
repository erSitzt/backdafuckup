using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>The audit log (spec 2026-11-22-2200, phase C).</summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task The_audit_log_records_sign_ins_changes_restores_refusals_and_token_use_without_secrets()
    {
        var admin = await SignedInClientAsync();
        using (var wrong = NewClient())
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await wrong.PostAsJsonAsync("/api/auth/login", new LoginRequestDto("admin", "not the password"), Ct)).StatusCode);
        }

        const string Secret = "Sup3r-Secret-Value-4711";
        (await admin.PostAsJsonAsync("/api/credentials", new SaveWindowsCredentialDto(@"LAB\backup", Secret, "Lab domain"), Ct)).EnsureSuccessStatusCode();
        var missing = Guid.NewGuid();
        await admin.PostAsJsonAsync("/api/restores", new RestoreRequestDto { RestorePointId = missing }, Ct);

        await Read<UserDto>(admin.PostAsJsonAsync("/api/users", new CreateUserDto("viewer", null, "correct horse battery", UserRoles.ReadOnly), Ct));
        var viewer = await SignInAsync("viewer", "correct horse battery");
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync($"/api/jobs/{missing}/run", new RunJobDto(), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/audit", Ct)).StatusCode);
        var token = await Read<CreatedApiTokenDto>(viewer.PostAsJsonAsync("/api/tokens", new CreateApiTokenDto("script", 1), Ct));
        using var script = _factory!.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        script.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        (await script.GetAsync("/api/jobs", Ct)).EnsureSuccessStatusCode();

        var events = await AuditAsync(admin, page => page.Entries.Any(e => e.Action == "tokens.use"));
        var shown = string.Join("\n", events.Select(e => $"{e.Action} | {e.Route} | {e.Result} | {e.Role} | {e.Via} | {e.UserName} | {e.StatusCode}"));
        Assert.Contains(events, e => (e.Action, e.UserName, e.Result) == ("setup.create", "admin", "succeeded"));
        Assert.Contains(events, e => (e.Action, e.UserName, e.Result, e.Via) == ("auth.sign-in", "admin", "succeeded", "console"));
        var failed = Assert.Single(events, e => e.Action == "auth.sign-in" && e.Result == "failed");
        Assert.Equal("wrong password", JsonDocument.Parse(failed.Detail!).RootElement.GetProperty("reason").GetString());
        Assert.True(events.Any(e => (e.Action, e.Route, e.Result, e.Role) == ("credentials.create", "POST /api/credentials", "succeeded", UserRoles.Administrator)), shown);
        Assert.Contains(events, e => e.Action == "restores.create" && e.Result == "failed" && e.StatusCode is >= 400);
        Assert.Contains(events, e => e.Action == "users.create" && e.Result == "succeeded");
        var denied = Assert.Single(events, e => e.Action == "jobs.run");
        Assert.Equal(("viewer", UserRoles.ReadOnly, "denied", missing.ToString(), "jobs"), (denied.UserName, denied.Role, denied.Result, denied.TargetId, denied.TargetType));
        Assert.Contains("Operator", denied.Detail, StringComparison.Ordinal);
        var used = Assert.Single(events, e => e.Action == "tokens.use");
        Assert.Equal(("viewer", $"token {token.Info.Prefix}", "script"), (used.UserName, used.Via, used.TargetName));
        Assert.DoesNotContain(events, e => e.Action.StartsWith("jobs.read", StringComparison.Ordinal));

        // No secret anywhere in the log: not in the catalog, not in the export.
        await using (var db = await _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(Ct))
        {
            var all = await db.AuditEvents.AsNoTracking().ToListAsync(Ct);
            Assert.DoesNotContain(all, e => JsonSerializer.Serialize(e).Contains(Secret, StringComparison.Ordinal));
            Assert.DoesNotContain(all, e => JsonSerializer.Serialize(e).Contains("correct horse battery", StringComparison.Ordinal));
        }

        // Filtered and exported.
        var signIns = (await admin.GetFromJsonAsync<AuditPageDto>("/api/audit?action=auth", Ct))!;
        Assert.All(signIns.Entries, e => Assert.StartsWith("auth.", e.Action, StringComparison.Ordinal));
        Assert.Equal(signIns.Total, signIns.Entries.Count);
        var csv = await admin.GetStringAsync("/api/audit/export.csv?result=denied", Ct);
        var lines = csv.TrimEnd().Split('\n');
        Assert.StartsWith("time_utc,user,role,via,action", lines[0].TrimStart('﻿'), StringComparison.Ordinal);
        Assert.Contains(lines.Skip(1), l => l.Contains(",viewer,ReadOnly,console,jobs.run,", StringComparison.Ordinal));
    }

    /// <summary>The audit log once <paramref name="ready"/> holds (events are stored in batches).</summary>
    private static async Task<IReadOnlyList<AuditEventDto>> AuditAsync(HttpClient admin, Func<AuditPageDto, bool> ready)
    {
        AuditPageDto page = new(0, 0, []);
        for (var i = 0; i < 50; i++)
        {
            page = (await admin.GetFromJsonAsync<AuditPageDto>("/api/audit?limit=500", Ct))!;
            if (ready(page))
            {
                return page.Entries;
            }

            await Task.Delay(200, Ct);
        }

        Assert.Fail("The audit log did not get the expected events: " + string.Join(" | ", page.Entries.Select(e => $"{e.Action} {e.Result} {e.UserName}")));
        return page.Entries;
    }
}
