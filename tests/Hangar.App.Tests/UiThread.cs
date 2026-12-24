using System.Collections.Concurrent;

namespace Hangar.App.Tests;

/// <summary>Runs test code on one thread with a message loop, as WinUI does for view models.</summary>
internal sealed class UiThread : SynchronizationContext
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];

    public static void Run(Func<Task> action)
    {
        SynchronizationContext? previous = Current;
        var ui = new UiThread();
        SetSynchronizationContext(ui);
        try
        {
            Task task = action();
            _ = task.ContinueWith(_ => ui._queue.CompleteAdding(), TaskScheduler.Default);
            foreach (var (callback, state) in ui._queue.GetConsumingEnumerable())
            {
                callback(state);
            }

            task.GetAwaiter().GetResult();
        }
        finally
        {
            SetSynchronizationContext(previous);
        }
    }

    public override void Post(SendOrPostCallback d, object? state)
    {
        try
        {
            _queue.Add((d, state));
        }
        catch (InvalidOperationException)
        {
            // The test is over.
        }
    }
}
