using System.Diagnostics;
using System.Reflection;
using MindAttic.Media.Capture.Windows;

namespace MindAttic.Media.Capture.Tray;

/// <summary>What the hotkeys capture: the last screen, app or area recorded, shot or armed from the selector.</summary>
internal sealed record ArmedTarget(CaptureTarget Target, string App, string Label, VideoFormat Video, ImageFormat Image, AudioMode? Audio = null)
{
    public PixelRect? Area => Target is RegionTarget r ? r.Rect : null;
}

/// <summary>The tray icon, its menu, the hotkeys and the one recording they control.</summary>
internal sealed class TrayApp : ApplicationContext
{
    private const string DesktopApp = "Desktop";

    private readonly NotifyIcon _icon;
    private readonly ContextMenuStrip _menu = new();
    private readonly Recorder _recorder;
    private readonly System.Windows.Forms.Timer _tick = new() { Interval = 1000 };
    private readonly TraySettings _settings;
    private readonly MindAttic.Vault.Settings.JsonSettingsStore<TraySettings> _store = TraySettings.CreateStore();
    private readonly FileSystemWatcher? _settingsWatcher;
    private readonly HotkeyWindow _hotkeys = new();
    private readonly AppWatcher _watcher;
    // The started app being recorded; its exit stops the recording.
    private Process? _recordingApp;
    private AreaChoice? _lastArea;
    private ArmedTarget _armed;
    private RecordingBorder? _border;
    private string? _lastCapture;
    private string? _balloonOpens;
    // Which programs count as MindAttic apps recorded on start; rebuilt when the settings change (M.CAPT-T362).
    private MindAtticApps _mindAttic;
    // The program being recorded and followed (Record From, a MindAttic app, a Record on Next Start app): its window
    // is found again when it closes or changes size, and an automatic start's keep-or-discard prompt (M.CAPT-T362/T363).
    private ProgramSession? _session;
    private bool _following;

    private sealed class ProgramSession(string app, string name, int pid, WindowInfo window, bool automatic)
    {
        public string App { get; } = app;
        public string Name { get; } = name;
        public int Pid { get; } = pid;
        /// <summary>Started on its own (not picked from the menu): it asks before keeping, and a short first take is a splash.</summary>
        public bool Automatic { get; } = automatic;
        public nint Hwnd { get; set; } = window.Hwnd;
        public (int W, int H) Size { get; set; } = SizeOf(window);
        /// <summary>A new size seen on the last check; it must hold for one more check before the recording moves to it.</summary>
        public (int W, int H)? NewSize { get; set; }
        public int Part { get; set; } = 1;
        /// <summary>Each saved part's MP4 and frame size, joined into one MP4 when the recording ends.</summary>
        public List<(string Mp4, (int W, int H) Size)> Parts { get; } = [];
        /// <summary>The owner answered No: nothing of this run is kept.</summary>
        public bool Declined { get; set; }
        /// <summary>Closes the prompt when the recording ends before it is answered.</summary>
        public CancellationTokenSource? Prompt { get; set; }

        public static (int W, int H) SizeOf(WindowInfo w) => (w.Bounds.Width & ~1, w.Bounds.Height & ~1);
    }

    public TrayApp()
    {
        _settings = TraySettings.Load(PrimaryMonitor(), _store);
        _mindAttic = MindAtticApps.From(_settings);
        _armed = ScreenTarget(Desktop.GetMonitors().FirstOrDefault(m => m.IsPrimary)?.Index ?? 0);
        _recorder = new Recorder(CreateOptions);
        _recorder.StateChanged += UpdateIcon;
        // The valve has already stopped and exported the recording; stopping here reports it and returns to idle.
        var ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _recorder.LimitReached += reason => ui.Post(state =>
        {
            if (_recorder.State == RecorderState.Recording) _ = StopAsync();
        }, null);
        _menu.Opening += (_, _) => BuildMenu();
        _icon = new NotifyIcon { Icon = TrayIcons.Idle, Text = "MindAttic Capture", ContextMenuStrip = _menu, Visible = true };
        _icon.MouseClick += OnIconClick;
        _icon.BalloonTipClicked += OnBalloonClicked;
        _tick.Tick += (_, _) =>
        {
            if (_recorder.State == RecorderState.Recording)
            {
                if (_recordingApp is { HasExited: true }) _ = StopAsync();
                else if (_session is { } session && !_following) CheckProgramWindow(session);
            }
            UpdateIcon();
        };
        _hotkeys.Pressed += OnHotkey;
        _watcher = new AppWatcher(() => _settings.Apps, () => _settings.RecordMindAtticApps, path => _mindAttic.Matches(path));
        _watcher.WindowReady += (path, pid, window) => _ = OnAppStartedAsync(path, pid, window);
        RegisterHotkeys();
        if (_settings.StartWithWindows != StartupRegistration.IsEnabled()) StartupRegistration.Set(_settings.StartWithWindows);
        BuildMenu();
        UpdateIcon();

        // Edits saved in MindAttic.Vault.Desktop take effect without restarting the tray.
        try
        {
            _settingsWatcher = new FileSystemWatcher(_store.Directory, _store.FileName)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime,
            };
            var debounce = new System.Windows.Forms.Timer { Interval = 300 };
            debounce.Tick += (_, _) => { debounce.Stop(); ApplySavedSettings(); };
            FileSystemEventHandler changed = (_, _) => ui.Post(_ => { debounce.Stop(); debounce.Start(); }, null);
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

    private void RegisterHotkeys()
    {
        if (TryRegisterHotkeys() is { } problem) ShowError("Hotkey not available", problem);
    }

    private string? TryRegisterHotkeys()
    {
        _hotkeyProblems.Clear();
        foreach (var (action, keys) in _settings.Hotkeys())
            if (_hotkeys.Register(action, keys) is { } problem) _hotkeyProblems[action] = problem;
        return _hotkeyProblems.Count > 0 ? string.Join(Environment.NewLine, _hotkeyProblems.Values) : null;
    }

    // Why each hotkey that should be bound isn't (another app holds it, or it doesn't parse); shown in the Hotkeys menu.
    private readonly Dictionary<TrayHotkey, string> _hotkeyProblems = [];

    // A hotkey change saved in Vault that was refused, so the previous hotkeys are still in use; null once one applies.
    private string? _refusedHotkeySave;

    /// <summary>What each hotkey does, as the Hotkeys menu names it.</summary>
    internal static string HotkeyLabel(TrayHotkey hotkey) => hotkey switch
    {
        TrayHotkey.Record => "Record armed target",
        TrayHotkey.RecordFocused => "Record focused window",
        TrayHotkey.Screenshot => "Screenshot armed target",
        _ => hotkey.ToString(),
    };

    /// <summary>
    /// Hotkeys: each binding as it is now (off, or why it isn't bound), any refused change from Vault, and
    /// Change Hotkeys... which opens the Capture tab in MindAttic.Vault.Desktop; saves there re-register live.
    /// </summary>
    private ToolStripMenuItem HotkeysMenu()
    {
        var menu = new ToolStripMenuItem("Hotkeys");
        foreach (var (action, keys) in _settings.Hotkeys().OrderBy(h => h.Action == TrayHotkey.Screenshot))
        {
            var binding = string.IsNullOrWhiteSpace(keys) ? "Off" : keys;
            var text = _hotkeyProblems.ContainsKey(action) ? $"{HotkeyLabel(action)} (not available)" : HotkeyLabel(action);
            menu.DropDownItems.Add(new ToolStripMenuItem(text, null, (_, _) => OpenSettings())
            {
                ShortcutKeyDisplayString = binding,
                ToolTipText = _hotkeyProblems.TryGetValue(action, out var why) ? why : "Click to change it in Settings.",
                ForeColor = _hotkeyProblems.ContainsKey(action) ? Color.Firebrick : SystemColors.ControlText,
            });
        }
        if (_refusedHotkeySave is { } refused)
        {
            menu.DropDownItems.Add(new ToolStripSeparator());
            menu.DropDownItems.Add(new ToolStripMenuItem(Ellipsize("Change not applied: " + refused), null, (_, _) => OpenSettings())
            {
                ToolTipText = refused + Environment.NewLine + "The previous hotkeys are still in use.",
                ForeColor = Color.Firebrick,
            });
        }
        menu.DropDownItems.Add(new ToolStripSeparator());
        menu.DropDownItems.Add(new ToolStripMenuItem("Change Hotkeys...", null, (_, _) => OpenSettings()));
        return menu;
    }

    /// <summary>Settings are edited in MindAttic.Vault.Desktop; its saves come back through the file watcher.</summary>
    private void OpenSettings()
    {
        if (!MindAttic.Vault.Launch.VaultSettings.Open(TraySettings.AppId))
            ShowError("MindAttic Vault isn't installed", $"Install MindAttic Vault to change these settings, or edit {_store.FilePath}.");
    }

    /// <summary>Puts a save from Vault into effect; hotkeys another app holds are refused and the old ones kept.</summary>
    private void ApplySavedSettings()
    {
        // TryLoad (MindAttic.Vault 8.0.0, M.CAPT-T146) fails explicitly for a file it can't read or parse (Vault
        // mid-write, a typo in a hand edit). Applying defaults then would blank Regions in memory and the next
        // SaveRegion would persist the loss, so keep the last good settings until the file reads cleanly. A missing
        // or empty file (TryLoad's success-with-defaults cases) is skipped the same way.
        if (!HasSavedSettings(_store.FilePath) || !_store.TryLoad(out var next)) return;
        if (next.RecordHotkey != _settings.RecordHotkey || next.ScreenshotHotkey != _settings.ScreenshotHotkey
            || next.FocusedRecordHotkey != _settings.FocusedRecordHotkey)
        {
            var (oldRecord, oldShot, oldFocused) = (_settings.RecordHotkey, _settings.ScreenshotHotkey, _settings.FocusedRecordHotkey);
            var before = _settings.Hotkeys();
            (_settings.RecordHotkey, _settings.ScreenshotHotkey, _settings.FocusedRecordHotkey) =
                (next.RecordHotkey, next.ScreenshotHotkey, next.FocusedRecordHotkey);
            TryRegisterHotkeys();
            // Only a binding this save changed can refuse it: one that was already unbound (another app holds it)
            // must not veto an unrelated, valid change.
            var changed = _settings.Hotkeys().Where(h => before.First(b => b.Action == h.Action).Keys != h.Keys).Select(h => h.Action).ToList();
            var refused = changed.Where(_hotkeyProblems.ContainsKey).Select(a => _hotkeyProblems[a]).ToList();
            if (refused.Count > 0)
            {
                var problem = string.Join(Environment.NewLine, refused);
                (_settings.RecordHotkey, _settings.ScreenshotHotkey, _settings.FocusedRecordHotkey) = (oldRecord, oldShot, oldFocused);
                TryRegisterHotkeys();
                _refusedHotkeySave = problem.Replace(Environment.NewLine, " ");
                ShowError("Hotkey not available", problem + Environment.NewLine + "Keeping the previous hotkeys.");
            }
            else _refusedHotkeySave = null;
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
        _mindAttic = MindAtticApps.From(_settings);
        _watcher.Refresh();
        if (next.StartWithWindows != StartupRegistration.IsEnabled()) StartupRegistration.Set(next.StartWithWindows);
        _settings.StartWithWindows = next.StartWithWindows;
        UpdateIcon();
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

    private void OnHotkey(TrayHotkey hotkey)
    {
        if (hotkey == TrayHotkey.Screenshot)
        {
            _ = ScreenshotAsync(_armed);
            return;
        }
        if (_recorder.State == RecorderState.Recording) _ = StopAsync();
        // The focused-window hotkey resolves its target at press time, so one key records whatever app is in front.
        // It doesn't re-arm the Record hotkey, which keeps the screen, app or area chosen in the menu.
        else if (_recorder.State == RecorderState.Idle)
            _ = hotkey == TrayHotkey.RecordFocused ? RecordAsync(FocusedTarget(), arm: false) : RecordAsync(_armed);
    }

    /// <summary>
    /// What the focused-window hotkey records: the lossless FFV1 master first, then on stop an H.264 MP4 rendered
    /// from that finished master beside it (the Exporter's MP4 pass reads the .mkv; nothing is encoded twice live).
    /// </summary>
    internal const VideoFormat FocusedVideo = VideoFormat.LosslessAndMp4;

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
        var cursor = Cursor.Position;
        var monitors = Desktop.GetMonitors();
        var under = monitors.FirstOrDefault(m => m.Bounds.Contains(new PixelRect(cursor.X, cursor.Y, 1, 1)))
                    ?? monitors.FirstOrDefault(m => m.IsPrimary);
        return ScreenTarget(under?.Index ?? 0) with { Video = FocusedVideo };
    }

    private void OnIconClick(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        if (_recorder.State == RecorderState.Recording)
        {
            _ = StopAsync();
            return;
        }
        // NotifyIcon only opens its menu on right-click; reuse its own (non-public) opener for left-click.
        typeof(NotifyIcon).GetMethod("ShowContextMenu", BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(_icon, null);
    }

    private void BuildMenu()
    {
        _menu.Items.Clear();
        var idle = _recorder.State == RecorderState.Idle;
        var recording = _recorder.State == RecorderState.Recording;

        _menu.Items.Add(new ToolStripMenuItem(recording ? StopText() : $"Record {Ellipsize(_armed.Label)}", null, (_, _) => OnHotkey(TrayHotkey.Record))
        {
            ShortcutKeyDisplayString = _settings.RecordHotkey, Enabled = idle || recording, Font = new Font(_menu.Font, FontStyle.Bold),
            ToolTipText = recording ? "Stops and saves it: the lossless master, then an MP4 made from it." : null,
        });
        if (recording)
            _menu.Items.Add(new ToolStripMenuItem("Dispose Recording", null, (_, _) => _ = DisposeRecordingAsync())
            {
                ToolTipText = "Stops and throws the recording away; nothing is saved.",
            });
        _menu.Items.Add(new ToolStripMenuItem($"Screenshot {Ellipsize(_armed.Label)}", null, (_, _) => OnHotkey(TrayHotkey.Screenshot))
        {
            ShortcutKeyDisplayString = _settings.ScreenshotHotkey,
        });
        _menu.Items.Add(new ToolStripSeparator());

        var windows = AppWindowList.Get();
        _menu.Items.Add(MonitorMenu("Record Screen", m => _ = RecordAsync(ScreenTarget(m.Index)), idle));
        _menu.Items.Add(WindowMenu("Record App", windows, w => _ = RecordAsync(AppTarget(w)), idle));
        _menu.Items.Add(RecordFromMenu(windows, (w, path) => _ = RecordProgramAsync(w, path), idle));
        _menu.Items.Add(new ToolStripMenuItem("Record Area...", null, (_, _) => _ = PickAreaAsync()) { Enabled = idle });

        var screenshot = new ToolStripMenuItem("Screenshot");
        screenshot.DropDownItems.Add(MonitorMenu("Screen", m => _ = ScreenshotAsync(ScreenTarget(m.Index)), true));
        screenshot.DropDownItems.Add(WindowMenu("App", windows, w => _ = ScreenshotAsync(AppTarget(w)), true));
        screenshot.DropDownItems.Add(new ToolStripMenuItem("Area...", null, (_, _) => _ = PickAreaAsync()));
        _menu.Items.Add(screenshot);
        _menu.Items.Add(RegionsMenu(idle));
        _menu.Items.Add(AppsMenu(windows));

        _menu.Items.Add(new ToolStripSeparator());
        var last = _lastCapture is { } f && File.Exists(f) ? f : null;
        _menu.Items.Add(new ToolStripMenuItem("Open Last Capture", null, (_, _) => OpenFile(last!)) { Enabled = last is not null });
        _menu.Items.Add(new ToolStripMenuItem("Show Last Capture in Folder", null, (_, _) => ShowInExplorer(last!)) { Enabled = last is not null });
        _menu.Items.Add(new ToolStripMenuItem("Open Captures Folder", null, (_, _) => OpenCapturesFolder()));
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(AudioMenu());
        _menu.Items.Add(HotkeysMenu());
        _menu.Items.Add(new ToolStripMenuItem("Settings...", null, (_, _) => OpenSettings()));
        _menu.Items.Add(new ToolStripMenuItem("Exit", null, (_, _) => _ = ExitAsync()));
    }

    private static string Ellipsize(string text) => (text.Length > 40 ? text[..37] + "..." : text).Replace("&", "&&");

    private ArmedTarget ScreenTarget(int index) =>
        new(CaptureTarget.Monitor(index), DesktopApp, $"Screen {index + 1}", _settings.DefaultVideo, _settings.DefaultImage);

    private ArmedTarget AppTarget(WindowInfo w) =>
        new(CaptureTarget.Window(w.Hwnd), w.ProcessName.Length > 0 ? w.ProcessName : "App", w.Title, _settings.DefaultVideo, _settings.DefaultImage);

    private static ArmedTarget AreaTarget(AreaChoice a, string? name = null)
    {
        var r = a.Region;
        return new(CaptureTarget.Region(r.X, r.Y, r.Width, r.Height), DesktopApp, name ?? $"Area {r.Width}x{r.Height}", a.Video, a.Image);
    }

    /// <summary>One item per monitor ("Screen 1 (primary) 2560x1440"); a single monitor still gets a submenu so the shape never changes.</summary>
    private static ToolStripMenuItem MonitorMenu(string text, Action<MonitorInfo> pick, bool enabled)
    {
        var menu = new ToolStripMenuItem(text) { Enabled = enabled };
        foreach (var m in Desktop.GetMonitors())
        {
            var label = $"Screen {m.Index + 1}{(m.IsPrimary ? " (primary)" : "")}  {m.Bounds.Width}x{m.Bounds.Height}";
            menu.DropDownItems.Add(new ToolStripMenuItem(label, null, (_, _) => pick(m)));
        }
        return menu;
    }

    /// <summary>One item per open app window; recordings follow the window (Windows Graphics Capture) at its own size.</summary>
    private static ToolStripMenuItem WindowMenu(string text, IReadOnlyList<WindowInfo> windows, Action<WindowInfo> pick, bool enabled)
    {
        var menu = new ToolStripMenuItem(text) { Enabled = enabled && windows.Count > 0 };
        foreach (var w in windows)
            menu.DropDownItems.Add(new ToolStripMenuItem(AppWindowList.MenuText(w), AppWindowList.Icon(w.Hwnd), (_, _) => pick(w)));
        return menu;
    }

    /// <summary>Saved Regions: each one can be recorded or shot straight away, armed for the hotkeys, adjusted in the selector, or deleted.</summary>
    private ToolStripMenuItem RegionsMenu(bool idle)
    {
        var menu = new ToolStripMenuItem("Saved Regions") { Enabled = _settings.Regions.Count > 0 };
        foreach (var region in _settings.Regions)
        {
            var r = region.Rect;
            var item = new ToolStripMenuItem($"{region.Name.Replace("&", "&&")}  ({r.Width}x{r.Height}, {region.Ratio})");
            item.DropDownItems.Add(new ToolStripMenuItem("Record", null, (_, _) => _ = RecordAsync(Remember(region))) { Enabled = idle });
            item.DropDownItems.Add(new ToolStripMenuItem("Screenshot", null, (_, _) => _ = ScreenshotAsync(Remember(region))));
            item.DropDownItems.Add(new ToolStripMenuItem("Arm for Hotkeys", null, (_, _) => Arm(Remember(region))));
            item.DropDownItems.Add(new ToolStripMenuItem("Adjust...", null, (_, _) => _ = PickAreaAsync(region.ToChoice())) { Enabled = idle });
            item.DropDownItems.Add(new ToolStripSeparator());
            item.DropDownItems.Add(new ToolStripMenuItem("Delete", null, (_, _) => DeleteRegion(region.Name)));
            menu.DropDownItems.Add(item);
        }
        return menu;
    }

    /// <summary>
    /// Record on Next Start: each registered app, checked while it will be recorded, with Next Start (one-shot),
    /// Every Start and Remove; Add Running App lists open windows' programs and Add Program... picks any .exe.
    /// Adding an app arms it for its next start. Apps are told apart by full exe path, so Debug and Release differ.
    /// </summary>
    private ToolStripMenuItem AppsMenu(IReadOnlyList<WindowInfo> windows)
    {
        var menu = new ToolStripMenuItem("Record on Next Start");
        menu.DropDownItems.Add(new ToolStripMenuItem("Every MindAttic App", null, (_, _) =>
        {
            _settings.RecordMindAtticApps = !_settings.RecordMindAtticApps;
            SaveApps();
        })
        {
            Checked = _settings.RecordMindAtticApps,
            ToolTipText = "Records any program started from " + string.Join(" or ", _mindAttic.Roots.Select(r => r.TrimEnd('\\'))) + " (Settings lists the ones never recorded).",
        });
        menu.DropDownItems.Add(new ToolStripSeparator());
        foreach (var app in _settings.Apps)
        {
            var item = new ToolStripMenuItem(app.Name.Replace("&", "&&")) { Checked = app.Watching, ToolTipText = app.Path };
            item.DropDownItems.Add(new ToolStripMenuItem("Next Start", null, (_, _) => { app.Armed = !app.Armed; SaveApps(); }) { Checked = app.Armed });
            item.DropDownItems.Add(new ToolStripMenuItem("Every Start", null, (_, _) => { app.Always = !app.Always; SaveApps(); }) { Checked = app.Always });
            item.DropDownItems.Add(new ToolStripSeparator());
            item.DropDownItems.Add(new ToolStripMenuItem("Remove", null, (_, _) => { _settings.Apps.Remove(app); SaveApps(); }));
            menu.DropDownItems.Add(item);
        }
        if (_settings.Apps.Count > 0) menu.DropDownItems.Add(new ToolStripSeparator());

        var running = new ToolStripMenuItem("Add Running App");
        var programs = windows.Select(w => (Window: w, Path: AppWatcher.ExePath(w.ProcessId)))
            .Where(x => x.Path is not null && !_settings.Apps.Any(a => a.Is(x.Path)))
            .DistinctBy(x => x.Path, StringComparer.OrdinalIgnoreCase);
        foreach (var (w, path) in programs)
            running.DropDownItems.Add(new ToolStripMenuItem(AppWindowList.MenuText(w), AppWindowList.Icon(w.Hwnd), (_, _) => ArmApp(path!)) { ToolTipText = path });
        running.Enabled = running.DropDownItems.Count > 0;
        menu.DropDownItems.Add(running);
        menu.DropDownItems.Add(new ToolStripMenuItem("Add Program...", null, (_, _) => PickApp()));
        return menu;
    }

    private void PickApp()
    {
        using var dialog = new OpenFileDialog { Title = "Record this program the next time it starts", Filter = "Programs (*.exe)|*.exe" };
        if (dialog.ShowDialog() == DialogResult.OK) ArmApp(dialog.FileName);
    }

    private void ArmApp(string exePath)
    {
        var app = _settings.App(exePath);
        app.Armed = true;
        SaveApps();
        Notify($"Ready: {app.Name}", "Records it the next time it starts: lossless, then an MP4 at the same size when you stop it from the tray or the app exits.",
            ToolTipIcon.Info, 5000, null);
    }

    private void SaveApps()
    {
        _store.Save(_settings);
        _watcher.Refresh();
        UpdateIcon();
    }

    /// <summary>
    /// A registered app, or any MindAttic app (M.CAPT-T362), started and showed its window: records that window
    /// lossless at its own size with audio (the MP4 is exported from it on stop), then asks whether to keep it.
    /// A one-shot arm is used up once the recording has started.
    /// </summary>
    private async Task OnAppStartedAsync(string path, int pid, WindowInfo window)
    {
        var app = _settings.Apps.FirstOrDefault(a => a.Is(path)) is { Watching: true } registered ? registered : null;
        if (app is null && !(_settings.RecordMindAtticApps && _mindAttic.Matches(path))) return;
        // A TourGroup (agp tourgroup play) records the apps it starts itself, one capture per entry (M.CAPT-T365).
        if (TourGroupRecording()) return;
        var name = ProgramName(path, window);
        var display = app?.Name ?? Display(name, window);
        if (_recorder.State != RecorderState.Idle)
        {
            Notify($"{display} started", "Not recorded: another recording is running."
                + (app is not null ? " It stays set to record its next start." : ""), ToolTipIcon.Warning, 6000, null);
            return;
        }
        if (await StartProgramAsync(name, display, pid, window, automatic: true) is not { } session) return;
        if (app is { Armed: true })
        {
            app.Armed = false;
            SaveApps();
        }
        if (_settings.AskBeforeRecording) await AskToKeepAsync(session, window.Bounds);
        else Notify($"Recording {display}", KeepHint, ToolTipIcon.Info, 4000, null);
    }

    /// <summary>The mutex Auto.GamePlay's TourGroup holds while it records its entries.</summary>
    internal const string TourGroupMutex = @"Local\MindAttic.TourGroup.Recording";

    internal static bool TourGroupRecording()
    {
        if (!Mutex.TryOpenExisting(TourGroupMutex, out var mutex)) return false;
        mutex.Dispose();
        return true;
    }

    /// <summary>
    /// Record From: any running program picked from the menu, MindAttic or not (M.CAPT-T363). Recorded lossless with
    /// audio and followed like an automatic start, with no prompt (you just asked for it).
    /// </summary>
    private async Task RecordProgramAsync(WindowInfo window, string? path)
    {
        if (_recorder.State != RecorderState.Idle) return;
        var name = ProgramName(path, window);
        var display = Display(name, window);
        if (await StartProgramAsync(name, display, window.ProcessId, window, automatic: false) is null) return;
        Notify($"Recording {display}", "Lossless with audio. If it changes resolution or opens a new window, the recording follows it. "
            + KeepHint, ToolTipIcon.Info, 5000, null);
    }

    private const string KeepHint = "Right-click the tray icon: Stop saves it (lossless, then MP4), Dispose throws it away. It also stops when the app exits.";

    private static string ProgramName(string? path, WindowInfo window) =>
        window.ProcessName.Length > 0 ? window.ProcessName : path is not null ? Path.GetFileNameWithoutExtension(path) : "App";

    private static string Display(string name, WindowInfo window) =>
        window.Title.Length > 0 && window.Title != name ? $"{name} ({window.Title})" : name;

    /// <summary>Starts recording <paramref name="window"/> and follows its program; null when the recording didn't start.</summary>
    private async Task<ProgramSession?> StartProgramAsync(string name, string display, int pid, WindowInfo window, bool automatic)
    {
        var session = new ProgramSession(name, display, pid, window, automatic);
        await RecordAsync(ProgramTarget(session, window), arm: false);
        if (_recorder.State != RecorderState.Recording) return null;
        try
        {
            _recordingApp = Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
            _recordingApp = null;
        }
        return _session = session;
    }

    private ArmedTarget ProgramTarget(ProgramSession session, WindowInfo window)
    {
        var title = window.Title.Length > 0 ? window.Title : session.App;
        return new(CaptureTarget.Window(window.Hwnd), session.App, session.Part > 1 ? $"{title} (part {session.Part})" : title,
            FocusedVideo, _settings.DefaultImage, _settings.ProgramAudio);
    }

    /// <summary>
    /// "Do you want to start recording?" while the recording already runs: Yes or the countdown keeps it, No disposes
    /// of it. The prompt closes by itself (counting as Yes) when the recording ends first.
    /// </summary>
    private async Task AskToKeepAsync(ProgramSession session, PixelRect near)
    {
        using var closed = new CancellationTokenSource();
        session.Prompt = closed;
        bool keep;
        try
        {
            keep = await RecordingPrompt.AskAsync(session.Name, _settings.PromptSeconds, near, closed.Token);
        }
        finally
        {
            session.Prompt = null;
        }
        if (!ReferenceEquals(_session, session)) return;
        if (keep)
        {
            Notify($"Recording {session.Name}", KeepHint, ToolTipIcon.Info, 4000, null);
            return;
        }
        session.Declined = true;
        await DisposeRecordingAsync();
    }

    /// <summary>
    /// Once a second while a program records: when its window has closed (an Unreal splash, a launcher, a game that
    /// rebuilds its window to change mode) or holds a new size for two checks (a resolution change), it moves on.
    /// </summary>
    private void CheckProgramWindow(ProgramSession session)
    {
        if (!IsWindow(session.Hwnd))
        {
            var next = Desktop.GetWindows().Where(w => w.ProcessId == session.Pid && w.Bounds.Width >= 100 && w.Bounds.Height >= 100)
                .OrderByDescending(w => w.Bounds.Area).FirstOrDefault();
            if (next is not null) _ = FollowAsync(session, next);
            return; // no window yet: checked again next second; the app's exit stops the recording
        }
        if (IsIconic(session.Hwnd)) return;
        if (Desktop.GetWindows().FirstOrDefault(w => w.Hwnd == session.Hwnd) is not { } now) return;
        var size = ProgramSession.SizeOf(now);
        if (size == session.Size || size.W < 100 || size.H < 100)
        {
            session.NewSize = null;
            return;
        }
        if (session.NewSize != size)
        {
            session.NewSize = size; // wait for it to settle (a drag-resize, a mode switch mid-flight)
            return;
        }
        _ = FollowAsync(session, now);
    }

    /// <summary>
    /// Saves the part recorded so far and carries on recording <paramref name="next"/> at its own size as the next part:
    /// a lossless master has one frame size, so a new resolution is a new file rather than a rescaled one. An automatic
    /// start's first take under a minute is dropped as the splash or loading window.
    /// </summary>
    private async Task FollowAsync(ProgramSession session, WindowInfo next)
    {
        _following = true;
        try
        {
            var splash = session.Automatic && session.Part == 1 && _recorder.Elapsed < TimeSpan.FromMinutes(1);
            if (splash) await _recorder.DiscardAsync();
            else if (await _recorder.StopAsync() is { } saved)
            {
                Report(saved);
                AddPart(session, saved);
            }
            if (!ReferenceEquals(_session, session) || session.Declined) return;
            session.Hwnd = next.Hwnd;
            session.Size = ProgramSession.SizeOf(next);
            session.NewSize = null;
            if (!splash) session.Part++;
            await RecordAsync(ProgramTarget(session, next), arm: false);
            if (_recorder.State != RecorderState.Recording) EndSession();
            else if (session.Declined) await DisposeRecordingAsync();
        }
        finally
        {
            _following = false;
        }
    }

    /// <summary>The program recording is over: closes its prompt if still open and stops watching its exit.</summary>
    private void EndSession()
    {
        var session = _session;
        _session = null;
        try { session?.Prompt?.Cancel(); } catch (ObjectDisposedException) { /* prompt already answered */ }
        _recordingApp?.Dispose();
        _recordingApp = null;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsWindow(nint hwnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsIconic(nint hwnd);

    /// <summary>
    /// Record From: one entry per running program with a window (its exe, icon and main window's title), MindAttic or
    /// not, sorted by exe name. Picking one records it lossless with audio and follows it (M.CAPT-T363).
    /// </summary>
    private static ToolStripMenuItem RecordFromMenu(IReadOnlyList<WindowInfo> windows, Action<WindowInfo, string?> pick, bool idle)
    {
        var menu = new ToolStripMenuItem("Record From");
        var programs = windows.Where(w => w.Bounds.Width >= 100 && w.Bounds.Height >= 100)
            .GroupBy(w => w.ProcessId)
            .Select(g => g.OrderByDescending(w => w.Bounds.Area).First())
            .Select(w => (Window: w, Path: AppWatcher.ExePath(w.ProcessId)))
            .GroupBy(x => x.Path ?? x.Window.ProcessName, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.Window.Bounds.Area).First())
            .OrderBy(x => x.Path is { } p ? Path.GetFileName(p) : x.Window.ProcessName, StringComparer.OrdinalIgnoreCase);
        foreach (var (w, path) in programs)
        {
            var exe = path is not null ? Path.GetFileName(path) : w.ProcessName + ".exe";
            var title = w.Title.Length > 50 ? w.Title[..47] + "..." : w.Title;
            menu.DropDownItems.Add(new ToolStripMenuItem($"{exe}  -  {title}".Replace("&", "&&"), AppWindowList.Icon(w.Hwnd), (_, _) => pick(w, path))
            {
                ToolTipText = path ?? w.ProcessName,
            });
        }
        menu.Enabled = idle && menu.DropDownItems.Count > 0;
        return menu;
    }

    private ArmedTarget Remember(SavedRegion region)
    {
        _lastArea = region.ToChoice();
        return AreaTarget(_lastArea, region.Name);
    }

    private IReadOnlyList<SavedRegion> SaveRegion(string name, AreaChoice choice)
    {
        _settings.Upsert(SavedRegion.From(name, choice));
        _store.Save(_settings);
        return _settings.Regions;
    }

    private void DeleteRegion(string name)
    {
        if (MessageBox.Show($"Delete the saved region \"{name}\"?", "MindAttic Capture", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        _settings.Remove(name);
        _store.Save(_settings);
    }

    private static PixelRect PrimaryMonitor() =>
        Desktop.GetMonitors().FirstOrDefault(m => m.IsPrimary)?.Bounds ?? new PixelRect(0, 0, 1920, 1080);

    private string StopText() => $"Stop Recording ({FormatElapsed(_recorder.Elapsed)})";

    internal static string FormatElapsed(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";

    /// <summary>
    /// Opens the area selector where the last one left off. Enter arms the area for the hotkeys; the toolbar's
    /// Record and Screenshot buttons capture it straight away.
    /// </summary>
    private async Task PickAreaAsync(AreaChoice? start = null)
    {
        var picked = await RegionOverlay.PickAsync(start ?? _lastArea ?? NewArea(), _settings.Regions, SaveRegion);
        if (picked.Action == OverlayAction.Cancel) return;
        _lastArea = picked.Choice;
        var target = AreaTarget(picked.Choice);
        switch (picked.Action)
        {
            case OverlayAction.Confirm:
                Arm(target);
                break;
            case OverlayAction.Record:
                // Let the compositor drop the overlay before the first frame is grabbed.
                await Task.Delay(150);
                await RecordAsync(target);
                break;
            case OverlayAction.Screenshot:
                await Task.Delay(150);
                await ScreenshotAsync(target);
                break;
        }
    }

    private AreaChoice NewArea() => _settings.NewArea();

    private void Arm(ArmedTarget target)
    {
        _armed = target;
        Notify($"Ready: {target.Label}", $"{_settings.RecordHotkey} starts and stops recording it; {_settings.ScreenshotHotkey} takes a screenshot.", ToolTipIcon.Info, 4000, null);
        UpdateIcon();
    }

    private async Task RecordAsync(ArmedTarget target, bool arm = true)
    {
        if (_recorder.State != RecorderState.Idle) return;
        if (arm) _armed = target;
        try
        {
            await _recorder.StartAsync(target.Target, target.App, target.Label, TrayFormats.Recording(target.Video), target.Audio);
        }
        catch (CaptureException ex)
        {
            ShowError("Recording failed to start", ex.Message);
            return;
        }
        if (target.Area is { } area)
        {
            _border = new RecordingBorder(area);
            _border.Show();
        }
    }

    private async Task StopAsync()
    {
        var session = _session;
        EndSession();
        _border?.Close();
        _border = null;
        var result = await _recorder.StopAsync();
        if (result is not null) Report(result);
        if (session is null || session.Declined) return;
        if (result is not null) AddPart(session, result);
        if (session.Parts.Count > 1) await JoinPartsAsync(session);
    }

    private static void AddPart(ProgramSession session, CaptureResult result)
    {
        if (result.Succeeded && result.Files.FirstOrDefault(f => f.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) is { } mp4)
            session.Parts.Add((mp4, session.Size));
    }

    /// <summary>
    /// A program recording that followed its app through a new window or resolution was saved in parts (each lossless
    /// master has one frame size); their MP4s are joined into one MP4 with audio beside the first part, at the largest
    /// part's size with the others letterboxed (M.CAPT-T363). The parts stay as they are.
    /// </summary>
    private async Task JoinPartsAsync(ProgramSession session)
    {
        var first = session.Parts[0].Mp4;
        var output = Path.Combine(Path.GetDirectoryName(first)!, Path.GetFileNameWithoutExtension(first) + $"_All{session.Parts.Count}Parts.mp4");
        var (w, h) = session.Parts.Select(p => p.Size).MaxBy(z => (long)z.W * z.H);
        var ffmpeg = CreateOptions(session.App).FfmpegPath;
        var parts = session.Parts.Select(p => p.Mp4).ToList();
        Notify($"Joining {session.Name}", $"Making one MP4 from its {parts.Count} parts...", ToolTipIcon.Info, 4000, null);
        try
        {
            string joined;
            try
            {
                joined = await CaptureEngine.JoinVideosAsync(parts, output, w, h, _settings.ProgramAudio != AudioMode.None, ffmpeg);
            }
            catch (CaptureException) when (_settings.ProgramAudio != AudioMode.None)
            {
                // A part without an audio track (its audio device failed) can't join with sound; keep the picture.
                joined = await CaptureEngine.JoinVideosAsync(parts, output, w, h, audio: false, ffmpeg);
            }
            _lastCapture = joined;
            Notify($"{session.Name}: one MP4", $"{parts.Count} parts joined into {Path.GetFileName(joined)}.", ToolTipIcon.Info, 8000, joined);
        }
        catch (CaptureException ex)
        {
            ShowError("Joining the parts failed", $"{ex.Message} The parts are saved one by one.");
        }
    }

    /// <summary>Audio recorded with program recordings: none, what you hear (default), or that plus the microphone.</summary>
    private ToolStripMenuItem AudioMenu()
    {
        var menu = new ToolStripMenuItem("Audio");
        foreach (var (mode, text) in new[] { (AudioMode.None, "No Audio"), (AudioMode.App, "App Audio (no microphone)"), (AudioMode.AppAndMic, "App Audio and Microphone") })
            menu.DropDownItems.Add(new ToolStripMenuItem(text, null, (_, _) =>
            {
                _settings.ProgramAudio = mode;
                _store.Save(_settings);
            })
            {
                Checked = _settings.ProgramAudio == mode,
                ToolTipText = "Recorded with Record From, MindAttic apps and Record on Next Start: lossless in the .mkv, AAC in the .mp4.",
            });
        return menu;
    }

    /// <summary>Stops the recording and saves nothing (the tray's Dispose, or No on the prompt).</summary>
    private async Task DisposeRecordingAsync()
    {
        EndSession();
        _border?.Close();
        _border = null;
        var label = _recorder.Label;
        if (await _recorder.DiscardAsync()) Notify("Recording disposed", $"{label}: nothing was saved.", ToolTipIcon.Info, 4000, null);
    }

    private async Task ScreenshotAsync(ArmedTarget target)
    {
        _armed = target;
        try
        {
            Report(await _recorder.ScreenshotAsync(target.Target, target.App, target.Label, TrayFormats.Screenshot(target.Image)));
        }
        catch (CaptureException ex)
        {
            ShowError("Screenshot failed", ex.Message);
        }
    }

    /// <summary>Notifies the finished capture: every file written (lossless master and its MP4 copy sit side by side); clicking shows it.</summary>
    private void Report(CaptureResult result)
    {
        var (title, text) = CaptureReport.Describe(result, _recorder.LastSessionFolder);
        if (result.Succeeded)
        {
            _lastCapture = result.PrimaryFile;
            Notify(title, text, ToolTipIcon.Info, 8000, result.PrimaryFile);
        }
        else Notify(title, text, ToolTipIcon.Error, 15000, _recorder.LastSessionFolder);
    }

    private void ShowError(string title, string message) => Notify(title, message, ToolTipIcon.Error, 10000, null);

    /// <summary>A balloon; <paramref name="clickOpens"/> is the file (shown selected in Explorer) or folder a click opens.</summary>
    private void Notify(string title, string text, ToolTipIcon icon, int ms, string? clickOpens)
    {
        _balloonOpens = clickOpens;
        // Windows cuts balloon text at 255 characters.
        _icon.ShowBalloonTip(ms, title, text.Length > 255 ? text[..252] + "..." : text, icon);
    }

    private void OnBalloonClicked(object? sender, EventArgs e)
    {
        if (_balloonOpens is { } path) ShowInExplorer(path);
    }

    private static void ShowInExplorer(string path)
    {
        if (File.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        else if (Directory.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    private static void OpenFile(string path)
    {
        if (File.Exists(path)) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    private void UpdateIcon()
    {
        switch (_recorder.State)
        {
            case RecorderState.Recording:
                _icon.Icon = TrayIcons.Recording;
                _icon.Text = Truncate($"Recording {FormatElapsed(_recorder.Elapsed)} - {_recorder.Label} (click or {_settings.RecordHotkey} to stop)");
                _tick.Start();
                break;
            case RecorderState.Starting or RecorderState.Stopping:
                _icon.Icon = TrayIcons.Busy;
                _icon.Text = _recorder.State == RecorderState.Starting ? "MindAttic Capture - starting..." : "MindAttic Capture - saving...";
                _tick.Stop();
                break;
            default:
                _icon.Icon = TrayIcons.Idle;
                var watching = _settings.Apps.Count(a => a.Watching);
                _icon.Text = Truncate($"MindAttic Capture - {_settings.RecordHotkey} records {_armed.Label}"
                    + (_settings.RecordMindAtticApps ? "; MindAttic apps record on start" : "")
                    + (watching > 0 ? $"; {watching} app(s) record on start" : ""));
                _tick.Stop();
                break;
        }
    }

    private static string Truncate(string text) => text.Length <= 127 ? text : text[..127];

    private void OpenCapturesFolder()
    {
        var root = CreateOptions(DesktopApp).OutputRoot;
        if (!Directory.Exists(root)) root = new CaptureOptions().FallbackRoot;
        Directory.CreateDirectory(root);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{root}\"") { UseShellExecute = true });
    }

    private async Task ExitAsync()
    {
        // A recording still starting can't be stopped yet: wait for it, then stop it, so Exit never abandons one.
        for (var waited = 0; waited < 300; waited++)
        {
            if (_recorder.State == RecorderState.Recording) await StopAsync();
            else if (_recorder.State is RecorderState.Starting or RecorderState.Stopping) await Task.Delay(500);
            else break;
        }
        _settingsWatcher?.Dispose();
        _watcher.Dispose();
        _hotkeys.Dispose();
        _icon.Visible = false;
        _icon.Dispose();
        _tick.Dispose();
        ExitThread();
    }
}
