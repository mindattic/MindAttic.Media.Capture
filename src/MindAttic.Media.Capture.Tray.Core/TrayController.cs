using System.Runtime.InteropServices;
using MindAttic.Media.Capture.Windows;
using MindAttic.Vault.Settings;

namespace MindAttic.Media.Capture.Tray;

/// <summary>What the hotkeys capture: the last screen, app or area recorded, shot or armed from the selector.</summary>
internal sealed record ArmedTarget(CaptureTarget Target, string App, string Label, VideoFormat Video, ImageFormat Image, AudioMode? Audio = null);

internal enum TrayNotificationLevel { Info, Warning, Error }

/// <param name="ClickOpens">The file (shown selected in Explorer) or folder a click opens; null when a click does nothing.</param>
internal sealed record TrayNotification(string Title, string Text, TrayNotificationLevel Level, string? ClickOpens);

/// <summary>Why a recording or screenshot failed.</summary>
/// <param name="Error">The engine's category; null when it gave only a message.</param>
internal sealed record CaptureFailure(CaptureKind Kind, string Message, CaptureError? Error)
{
    /// <summary>Refused because a recording already runs: nothing was tried, so nothing is notified.</summary>
    public static readonly CaptureFailure Busy = new(CaptureKind.Recording, "Another recording is running.", null);
}

/// <summary>"Do you want to start recording?", asked while the recording already runs.</summary>
/// <param name="Name">The program being recorded.</param>
/// <param name="Seconds">How long to wait before answering Yes.</param>
/// <param name="Near">Where the program's window is.</param>
internal sealed record KeepQuestion(string Name, int Seconds, PixelRect Near);

/// <summary>
/// The recorder's whole state and every action on it, with no UI: the one recording, the armed target, saved regions,
/// record-on-start apps, hotkeys, settings and the last capture. A view shows <see cref="StateChanged"/> and
/// <see cref="Notification"/> and calls the operations.
/// <para>
/// Single-threaded: everything, the events included, runs on the owner's thread. Construct it there with that thread's
/// <see cref="SynchronizationContext"/> current, because the operations' awaits resume through it.
/// </para>
/// </summary>
internal sealed partial class TrayController
{
    /// <summary>
    /// Held by the one process that runs a recorder, capture-tray.exe or the UiHost, before it builds the controller: two would
    /// fight over the hotkeys and settings and could record at the same time.
    /// </summary>
    public const string InstanceMutex = @"Local\MindAttic.Capture.Tray";

    private const string DesktopApp = "Desktop";

    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SettingsDebounce = TimeSpan.FromMilliseconds(300);

    private readonly SynchronizationContext _owner;
    private readonly string? _startupExe;
    private readonly Func<KeepQuestion, CancellationToken, Task<bool>> _askToKeep;
    private readonly JsonSettingsStore<TraySettings> _store;
    private readonly TraySettings _settings;
    private readonly Recorder _recorder;
    private readonly HotkeyBindings _hotkeys = new();
    private readonly AppWatcher _watcher;
    private readonly Timer _tick;
    private readonly Timer _settingsDebounce;
    private FileSystemWatcher? _settingsWatcher;
    // Which programs count as MindAttic apps recorded on start; rebuilt when the settings change (M.CAPT-T362).
    private MindAtticApps _mindAttic;
    private AreaChoice? _lastArea;
    private string? _lastCapture;
    private bool _exited;

    /// <param name="owner">The context of the thread constructing this, which everything runs on.</param>
    /// <param name="startupExe">The exe Start with Windows starts; null leaves the Windows startup entry alone.</param>
    /// <param name="askToKeep">Asks whether to keep an automatic recording; cancelled (counting as Yes) when it ends unanswered.</param>
    public TrayController(SynchronizationContext owner, string? startupExe, Func<KeepQuestion, CancellationToken, Task<bool>> askToKeep,
        JsonSettingsStore<TraySettings>? store = null)
    {
        _owner = owner;
        _startupExe = startupExe;
        _askToKeep = askToKeep;
        _store = store ?? TraySettings.CreateStore();
        var primary = Desktop.GetMonitors().FirstOrDefault(m => m.IsPrimary);
        _settings = TraySettings.LoadHere(startupExe, _store);
        _mindAttic = MindAtticApps.From(_settings);
        Armed = ScreenTarget(primary?.Index ?? 0);
        _tick = new Timer(_ => Post(Tick));
        _settingsDebounce = new Timer(_ => Post(ApplySavedSettings));
        _recorder = new Recorder(CreateOptions);
        _recorder.StateChanged += OnRecorderStateChanged;
        // The valve has already stopped and exported the recording; stopping here reports it and returns to idle.
        _recorder.LimitReached += reason => Post(() =>
        {
            if (State == RecorderState.Recording) _ = StopAsync();
        });
        _hotkeys.Pressed += hotkey => Post(() => Press(hotkey));
        _watcher = new AppWatcher(() => _settings.Apps, () => _settings.RecordMindAtticApps, path => _mindAttic.Matches(path), Post);
        _watcher.WindowReady += (path, pid, window) => _ = OnAppStartedAsync(path, pid, window);
    }

    /// <summary>Something a view shows changed; also raised once a second while recording, for <see cref="Elapsed"/>.</summary>
    public event Action? StateChanged;

    public event Action<TrayNotification>? Notification;

    /// <summary>A recording or screenshot was saved; each part of a program recording is one. Its <see cref="Notification"/> came first.</summary>
    public event Action<CaptureResult>? CaptureFinished;

    /// <summary>A recording didn't start or wasn't saved, or a screenshot wasn't taken. Its <see cref="Notification"/> came first.</summary>
    public event Action<CaptureFailure>? CaptureFailed;

    public RecorderState State => _recorder.State;
    public TimeSpan Elapsed => _recorder.Elapsed;
    /// <summary>What the current or last recording is of.</summary>
    public string RecordingLabel => _recorder.Label;
    /// <summary>The screen area being recorded, for a border around it; null when idle or recording a screen or window.</summary>
    public PixelRect? RecordingArea => State == RecorderState.Recording && _recorder.Target is RegionTarget r ? r.Rect : null;
    /// <summary>Where the latest recording or screenshot went (its session .log is there too).</summary>
    public string? LastSessionFolder => _recorder.LastSessionFolder;
    /// <summary>The last file saved, or null when there is none or it is gone.</summary>
    public string? LastCapture => File.Exists(_lastCapture) ? _lastCapture : null;

    public ArmedTarget Armed { get; private set; }

    /// <summary>The settings in effect, saved regions and record-on-start apps included. Read only: the operations change and save them.</summary>
    public TraySettings Settings => _settings;
    /// <summary>The folders whose programs count as MindAttic apps.</summary>
    public IReadOnlyList<string> MindAtticRoots => _mindAttic.Roots;

    /// <summary>Why each hotkey that should be bound isn't.</summary>
    public IReadOnlyDictionary<TrayHotkey, string> HotkeyProblems => _hotkeys.Problems;
    /// <summary>Why the last hotkey change saved in Vault was refused, the previous ones staying in use; else null.</summary>
    public string? RefusedHotkeySave => _hotkeys.RefusedSave;

    /// <summary>Binds the hotkeys and follows the settings file. Call once, after subscribing to the events.</summary>
    public void Start()
    {
        if (_hotkeys.Register(_settings.Hotkeys()) is { } problem) NotifyError("Hotkey not available", problem);
        RegisterStartup(_settings.StartWithWindows);
        WatchSettings();
        RaiseStateChanged();
    }

    private void RegisterStartup(bool enabled)
    {
        if (_startupExe is not null && enabled != StartupRegistration.IsEnabled(_startupExe)) StartupRegistration.Set(_startupExe, enabled);
    }

    // Edits saved in MindAttic.Vault.Desktop take effect without a restart.
    private void WatchSettings()
    {
        try
        {
            _settingsWatcher = new FileSystemWatcher(_store.Directory, _store.FileName)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime,
            };
            FileSystemEventHandler changed = (_, _) => Post(() => _settingsDebounce.Change(SettingsDebounce, Timeout.InfiniteTimeSpan));
            _settingsWatcher.Changed += changed;
            _settingsWatcher.Created += changed;
            _settingsWatcher.Renamed += (s, e) => changed(s, e);
            _settingsWatcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            _settingsWatcher = null;
        }
    }

    private void Post(Action work) => _owner.Post(_ =>
    {
        if (!_exited) work();
    }, null);

    private void OnRecorderStateChanged()
    {
        var every = State == RecorderState.Recording ? TickInterval : Timeout.InfiniteTimeSpan;
        _tick.Change(every, every);
        RaiseStateChanged();
    }

    private void Tick()
    {
        if (State != RecorderState.Recording) return;
        CheckProgram();
        RaiseStateChanged();
    }

    private void RaiseStateChanged() => StateChanged?.Invoke();

    private CaptureOptions CreateOptions(string appName)
    {
        var options = WindowsCaptureOptions.Create([], o =>
        {
            o.AppName = appName;
            o.AppVersion = null;
        });
        // After capture.json, so the folder picked in Settings wins.
        _settings.ApplyTo(options);
        return options;
    }

    // ---- Targets ----

    public ArmedTarget ScreenTarget(int index) =>
        new(CaptureTarget.Monitor(index), DesktopApp, $"Screen {index + 1}", _settings.DefaultVideo, _settings.DefaultImage);

    public ArmedTarget AppTarget(WindowInfo w) =>
        new(CaptureTarget.Window(w.Hwnd), w.ProcessName.Length > 0 ? w.ProcessName : "App", w.Title, _settings.DefaultVideo, _settings.DefaultImage);

    /// <summary>The area as a target; the next area selection starts from it.</summary>
    public ArmedTarget AreaTarget(AreaChoice area, string? name = null)
    {
        _lastArea = area;
        var r = area.Region;
        return new(CaptureTarget.Region(r.X, r.Y, r.Width, r.Height), DesktopApp, name ?? $"Area {r.Width}x{r.Height}", area.Video, area.Image);
    }

    public ArmedTarget RegionTarget(SavedRegion region) => AreaTarget(region.ToChoice(), region.Name);

    /// <summary>Where an area selection starts: the last area used, else a fresh one.</summary>
    public AreaChoice NextArea => _lastArea ?? _settings.NewArea();

    /// <summary>
    /// What the focused-window hotkey records: the lossless FFV1 master first, then on stop an H.264 MP4 rendered
    /// from that finished master beside it (the Exporter's MP4 pass reads the .mkv; nothing is encoded twice live).
    /// </summary>
    private const VideoFormat FocusedVideo = VideoFormat.LosslessAndMp4;

    /// <summary>
    /// The window in front right now, as a window target (capture.exe's <c>--hwnd</c>: followed with Windows Graphics
    /// Capture at its own size). With only the desktop or taskbar focused, the screen under the mouse.
    /// </summary>
    private ArmedTarget FocusedTarget()
    {
        if (AppWindowList.Focused() is { } w)
        {
            var app = w.ProcessName.Length > 0 ? w.ProcessName : "App";
            return new(CaptureTarget.Window(w.Hwnd), app, w.Title.Length > 0 ? w.Title : app, FocusedVideo, _settings.DefaultImage);
        }
        GetCursorPos(out var cursor);
        var monitors = Desktop.GetMonitors();
        var under = monitors.FirstOrDefault(m => m.Bounds.Contains(new PixelRect(cursor.X, cursor.Y, 1, 1)))
                    ?? monitors.FirstOrDefault(m => m.IsPrimary);
        return ScreenTarget(under?.Index ?? 0) with { Video = FocusedVideo };
    }

    // ---- Capturing ----

    /// <summary>Does what <paramref name="hotkey"/> does: a screenshot, or starting or stopping a recording.</summary>
    public void Press(TrayHotkey hotkey)
    {
        if (hotkey == TrayHotkey.Screenshot) _ = ScreenshotAsync(Armed);
        else if (State == RecorderState.Recording) _ = StopAsync();
        else if (State == RecorderState.Idle) _ = hotkey == TrayHotkey.RecordFocused ? RecordFocusedAsync() : RecordAsync(Armed);
    }

    /// <summary>Makes <paramref name="target"/> what the hotkeys capture.</summary>
    public void Arm(ArmedTarget target)
    {
        Armed = target;
        Notify($"Ready: {target.Label}", $"{_settings.RecordHotkey} starts and stops recording it; {_settings.ScreenshotHotkey} takes a screenshot.");
        RaiseStateChanged();
    }

    /// <summary>Arms and records <paramref name="target"/>. Null once it records; else why it doesn't.</summary>
    public Task<CaptureFailure?> RecordAsync(ArmedTarget target) => RecordAsync(target, arm: true);

    /// <summary>
    /// Records the window in front, resolved now, so one key records whatever app is in front. It doesn't re-arm the
    /// Record hotkey, which keeps the screen, app or area chosen before. Null once it records; else why it doesn't.
    /// </summary>
    public Task<CaptureFailure?> RecordFocusedAsync() => RecordAsync(FocusedTarget(), arm: false);

    private async Task<CaptureFailure?> RecordAsync(ArmedTarget target, bool arm)
    {
        if (State != RecorderState.Idle) return CaptureFailure.Busy;
        if (arm) Armed = target;
        try
        {
            await _recorder.StartAsync(target.Target, target.App, target.Label, TrayFormats.Recording(target.Video), target.Audio);
            return null;
        }
        catch (CaptureException ex)
        {
            return Fail("Recording failed to start", CaptureKind.Recording, ex);
        }
    }

    /// <summary>Stops and saves the recording, returning once its files are written; null when nothing was recording.</summary>
    public async Task<CaptureResult?> StopAsync()
    {
        var session = _session;
        EndSession();
        var result = await _recorder.StopAsync();
        if (result is not null) Report(result);
        if (session is null || session.Declined) return result;
        if (result is not null) AddPart(session, result);
        if (session.Parts.Count > 1) await JoinPartsAsync(session);
        return result;
    }

    /// <summary>Stops the recording and saves nothing (Dispose Recording, or No on the prompt); false when nothing was recording.</summary>
    public async Task<bool> DisposeRecordingAsync()
    {
        EndSession();
        var label = _recorder.Label;
        if (!await _recorder.DiscardAsync()) return false;
        Notify("Recording disposed", $"{label}: nothing was saved.");
        return true;
    }

    /// <summary>Arms and shoots <paramref name="target"/>, recording or not. Null once it is saved; else why it wasn't.</summary>
    public async Task<CaptureFailure?> ScreenshotAsync(ArmedTarget target)
    {
        Armed = target;
        RaiseStateChanged();
        try
        {
            var result = await _recorder.ScreenshotAsync(target.Target, target.App, target.Label, TrayFormats.Screenshot(target.Image));
            Report(result);
            return result.Succeeded ? null : FailureOf(result);
        }
        catch (CaptureException ex)
        {
            return Fail("Screenshot failed", CaptureKind.Screenshot, ex);
        }
    }

    /// <summary>The failure of a capture that ended without its files.</summary>
    public static CaptureFailure FailureOf(CaptureResult result) => new(result.Kind, result.Error ?? "Unknown error.", null);

    private CaptureFailure Fail(string title, CaptureKind kind, CaptureException ex)
    {
        NotifyError(title, ex.Message);
        var failure = new CaptureFailure(kind, ex.Message, ex.Error);
        CaptureFailed?.Invoke(failure);
        return failure;
    }

    // ---- Saved regions ----

    /// <summary>Saves the area under <paramref name="name"/>, replacing a region of that name; returns every saved region.</summary>
    public IReadOnlyList<SavedRegion> SaveRegion(string name, AreaChoice area)
    {
        _settings.Upsert(SavedRegion.From(name, area));
        SaveSettings();
        return _settings.Regions;
    }

    public void DeleteRegion(string name)
    {
        _settings.Remove(name);
        SaveSettings();
    }

    // ---- Settings ----

    public void SetProgramAudio(AudioMode mode)
    {
        _settings.ProgramAudio = mode;
        SaveSettings();
    }

    private void SaveSettings()
    {
        _store.Save(_settings);
        RaiseStateChanged();
    }

    /// <summary>Opens the settings in MindAttic.Vault.Desktop, whose saves come back through the file watcher; false when it isn't installed.</summary>
    public bool OpenSettings()
    {
        if (MindAttic.Vault.Launch.VaultSettings.Open(TraySettings.AppId)) return true;
        NotifyError("MindAttic Vault isn't installed", $"Install MindAttic Vault to change these settings, or edit {_store.FilePath}.");
        return false;
    }

    /// <summary>Puts a save from Vault into effect; hotkeys another app holds are refused and the old ones kept.</summary>
    private void ApplySavedSettings()
    {
        // TryLoad (MindAttic.Vault 8.0.0, M.CAPT-T146) fails explicitly for a file it can't read or parse (Vault
        // mid-write, a typo in a hand edit). Applying defaults then would blank Regions in memory and the next
        // SaveRegion would persist the loss, so keep the last good settings until the file reads cleanly. A missing
        // or empty file (TryLoad's success-with-defaults cases) is skipped the same way.
        if (!HasSavedSettings(_store.FilePath) || !_store.TryLoad(out var next)) return;
        if (!next.Hotkeys().SequenceEqual(_settings.Hotkeys()))
        {
            if (_hotkeys.Apply(_settings.Hotkeys(), next.Hotkeys()) is { } problem)
                NotifyError("Hotkey not available", problem + Environment.NewLine + "Keeping the previous hotkeys.");
            else
                (_settings.RecordHotkey, _settings.ScreenshotHotkey, _settings.FocusedRecordHotkey) =
                    (next.RecordHotkey, next.ScreenshotHotkey, next.FocusedRecordHotkey);
        }
        _settings.OutputRoot = next.OutputRoot;
        _settings.DefaultVideo = next.DefaultVideo;
        _settings.DefaultImage = next.DefaultImage;
        _settings.Regions = next.Regions;
        _settings.Apps = next.Apps;
        _settings.RecordMindAtticApps = next.RecordMindAtticApps;
        _settings.AskBeforeRecording = next.AskBeforeRecording;
        _settings.PromptSeconds = next.PromptSeconds;
        _settings.MindAtticFolders = next.MindAtticFolders;
        _settings.ExcludedApps = next.ExcludedApps;
        _settings.ProgramAudio = next.ProgramAudio;
        _settings.UiHostIdleExitSeconds = next.UiHostIdleExitSeconds;
        _settings.UiHostRefreshSeconds = next.UiHostRefreshSeconds;
        _mindAttic = MindAtticApps.From(_settings);
        _watcher.Refresh();
        RegisterStartup(next.StartWithWindows);
        _settings.StartWithWindows = next.StartWithWindows;
        RaiseStateChanged();
    }

    // True when the settings file exists and isn't empty (an empty file is a hand edit mid-truncate, not "no settings").
    private static bool HasSavedSettings(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // ---- Output and notifications ----

    /// <summary>The folder captures go to, created when missing.</summary>
    public string CapturesFolder()
    {
        var root = CreateOptions(DesktopApp).OutputRoot;
        if (!Directory.Exists(root)) root = new CaptureOptions().FallbackRoot;
        Directory.CreateDirectory(root);
        return root;
    }

    /// <summary>Notifies the finished capture: every file written (lossless master and its MP4 copy sit side by side); clicking shows it.</summary>
    private void Report(CaptureResult result)
    {
        var (title, text) = CaptureReport.Describe(result, _recorder.LastSessionFolder);
        if (result.Succeeded)
        {
            SetLastCapture(result.PrimaryFile);
            Notify(title, text, clickOpens: result.PrimaryFile);
            CaptureFinished?.Invoke(result);
        }
        else
        {
            Notify(title, text, TrayNotificationLevel.Error, _recorder.LastSessionFolder);
            CaptureFailed?.Invoke(FailureOf(result));
        }
    }

    private void SetLastCapture(string? file)
    {
        _lastCapture = file;
        RaiseStateChanged();
    }

    private void NotifyError(string title, string text) => Notify(title, text, TrayNotificationLevel.Error);

    private void Notify(string title, string text, TrayNotificationLevel level = TrayNotificationLevel.Info, string? clickOpens = null) =>
        Notification?.Invoke(new TrayNotification(title, text, level, clickOpens));

    /// <summary>Stops and saves any recording, one still starting included, then lets go of the hotkeys and watchers.</summary>
    public async Task ExitAsync()
    {
        // A recording still starting can't be stopped yet: wait for it, then stop it, so Exit never abandons one.
        for (var waited = 0; waited < 300; waited++)
        {
            if (State == RecorderState.Recording) await StopAsync();
            else if (State is RecorderState.Starting or RecorderState.Stopping) await Task.Delay(500);
            else break;
        }
        _exited = true;
        _settingsWatcher?.Dispose();
        _settingsDebounce.Dispose();
        _watcher.Dispose();
        _hotkeys.Dispose();
        _tick.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint { public int X, Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out CursorPoint point);
}
