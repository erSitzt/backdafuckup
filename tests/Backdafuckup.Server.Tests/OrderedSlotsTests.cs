using Backdafuckup.Server.Engine;

namespace Backdafuckup.Server.Tests;

/// <summary>The job's "Max parallel VMs" slots go to the VMs in the order of the job's list.</summary>
public sealed class OrderedSlotsTests
{
    [Fact]
    public async Task A_freed_slot_goes_to_the_waiting_vm_highest_in_the_list_not_to_the_first_that_asked()
    {
        var slots = new OrderedSlots(1);
        await slots.WaitAsync(0, CancellationToken.None);

        // Positions 3, 1 and 2 ask in that order while the slot is taken.
        var third = slots.WaitAsync(3, CancellationToken.None);
        var first = slots.WaitAsync(1, CancellationToken.None);
        var second = slots.WaitAsync(2, CancellationToken.None);
        Assert.False(first.IsCompleted || second.IsCompleted || third.IsCompleted);

        slots.Release();
        await first.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.False(second.IsCompleted || third.IsCompleted);

        slots.Release();
        await second.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.False(third.IsCompleted);

        slots.Release();
        await third.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task As_many_vms_as_there_are_slots_start_at_once()
    {
        var slots = new OrderedSlots(2);
        await slots.WaitAsync(0, CancellationToken.None);
        await slots.WaitAsync(1, CancellationToken.None);
        var waiting = slots.WaitAsync(2, CancellationToken.None);
        Assert.False(waiting.IsCompleted);

        slots.Release();
        await waiting.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_vm_that_stops_waiting_does_not_take_a_slot_away()
    {
        var slots = new OrderedSlots(1);
        await slots.WaitAsync(0, CancellationToken.None);
        using var cancel = new CancellationTokenSource();
        var gaveUp = slots.WaitAsync(1, cancel.Token);
        var next = slots.WaitAsync(2, CancellationToken.None);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => gaveUp);

        slots.Release();
        await next.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // And with nobody waiting, a released slot is free for the next one at once.
        slots.Release();
        await slots.WaitAsync(5, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }
}
