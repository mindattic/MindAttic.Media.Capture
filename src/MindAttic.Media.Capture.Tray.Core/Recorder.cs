using System.Diagnostics;
using System.IO;
using MindAttic.Media.Capture.Windows;

namespace MindAttic.Media.Capture.Tray;

internal enum RecorderState { Idle, Starting, Recording, Stopping }

/// <summary>One recording at a time: an engine is started for the chosen target and disposed when it stops.</summary>
internal sealed class Recorder : IAsyncDisposable
{
    // Held open (FileShare.None) for as long as a recording runs, beside settings.json; run.ps1's Redeploy step
    // tries to open it exclusively before stopping the installed tray, so it never kills a live recording
    // (M.CAPT-T53). A crash releases the OS lock immediately, so a stale file never wedges the check.
    public static readonly string LockPath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MindAttic", "Capture", "recording.lock");

    private readonly Func<string, CaptureOptions> _options;
    private readonly Stopwatch _clock = new();
    private CaptureEngine? _engine;
    private FileStream? _recordingLock;
    // The recording the engine exported itself when its shut-off valve stopped it.
    private volatile CaptureResult? _valveExport;

    public Recorder(Func<string, CaptureOptions> options) => _options = options;

    public RecorderState State { get; private set; }
    public CaptureTarget? Target { get; private set; }
    public string Label { get; private set; } = "";
    public TimeSpan Elapsed => _clock.Elapsed;
    /// <summary>Where the latest recording or screenshot went (its session .log is there too).</summary>
    public string? LastSessionFolder { get; private set; }
    private string? _recordingFolder;

    public event Action? StateChanged;

    /// <summary>The shut-off valve stopped the recording (a resource limit was crossed); raised on a background thread.</summary>
    public event Action<string>? LimitReached;

    /// <summary>Starts recording <paramref name="target"/>; throws <see cref="CaptureException"/> when capture can't start.</summary>
    /// <param name="audio">Audio recorded with it (lossless FLAC in the master); null keeps capture.json's choice.</param>
    public async Task StartAsync(CaptureTarget target, string appName, string label, RecordingOptions recording, AudioMode? audio = null)
    {
        if (State != RecorderState.Idle) return;
        SetState(RecorderState.Starting);
        try
        {
            var options = _options(appName);
            if (audio is { } mode) options.Audio = mode;
            _engine = await CaptureEngine.StartNewAsync(new DesktopCaptureHost(target), options);
            LastSessionFolder = _recordingFolder = _engine.SessionFolder;
            _valveExport = null;
            _engine.Captured += r =>
            {
                if (r.Kind == CaptureKind.Recording) _valveExport = r;
            };
            _engine.LimitReached += reason => LimitReached?.Invoke(reason);
            await _engine.StartRecordingAsync(label, recording);
            if (!_engine.IsRecording)
                throw new CaptureException(CaptureError.CaptureFailed, $"Recording did not start; see the .log in {_engine.SessionFolder}.");
        }
        catch
        {
            if (_engine is not null) await _engine.DisposeAsync();
            _engine = null;
            SetState(RecorderState.Idle);
            throw;
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LockPath)!);
            _recordingLock = new FileStream(LockPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        }
        catch { /* best-effort marker for run.ps1; never blocks a recording that already started */ }
        Target = target;
        Label = label;
        _clock.Restart();
        SetState(RecorderState.Recording);
    }

    public async Task<CaptureResult?> StopAsync()
    {
        if (State != RecorderState.Recording || _engine is null) return null;
        SetState(RecorderState.Stopping);
        _clock.Stop();
        CaptureResult result;
        try
        {
            result = await _engine.StopRecordingAsync();
        }
        finally
        {
            await _engine.DisposeAsync();
            _engine = null;
            _recordingLock?.Dispose();
            _recordingLock = null;
            try { File.Delete(LockPath); } catch { /* best-effort; the released lock is what matters */ }
            // A screenshot taken mid-recording moved LastSessionFolder; the stop report belongs to the recording.
            LastSessionFolder = _recordingFolder;
            SetState(RecorderState.Idle);
        }
        // Stopped by the valve: the engine's own shutdown exported the recording, so this stop found nothing to stop.
        return result.Skipped && _valveExport is { } exported ? exported : result;
    }

    /// <summary>
    /// Ends the recording and keeps nothing (M.CAPT-T362): the engine drops the footage instead of exporting it, and the
    /// recording's session folder (its .log and manifest, or a file the shut-off valve already exported) is deleted.
    /// </summary>
    public async Task<bool> DiscardAsync()
    {
        if (State != RecorderState.Recording || _engine is null) return false;
        SetState(RecorderState.Stopping);
        _clock.Stop();
        var folder = _recordingFolder;
        try
        {
            await _engine.DiscardRecordingAsync();
        }
        finally
        {
            await _engine.DisposeAsync();
            _engine = null;
            _recordingLock?.Dispose();
            _recordingLock = null;
            try { File.Delete(LockPath); } catch { /* best-effort; the released lock is what matters */ }
            _valveExport = null;
            _recordingFolder = null;
            LastSessionFolder = null;
            SetState(RecorderState.Idle);
        }
        await DeleteFolderAsync(folder);
        return true;
    }

    // ffmpeg can hold a file for a moment after it exits, so a locked delete is retried for a few seconds.
    private static async Task DeleteFolderAsync(string? folder)
    {
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                Directory.Delete(folder, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(500);
            }
        }
    }

    /// <summary>A one-off still of <paramref name="target"/>.</summary>
    public async Task<CaptureResult> ScreenshotAsync(CaptureTarget target, string appName, string label, ScreenshotOptions options)
    {
        await using var engine = await CaptureEngine.StartNewAsync(new DesktopCaptureHost(target), _options(appName));
        LastSessionFolder = engine.SessionFolder;
        return await engine.ScreenshotAsync(label, options);
    }

    private void SetState(RecorderState state)
    {
        State = state;
        StateChanged?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        if (State == RecorderState.Recording) await StopAsync();
    }
}
