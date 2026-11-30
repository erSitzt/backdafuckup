using System.Net.Http.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Server.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace Backdafuckup.Server.Tests;

/// <summary>A repository's "Max concurrent tasks": disks written into it at the same time, over all sessions.</summary>
public sealed partial class ApiIntegrationTests
{
    [Fact]
    public async Task A_repository_takes_at_most_its_max_concurrent_tasks_and_a_disk_waits_for_a_free_slot_saying_so()
    {
        var client = await SignedInClientAsync();
        var repository = await Read<RepositoryDto>(client.PostAsJsonAsync("/api/repositories", new CreateRepositoryDto { Name = "Narrow", Path = Path.Combine(_root, "narrow"), MaxConcurrentTasks = 1 }, Ct));
        var manager = _factory!.Services.GetRequiredService<RepositoryManager>();

        var first = await manager.AcquireTaskSlotAsync(repository.Id, _ => Assert.Fail("The first disk gets a slot at once."), Ct);
        var said = new TaskCompletionSource<string>();
        var second = manager.AcquireTaskSlotAsync(repository.Id, said.SetResult, Ct);
        Assert.Equal("waiting for a free task slot of repository Narrow: all 1 are in use (Max concurrent tasks)", await said.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.False(second.IsCompleted);

        first.Dispose();
        first.Dispose(); // once only
        using var got = await second.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var third = manager.AcquireTaskSlotAsync(repository.Id, null, Ct);
        await Task.Delay(200, Ct);
        Assert.False(third.IsCompleted);
        got.Dispose();
        (await third.WaitAsync(TimeSpan.FromSeconds(10), Ct)).Dispose();
    }
}
