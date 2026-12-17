using Craft.PowerShellHost;

namespace Craft.Tests;

/// <summary>
/// The HTTP worker pool hands workers out through this queue, so its ordering is the guarantee that an
/// API-client burst cannot push interactive requests behind it.
/// </summary>
public class TieredHandoffTests
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(10);

    private static Task<string?> Waiter(TieredHandoff<string> queue, bool lowPriority, TimeSpan timeout) =>
        queue.TryTakeAsync(lowPriority, timeout);

    [Fact]
    public async Task FreeItem_IsReturnedImmediately()
    {
        var queue = new TieredHandoff<string>();
        queue.Add("w1");
        Assert.Equal("w1", await queue.TryTakeAsync(lowPriority: true, TimeSpan.Zero));
        Assert.Null(await queue.TryTakeAsync(lowPriority: false, TimeSpan.Zero));
        queue.Add("w2");
        Assert.Equal("w2", queue.TryTake());
        Assert.Null(queue.TryTake());
    }

    [Fact]
    public async Task Waiting_ReturnsAtOnce_WithoutHoldingTheCallersThread()
    {
        var queue = new TieredHandoff<string>();
        var waiters = Enumerable.Range(0, 500).Select(_ => Waiter(queue, lowPriority: false, Long)).ToList();

        Assert.All(waiters, w => Assert.False(w.IsCompleted));
        for (var i = 0; i < 500; i++) queue.Add($"w{i}");
        Assert.Equal(Enumerable.Range(0, 500).Select(i => $"w{i}"), await Task.WhenAll(waiters));
    }

    [Fact]
    public async Task PriorityWaiter_IsServedBeforeEarlierLowWaiters()
    {
        var queue = new TieredHandoff<string>();
        var low1 = Waiter(queue, lowPriority: true, Long);
        var low2 = Waiter(queue, lowPriority: true, Long);
        var priority = Waiter(queue, lowPriority: false, Long);

        queue.Add("a");
        Assert.Equal("a", await priority);
        Assert.False(low1.IsCompleted);

        queue.Add("b");
        queue.Add("c");
        Assert.Equal("b", await low1);
        Assert.Equal("c", await low2);
        Assert.Equal(0, queue.Count);
    }

    [Fact]
    public async Task PriorityWaiters_AreFifo()
    {
        var queue = new TieredHandoff<string>();
        var first = Waiter(queue, lowPriority: false, Long);
        var second = Waiter(queue, lowPriority: false, Long);

        queue.Add("a");
        Assert.Equal("a", await first);
        queue.Add("b");
        Assert.Equal("b", await second);
    }

    [Fact]
    public async Task TimedOutWaiter_IsDropped_AndTheNextItemGoesToTheFreeList()
    {
        var queue = new TieredHandoff<string>();
        Assert.Null(await Waiter(queue, lowPriority: false, TimeSpan.FromMilliseconds(50)));

        queue.Add("a");
        Assert.Equal(1, queue.Count);
    }

    [Fact]
    public async Task ConcurrentChurn_LosesNoItems()
    {
        var queue = new TieredHandoff<string>();
        for (var i = 0; i < 4; i++) queue.Add($"w{i}");

        var callers = Enumerable.Range(0, 32).Select(i => Task.Run(async () =>
        {
            for (var n = 0; n < 200; n++)
            {
                var item = await queue.TryTakeAsync(lowPriority: i % 2 == 0, TimeSpan.FromMilliseconds(5));
                if (item != null) queue.Add(item);
            }
        }));
        await Task.WhenAll(callers);

        Assert.Equal(4, queue.Count);
    }
}
