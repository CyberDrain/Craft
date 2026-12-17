namespace Craft.PowerShellHost;

/// <summary>
/// A pool of items handed to waiters in two FIFO tiers: a returned item always goes to the oldest
/// priority waiter, and to a low-priority waiter only when no priority waiter is queued. This is what
/// keeps interactive HTTP requests ahead of an API-client burst on the shared HTTP worker pool.
/// </summary>
public sealed class TieredHandoff<T> where T : class
{
    private readonly object _lock = new();
    private readonly Queue<T> _free = new();
    private readonly LinkedList<TaskCompletionSource<T>> _priority = new();
    private readonly LinkedList<TaskCompletionSource<T>> _low = new();

    public int Count { get { lock (_lock) return _free.Count; } }

    public int PriorityWaiting { get { lock (_lock) return _priority.Count; } }

    public void Add(T item)
    {
        TaskCompletionSource<T> waiter;
        lock (_lock)
        {
            var list = _priority.Count > 0 ? _priority : _low.Count > 0 ? _low : null;
            if (list == null)
            {
                _free.Enqueue(item);
                return;
            }
            waiter = list.First!.Value;
            list.RemoveFirst();
        }
        waiter.SetResult(item);
    }

    /// <summary>A free item, or null when none is free. Never waits.</summary>
    public T? TryTake()
    {
        lock (_lock) return _free.TryDequeue(out var item) ? item : null;
    }

    /// <summary>
    /// Takes an item, waiting up to <paramref name="timeout"/> behind earlier waiters of the same tier
    /// (and, for <paramref name="lowPriority"/>, behind every priority waiter). Null on timeout. The wait
    /// holds no thread: a request queued for a worker must not starve the thread pool everything else runs on.
    /// </summary>
    public async Task<T?> TryTakeAsync(bool lowPriority, TimeSpan timeout)
    {
        LinkedListNode<TaskCompletionSource<T>> node;
        lock (_lock)
        {
            // Add serves waiters before refilling _free, so a free item means nobody is queued.
            if (_free.TryDequeue(out var item)) return item;
            if (timeout <= TimeSpan.Zero) return null;
            node = (lowPriority ? _low : _priority).AddLast(
                new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously));
        }

        try { return await node.Value.Task.WaitAsync(timeout).ConfigureAwait(false); }
        catch (TimeoutException) { }

        lock (_lock)
        {
            if (node.List != null)
            {
                node.List.Remove(node);
                return null;
            }
        }
        // Add dequeued this waiter as the timeout fired; its item is already on the way.
        return await node.Value.Task.ConfigureAwait(false);
    }
}
