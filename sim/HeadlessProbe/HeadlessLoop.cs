using System.Collections.Concurrent;

namespace HeadlessProbe;

/// <summary>
/// Single-threaded "main thread" standing in for Godot's main loop. All game async continuations
/// and CallDeferred callbacks run here, in FIFO order, on one thread — this keeps the simulation
/// free of races and deterministic for a given seed.
/// </summary>
public sealed class HeadlessLoop : SynchronizationContext
{
    readonly BlockingCollection<(SendOrPostCallback cb, object? state)> _queue = new();
    readonly int _threadId;

    public static HeadlessLoop? Current { get; private set; }
    public long Executed { get; private set; }

    /// <summary>Milliseconds with an empty queue before pending <see cref="WhenIdle"/> tasks fire.</summary>
    public int IdleTimeoutMs { get; set; } = 2000;
    TaskCompletionSource? _idle;

    /// <summary>Completes if the loop runs out of work (i.e. game code is awaiting something nobody will complete).</summary>
    public Task WhenIdle() => (_idle ??= new TaskCompletionSource()).Task;

    HeadlessLoop() { _threadId = Environment.CurrentManagedThreadId; }

    public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

    public override void Send(SendOrPostCallback d, object? state)
    {
        if (Environment.CurrentManagedThreadId == _threadId) d(state);
        else throw new NotSupportedException("Synchronous Send from another thread is not supported.");
    }

    public override SynchronizationContext CreateCopy() => this;

    /// <summary>Queue work to run on the loop "next frame" (Godot CallDeferred semantics).</summary>
    public void Defer(Action a) => Post(_ => a(), null);

    /// <summary>Run <paramref name="main"/> on a fresh loop on the current thread until it completes.</summary>
    public static T Run<T>(Func<Task<T>> main)
    {
        var prev = SynchronizationContext.Current;
        var loop = new HeadlessLoop();
        Current = loop;
        SynchronizationContext.SetSynchronizationContext(loop);
        try
        {
            var task = main();
            task.ContinueWith(_ => loop._queue.CompleteAdding(), TaskScheduler.Default);
            while (!loop._queue.IsCompleted)
            {
                if (loop._queue.TryTake(out var item, loop._idle != null ? loop.IdleTimeoutMs : Timeout.Infinite))
                {
                    item.cb(item.state);
                    loop.Executed++;
                }
                else if (loop._idle is { } idle)
                {
                    loop._idle = null;
                    idle.SetResult(); // continuation is posted back onto the queue
                }
            }
            return task.GetAwaiter().GetResult();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prev);
            Current = null;
        }
    }
}
