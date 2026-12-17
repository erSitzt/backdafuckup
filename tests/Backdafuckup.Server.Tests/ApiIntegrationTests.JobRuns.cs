using System.Net.Http.Json;
using System.Security.Cryptography;
using Backdafuckup.Contracts;

namespace Backdafuckup.Server.Tests;

public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task A_job_names_its_last_run_and_each_run_knows_the_runs_before_and_after_it()
    {
        var client = await SignedInClientAsync();
        var point = await BackUpImageAsync(client, "vm1", RandomNumberGenerator.GetBytes(1 << 20));
        var jobId = point.JobId!.Value;
        var second = await WaitForSessionAsync(client, (await Read<StartedDto>(client.PostAsJsonAsync($"/api/jobs/{jobId}/run", new RunJobDto(), Ct))).SessionId);
        Assert.Equal("Succeeded", second.Session.State);
        var runs = (await client.GetFromJsonAsync<List<SessionSummaryDto>>($"/api/sessions?jobId={jobId}", Ct))!
            .Where(s => s.Kind == "Backup").OrderBy(s => s.CreatedUtc).ToList();
        Assert.Equal(2, runs.Count);
        var (older, newer) = (runs[0], runs[1]);
        Assert.Equal(second.Session.Id, newer.Id);

        // The job list opens the newest run.
        Assert.Equal(newer.Id, Assert.Single((await client.GetFromJsonAsync<List<JobDto>>("/api/jobs", Ct))!).LastSessionId);
        Assert.Equal(newer.Id, (await client.GetFromJsonAsync<JobDto>($"/api/jobs/{jobId}", Ct))!.LastSessionId);

        // Each run leads to the one before and after it.
        Assert.Equal(new SessionJobRunsDto(jobId, false, 2, 2, older.Id, older.StartedUtc, null, null), second.Runs);
        var first = (await client.GetFromJsonAsync<SessionDetailDto>($"/api/sessions/{older.Id}", Ct))!;
        Assert.Equal(new SessionJobRunsDto(jobId, false, 1, 2, null, null, newer.Id, newer.StartedUtc), first.Runs);

        // A session of no job has none.
        var gc = await Read<StartedDto>(client.PostAsync($"/api/repositories/{point.RepositoryId}/gc", null, Ct));
        Assert.Null((await WaitForSessionAsync(client, gc.SessionId)).Runs);
    }
}
