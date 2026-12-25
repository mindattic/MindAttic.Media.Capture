using MindAttic.Components.Electron.Host;
using MindAttic.Media.Capture.Tray;

namespace MindAttic.Media.Capture.UiHost;

/// <summary>
/// Owns the recorder for as long as the host runs: builds the <see cref="TrayController"/> on the <see cref="CaptureThread"/>,
/// publishes its state, and on stop saves whatever is recording. Starting it records nothing. A hosted service, so a second host
/// never builds any of it.
/// </summary>
internal sealed partial class CaptureHost : IHostedService
{
    private readonly IElectronState _state;
    private readonly ILogger<CaptureHost> _log;
    private readonly CaptureThread _thread;

    // Touched on the thread only.
    private TrayController? _controller;
    private Timer? _refresh;

    public CaptureHost(IElectronState state, ILogger<CaptureHost> log)
    {
        (_state, _log) = (state, log);
        _thread = new CaptureThread(LogUnhandled);
    }

    /// <summary>Completes once every path is published, before the host listens, so no client can subscribe to a missing one.</summary>
    public Task StartAsync(CancellationToken cancellationToken) => _thread.RunAsync(() =>
    {
        var prompt = new KeepPrompt();
        // No startup exe: until the Electron app is the default, Start with Windows is capture-tray.exe's (M.CAPT-T354).
        _controller = new TrayController(SynchronizationContext.Current!, startupExe: null, prompt.AskAsync);
        _controller.Notification += OnNotification;
        var published = new TrayState(_controller, prompt, _state, _thread);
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
    /// Saves the recording, one still starting included, and lets go of the hotkeys. It ignores the token: a stop that gave up
    /// waiting would end the process in the middle of the export.
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _thread.RunAsync(async () =>
            {
                if (_controller is not null) await _controller.ExitAsync();
                _refresh?.Dispose();
                _refresh = null;
                return true;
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
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "{Title}: {Text}")]
    private partial void LogFailure(string title, string text);

    [LoggerMessage(Level = LogLevel.Error, Message = "Unhandled on the recorder's thread")]
    private partial void LogUnhandled(Exception ex);
}
