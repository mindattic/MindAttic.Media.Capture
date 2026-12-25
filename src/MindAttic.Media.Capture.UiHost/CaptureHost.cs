using MindAttic.Components.Electron.Host;
using MindAttic.Media.Capture.Tray;
using MindAttic.Media.Capture.UiHost.Contract;

namespace MindAttic.Media.Capture.UiHost;

/// <summary>
/// Owns the recorder for as long as the host runs: builds the <see cref="TrayController"/> on the <see cref="CaptureThread"/>,
/// publishes its state and events, runs what the host methods ask of it, and on stop saves whatever is
/// recording. Starting it records nothing. A hosted service, so a second host never builds any of it.
/// </summary>
internal sealed partial class CaptureHost : IHostedService
{
    private readonly IElectronState _state;
    private readonly IElectronEvents _events;
    private readonly ILogger<CaptureHost> _log;
    private readonly CaptureThread _thread;

    // Touched on the thread only.
    private readonly KeepPrompt _prompt = new();
    private TrayController? _controller;
    private Task? _exit;
    private Timer? _refresh;

    public CaptureHost(IElectronState state, IElectronEvents events, ILogger<CaptureHost> log)
    {
        (_state, _events, _log) = (state, events, log);
        _thread = new CaptureThread(LogUnhandled);
    }

    /// <summary>Completes once every path is published, before the host listens, so no client can subscribe to a missing one.</summary>
    public Task StartAsync(CancellationToken cancellationToken) => _thread.RunAsync(() =>
    {
        // No startup exe: until the Electron app is the default, Start with Windows is capture-tray.exe's (M.CAPT-T354).
        _controller = new TrayController(SynchronizationContext.Current!, startupExe: null, _prompt.AskAsync);
        _controller.Notification += OnNotification;
        _controller.CaptureFinished += r => _events.Publish(CaptureEventNames.Finished,
            new CaptureFinishedEvent(r.Kind.As<CaptureKindName>(), Slices.Saved(r)));
        _controller.CaptureFailed += f => _events.Publish(CaptureEventNames.Failed,
            new CaptureFailedEvent(f.Kind.As<CaptureKindName>(), f.Message, f.Error?.As<CaptureErrorName>()));
        var published = new TrayState(_controller, _prompt, _state, _thread);
        _controller.Start();
        published.Publish();

        // Nothing reports a monitor plugged in or the last capture's file deleted, so those are looked at again now and then.
        _refresh = new Timer(_ => _thread.Post(() =>
        {
            published.Publish();
            ScheduleRefresh();
        }));
        ScheduleRefresh();
        return Task.FromResult(true);
    });

    /// <summary>
    /// Runs <paramref name="work"/> on the recorder's thread. A <see cref="HostMethodException"/> (HostUnavailable) once the
    /// recorder is exiting, so nothing starts a recording that the host's end would cut off.
    /// </summary>
    public async Task<T> RunAsync<T>(Func<TrayController, Task<T>> work)
    {
        try
        {
            return await _thread.RunAsync(() => _controller is { } controller && _exit is null ? work(controller) : throw Exiting());
        }
        catch (ObjectDisposedException ex) when (ex.ObjectName == nameof(CaptureThread))
        {
            throw Exiting();
        }
    }

    /// <summary>Answers the open question; false when <paramref name="id"/> is no longer it.</summary>
    public Task<bool> AnswerAsync(long id, bool keep) => RunAsync(_ => Task.FromResult(_prompt.Answer(id, keep)));

    /// <summary>Saves any recording, one still starting included, and lets go of the hotkeys. Once; later calls wait for the first.</summary>
    public Task ExitAsync() => _thread.RunAsync(async () =>
    {
        await (_exit ??= _controller?.ExitAsync() ?? Task.CompletedTask);
        return true;
    });

    private static HostMethodException Exiting() => new(JsonRpcErrorCodes.HostUnavailable, "The recorder is exiting.");

    /// <summary>
    /// Saves the recording, one still starting included, and lets go of the hotkeys. It ignores the token: a stop that gave up
    /// waiting would end the process in the middle of the export.
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await ExitAsync();
            await _thread.RunAsync(() =>
            {
                _refresh?.Dispose();
                _refresh = null;
                return Task.FromResult(true);
            });
        }
        finally
        {
            _thread.Dispose();
        }
    }

    private void ScheduleRefresh() =>
        _refresh?.Change(TimeSpan.FromSeconds(Math.Max(1, _controller!.Settings.UiHostRefreshSeconds)), Timeout.InfiniteTimeSpan);

    private void OnNotification(TrayNotification n)
    {
        if (n.Level == TrayNotificationLevel.Error) LogFailure(n.Title, n.Text);
        _events.Publish(CaptureEventNames.Notify, new NotifyEvent(n.Title, n.Text, n.Level.As<NotifyLevelName>(), n.ClickOpens));
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "{Title}: {Text}")]
    private partial void LogFailure(string title, string text);

    [LoggerMessage(Level = LogLevel.Error, Message = "Unhandled on the recorder's thread")]
    private partial void LogUnhandled(Exception ex);
}
