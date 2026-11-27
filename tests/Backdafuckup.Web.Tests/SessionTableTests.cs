using Backdafuckup.Contracts;
using Backdafuckup.Web.Components;
using Backdafuckup.Web.Services;
using Bunit;
using MudBlazor.Services;

namespace Backdafuckup.Web.Tests;

/// <summary>The sessions list shows each session's data path in one line: its route, Ø from the source and the bottleneck (spec 2026-11-27-1346).</summary>
public sealed class SessionTableTests : BunitContext
{
    public SessionTableTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
    }

    [Fact]
    public void A_session_with_a_data_path_shows_its_route_rate_and_bottleneck()
    {
        var now = DateTimeOffset.UtcNow;
        var sessions = new List<SessionSummaryDto>
        {
            new(Guid.NewGuid(), "Backup", "AD Lab", "Warning", "scheduler", "Incremental", Guid.NewGuid(), now, now, now.AddMinutes(4), 100, 1, 1, "done",
                Path: new DataPathSummaryDto("ds1 › Backup server › Repo2", 291_936_414, "ds1 → Backup server, 95 % busy")),
            new(Guid.NewGuid(), "Copy", "Offsite", "Succeeded", "admin", "Incremental", null, now, now, now.AddMinutes(1), 100, 1, 1, "done",
                Path: new DataPathSummaryDto("repo › proxy01 › bucket", null, null)),
            new(Guid.NewGuid(), "RepositoryMaintenance", "Maintenance", "Succeeded", "admin", "Incremental", null, now, now, now, 100, 0, 0, null),
        };

        var cut = Render<SessionTable>(p => p.Add(c => c.Sessions, sessions));

        var chains = cut.FindAll(".dp-chain").Select(e => e.TextContent.Trim()).ToList();
        Assert.Equal([$"ds1 › Backup server › Repo2 · Ø {Fmt.Rate(291_936_414)}", "repo › proxy01 › bucket"], chains);
        Assert.Equal("ds1 → Backup server, 95 % busy", Assert.Single(cut.FindAll(".dp-chip-hot")).TextContent.Trim());
    }
}
