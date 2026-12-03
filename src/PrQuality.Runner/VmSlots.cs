namespace PrQuality.Runner;

/// <summary>
/// The workspaces running on the runner VM, at most a changing limit at a time. A workspace that finds the VM full waits for one
/// to end (it is told once that it is waiting), and gives up with <see cref="RunnerBusyException"/> after <c>maxWait</c>.
/// </summary>
internal sealed class VmSlots
{
    private readonly object gate = new();
    private readonly HashSet<string> active = new(StringComparer.Ordinal);
    private TaskCompletionSource freed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int waiting;

    public int Count { get { lock (gate) return active.Count; } }
    public int Waiting { get { lock (gate) return waiting; } }
    public bool Holds(string ws) { lock (gate) return active.Contains(ws); }

    public bool TryEnter(string ws, int limit)
    {
        lock (gate)
        {
            if (active.Contains(ws)) return true;
            if (active.Count >= Math.Max(1, limit)) return false;
            active.Add(ws);
            return true;
        }
    }

    public async Task EnterAsync(string ws, Func<CancellationToken, Task<int>> limit, Func<int, int, Task> onQueued, TimeSpan maxWait, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + maxWait;
        var told = false;
        lock (gate) waiting++;
        try
        {
            while (true)
            {
                var max = await limit(ct);
                Task next;
                int running;
                lock (gate)
                {
                    if (active.Contains(ws) || active.Count < Math.Max(1, max)) { active.Add(ws); return; }
                    next = freed.Task;
                    running = active.Count;
                }
                if (!told) { told = true; await onQueued(running, max); }
                var left = deadline - DateTimeOffset.UtcNow;
                if (left <= TimeSpan.Zero)
                    throw new RunnerBusyException($"Máy chạy thử vẫn đủ {max} phiên sau {(int)maxWait.TotalMinutes} phút chờ; thử lại sau khi một phiên kết thúc.");
                // Woken when a workspace leaves; the delay also picks up a raised limit.
                await Task.WhenAny(next, Task.Delay(left < TimeSpan.FromSeconds(10) ? left : TimeSpan.FromSeconds(10), ct));
                ct.ThrowIfCancellationRequested();
            }
        }
        finally { lock (gate) waiting--; }
    }

    /// <summary>Frees the workspace's place; true when it was the last one on the VM.</summary>
    public bool Leave(string ws)
    {
        TaskCompletionSource? wake = null;
        bool last;
        lock (gate)
        {
            if (active.Remove(ws)) { wake = freed; freed = new(TaskCreationOptions.RunContinuationsAsynchronously); }
            last = wake is not null && active.Count == 0;
        }
        wake?.TrySetResult();
        return last;
    }
}
