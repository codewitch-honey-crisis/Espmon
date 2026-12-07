using System.Collections.Concurrent;

namespace Espmon.Service;

/// <summary>
/// A single dedicated thread that owns all controller state. Everything that
/// touches the controllers (serial frames, the refresh timer, pipe requests)
/// is posted here, so the controllers need no locking of their own.
/// It is also a <see cref="SynchronizationContext"/>, so async controller
/// code (flashing) resumes on this thread after each await.
/// </summary>
public sealed class ControllerThread : SynchronizationContext, IDisposable
{
    readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
    readonly Thread _thread;

    public ControllerThread()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "Espmon controller" };
        _thread.Start();
    }

    public bool IsCurrent => Thread.CurrentThread == _thread;

    void Run()
    {
        SetSynchronizationContext(this);
        foreach (var (callback, state) in _queue.GetConsumingEnumerable())
        {
            try
            {
                callback(state);
            }
            catch (Exception ex)
            {
                // A faulty callback must never take the controller down.
                Console.Error.WriteLine($"[Espmon.Service] controller error: {ex}");
            }
        }
    }

    public override void Post(SendOrPostCallback d, object? state)
    {
        try { _queue.Add((d, state)); }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { /* shutting down */ }
    }

    public override void Send(SendOrPostCallback d, object? state)
    {
        if (IsCurrent) { d(state); return; }
        InvokeAsync(() => d(state)).GetAwaiter().GetResult();
    }

    public override SynchronizationContext CreateCopy() => this;

    public Task InvokeAsync(Action action) => InvokeAsync(() => { action(); return true; });

    public Task<T> InvokeAsync<T>(Func<T> func)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(_ =>
        {
            try { tcs.SetResult(func()); }
            catch (Exception ex) { tcs.SetException(ex); }
        }, null);
        return tcs.Task;
    }

    /// <summary>Runs async work that starts (and resumes) on the controller thread.</summary>
    public Task<T> InvokeAsync<T>(Func<Task<T>> func)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(async _ =>
        {
            try { tcs.SetResult(await func()); }
            catch (Exception ex) { tcs.SetException(ex); }
        }, null);
        return tcs.Task;
    }

    public void Dispose()
    {
        _queue.CompleteAdding();
        if (!IsCurrent) _thread.Join(TimeSpan.FromSeconds(5));
        _queue.Dispose();
    }
}
