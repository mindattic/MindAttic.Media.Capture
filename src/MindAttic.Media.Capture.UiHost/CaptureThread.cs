using System.Collections.Concurrent;

namespace MindAttic.Media.Capture.UiHost;

/// <summary>
/// The one thread the <see cref="Tray.TrayController"/> runs on, as it does on the tray's UI thread: work runs in the order it
/// was posted, and an <c>await</c> started here resumes here. A failure nothing awaits goes to the constructor's <c>failed</c> and
/// the thread carries on. Work posted after <see cref="Dispose"/> is dropped.
/// </summary>
internal sealed class CaptureThread : IDisposable
{
    private readonly BlockingCollection<Action> _work = [];
    private readonly Action<Exception> _failed;

    public CaptureThread(Action<Exception> failed)
    {
        _failed = failed;
        new Thread(Run) { IsBackground = true, Name = "MindAttic.Capture recorder" }.Start();
    }

    /// <summary>False once the thread is closing.</summary>
    public bool Post(Action work)
    {
        try
        {
            _work.Add(work);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Runs <paramref name="work"/> on the thread; the task ends as it does, with its result or its exception.</summary>
    public Task<T> RunAsync<T>(Func<Task<T>> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = Post(async () =>
        {
            try { done.SetResult(await work()); }
            catch (Exception ex) { done.SetException(ex); }
        });
        return queued ? done.Task : Task.FromException<T>(new ObjectDisposedException(nameof(CaptureThread)));
    }

    /// <summary>Ends the thread once the work already posted has run.</summary>
    public void Dispose() => _work.CompleteAdding();

    private void Run()
    {
        SynchronizationContext.SetSynchronizationContext(new Context(this));
        foreach (var work in _work.GetConsumingEnumerable())
        {
            try { work(); }
            catch (Exception ex) { _failed(ex); }
        }
    }

    private sealed class Context(CaptureThread thread) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => thread.Post(() => d(state));

        public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException("Post to the recorder's thread instead.");

        public override SynchronizationContext CreateCopy() => this;
    }
}
