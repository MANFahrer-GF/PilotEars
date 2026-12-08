using System.Collections.Concurrent;

namespace PilotEars.Control;

/// <summary>
/// Runs work items one after another on a single MTA thread. Every controller
/// operation goes through here, so the window and any number of pipe clients
/// can call at once, and audio COM objects always live on the same thread.
/// </summary>
internal sealed class SerialWorker : IDisposable
{
    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _thread;

    public SerialWorker(string name)
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = name };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public bool IsCurrentThread => Thread.CurrentThread == _thread;

    private void Loop()
    {
        foreach (var work in _queue.GetConsumingEnumerable())
        {
            try { work(); }
            catch { /* each item reports its own errors; the loop must survive */ }
        }
    }

    public void Post(Action work)
    {
        try { _queue.Add(work); }
        catch (InvalidOperationException) { /* shutting down */ }
    }

    /// <summary>Runs <paramref name="work"/> on the worker and waits; inline if already on it.</summary>
    public T Invoke<T>(Func<T> work)
    {
        if (IsCurrentThread) return work();
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _queue.Add(() =>
            {
                try { tcs.SetResult(work()); }
                catch (Exception ex) { tcs.SetException(ex); }
            });
        }
        catch (InvalidOperationException)
        {
            throw new ObjectDisposedException(nameof(SerialWorker));
        }
        return tcs.Task.GetAwaiter().GetResult();
    }

    public void Invoke(Action work) => Invoke<object?>(() => { work(); return null; });

    public void Dispose()
    {
        _queue.CompleteAdding();
        if (!IsCurrentThread) _thread.Join(TimeSpan.FromSeconds(5));
    }
}
