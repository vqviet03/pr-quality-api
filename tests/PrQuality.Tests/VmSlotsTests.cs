using PrQuality.Runner;

namespace PrQuality.Tests;

public sealed class VmSlotsTests
{
    [Fact]
    public async Task Extra_workspaces_wait_for_a_place_and_are_told_once()
    {
        var slots = new VmSlots();
        Assert.True(slots.TryEnter("a", 2));
        Assert.True(slots.TryEnter("b", 2));
        Assert.True(slots.TryEnter("a", 2));   // already there
        Assert.False(slots.TryEnter("c", 2));

        var told = new List<string>();
        var waiting = slots.EnterAsync("c", _ => Task.FromResult(2), (running, max) => { told.Add($"{running}/{max}"); return Task.CompletedTask; },
            TimeSpan.FromMinutes(1), default);
        await Task.Delay(100);
        Assert.False(waiting.IsCompleted);
        Assert.Equal(1, slots.Waiting);
        Assert.False(slots.Leave("a"));   // b is still there
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(slots.Holds("c"));
        Assert.Equal(["2/2"], told);
        Assert.False(slots.Leave("b"));
        Assert.True(slots.Leave("c"));    // the last one: the VM may stop after its idle time
        Assert.False(slots.Leave("c"));
    }

    [Fact]
    public async Task A_full_VM_gives_up_after_the_wait_with_a_clear_reason()
    {
        var slots = new VmSlots();
        Assert.True(slots.TryEnter("a", 1));
        var ex = await Assert.ThrowsAsync<RunnerBusyException>(() =>
            slots.EnterAsync("b", _ => Task.FromResult(1), (_, _) => Task.CompletedTask, TimeSpan.FromMilliseconds(200), default));
        Assert.Contains("1 phiên", ex.Message);
        Assert.Equal(0, slots.Waiting);
    }

    [Fact]
    public async Task A_raised_limit_lets_a_waiting_workspace_in()
    {
        var slots = new VmSlots();
        Assert.True(slots.TryEnter("a", 1));
        var limit = 1;
        var waiting = slots.EnterAsync("b", _ => Task.FromResult(limit), (_, _) => Task.CompletedTask, TimeSpan.FromMinutes(1), default);
        await Task.Delay(100);
        limit = 2;
        await waiting.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(2, slots.Count);
    }
}
