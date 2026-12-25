using System.Diagnostics;
using System.Reflection;
using MindAttic.Media.Capture.Windows;

namespace MindAttic.Media.Capture.Tray;

/// <summary>The tray icon, its menu, dialogs and balloons: a view over <see cref="TrayController"/>, which does the work.</summary>
internal sealed class TrayApp : ApplicationContext
{
    private readonly NotifyIcon _icon;
    private readonly ContextMenuStrip _menu = new();
    private readonly TrayController _controller;
    private RecordingBorder? _border;
    private string? _balloonOpens;

    internal static string ExePath => Environment.ProcessPath!;

    public TrayApp()
    {
        // The menu above is a control, so WinForms has installed this thread's context by now.
        var ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _controller = new TrayController(ui, ExePath, (q, cancel) => RecordingPrompt.AskAsync(q.Name, q.Seconds, q.Near, cancel));
        _menu.Opening += (_, _) => BuildMenu();
        _icon = new NotifyIcon { Icon = TrayIcons.Idle, Text = "MindAttic Capture", ContextMenuStrip = _menu, Visible = true };
        _icon.MouseClick += OnIconClick;
        _icon.BalloonTipClicked += OnBalloonClicked;
        _controller.StateChanged += ShowState;
        _controller.Notification += ShowBalloon;
        _controller.Start();
        BuildMenu();
    }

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
        foreach (var (action, keys) in _controller.Settings.Hotkeys().OrderBy(h => h.Action == TrayHotkey.Screenshot))
        {
            var binding = string.IsNullOrWhiteSpace(keys) ? "Off" : keys;
            var text = _controller.HotkeyProblems.ContainsKey(action) ? $"{HotkeyLabel(action)} (not available)" : HotkeyLabel(action);
            menu.DropDownItems.Add(new ToolStripMenuItem(text, null, (_, _) => OpenSettings())
            {
                ShortcutKeyDisplayString = binding,
                ToolTipText = _controller.HotkeyProblems.TryGetValue(action, out var why) ? why : "Click to change it in Settings.",
                ForeColor = _controller.HotkeyProblems.ContainsKey(action) ? Color.Firebrick : SystemColors.ControlText,
            });
        }
        if (_controller.RefusedHotkeySave is { } refused)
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
    private void OpenSettings() => _controller.OpenSettings();

    private void OnIconClick(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        if (_controller.State == RecorderState.Recording)
        {
            _ = _controller.StopAsync();
            return;
        }
        // NotifyIcon only opens its menu on right-click; reuse its own (non-public) opener for left-click.
        typeof(NotifyIcon).GetMethod("ShowContextMenu", BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(_icon, null);
    }

    private void BuildMenu()
    {
        _menu.Items.Clear();
        var idle = _controller.State == RecorderState.Idle;
        var recording = _controller.State == RecorderState.Recording;

        _menu.Items.Add(new ToolStripMenuItem(recording ? StopText() : $"Record {Ellipsize(_controller.Armed.Label)}", null, (_, _) => _controller.Press(TrayHotkey.Record))
        {
            ShortcutKeyDisplayString = _controller.Settings.RecordHotkey, Enabled = idle || recording, Font = new Font(_menu.Font, FontStyle.Bold),
            ToolTipText = recording ? "Stops and saves it: the lossless master, then an MP4 made from it." : null,
        });
        if (recording)
            _menu.Items.Add(new ToolStripMenuItem("Dispose Recording", null, (_, _) => _ = _controller.DisposeRecordingAsync())
            {
                ToolTipText = "Stops and throws the recording away; nothing is saved.",
            });
        _menu.Items.Add(new ToolStripMenuItem($"Screenshot {Ellipsize(_controller.Armed.Label)}", null, (_, _) => _controller.Press(TrayHotkey.Screenshot))
        {
            ShortcutKeyDisplayString = _controller.Settings.ScreenshotHotkey,
        });
        _menu.Items.Add(new ToolStripSeparator());

        var windows = AppWindowList.Get();
        _menu.Items.Add(MonitorMenu("Record Screen", m => _ = _controller.RecordAsync(_controller.ScreenTarget(m.Index)), idle));
        _menu.Items.Add(WindowMenu("Record App", windows, w => _ = _controller.RecordAsync(_controller.AppTarget(w)), idle));
        _menu.Items.Add(RecordFromMenu(windows, (w, path) => _ = _controller.RecordProgramAsync(w, path), idle));
        _menu.Items.Add(new ToolStripMenuItem("Record Area...", null, (_, _) => _ = PickAreaAsync()) { Enabled = idle });

        var screenshot = new ToolStripMenuItem("Screenshot");
        screenshot.DropDownItems.Add(MonitorMenu("Screen", m => _ = _controller.ScreenshotAsync(_controller.ScreenTarget(m.Index)), true));
        screenshot.DropDownItems.Add(WindowMenu("App", windows, w => _ = _controller.ScreenshotAsync(_controller.AppTarget(w)), true));
        screenshot.DropDownItems.Add(new ToolStripMenuItem("Area...", null, (_, _) => _ = PickAreaAsync()));
        _menu.Items.Add(screenshot);
        _menu.Items.Add(RegionsMenu(idle));
        _menu.Items.Add(AppsMenu(windows));

        _menu.Items.Add(new ToolStripSeparator());
        var last = _controller.LastCapture;
        _menu.Items.Add(new ToolStripMenuItem("Open Last Capture", null, (_, _) => OpenFile(last!)) { Enabled = last is not null });
        _menu.Items.Add(new ToolStripMenuItem("Show Last Capture in Folder", null, (_, _) => ShowInExplorer(last!)) { Enabled = last is not null });
        _menu.Items.Add(new ToolStripMenuItem("Open Captures Folder", null, (_, _) => ShowInExplorer(_controller.CapturesFolder())));
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(AudioMenu());
        _menu.Items.Add(HotkeysMenu());
        _menu.Items.Add(new ToolStripMenuItem("Settings...", null, (_, _) => OpenSettings()));
        _menu.Items.Add(new ToolStripMenuItem("Exit", null, (_, _) => _ = ExitAsync()));
    }

    private static string Ellipsize(string text) => (text.Length > 40 ? text[..37] + "..." : text).Replace("&", "&&");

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
            menu.DropDownItems.Add(new ToolStripMenuItem(AppWindowMenu.Text(w), AppWindowMenu.Icon(w.Hwnd), (_, _) => pick(w)));
        return menu;
    }

    /// <summary>Saved Regions: each one can be recorded or shot straight away, armed for the hotkeys, adjusted in the selector, or deleted.</summary>
    private ToolStripMenuItem RegionsMenu(bool idle)
    {
        var menu = new ToolStripMenuItem("Saved Regions") { Enabled = _controller.Settings.Regions.Count > 0 };
        foreach (var region in _controller.Settings.Regions)
        {
            var r = region.Rect;
            var item = new ToolStripMenuItem($"{region.Name.Replace("&", "&&")}  ({r.Width}x{r.Height}, {region.Ratio})");
            item.DropDownItems.Add(new ToolStripMenuItem("Record", null, (_, _) => _ = _controller.RecordAsync(_controller.RegionTarget(region))) { Enabled = idle });
            item.DropDownItems.Add(new ToolStripMenuItem("Screenshot", null, (_, _) => _ = _controller.ScreenshotAsync(_controller.RegionTarget(region))));
            item.DropDownItems.Add(new ToolStripMenuItem("Arm for Hotkeys", null, (_, _) => _controller.Arm(_controller.RegionTarget(region))));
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
        menu.DropDownItems.Add(new ToolStripMenuItem("Every MindAttic App", null, (_, _) => _controller.ToggleMindAtticApps())
        {
            Checked = _controller.Settings.RecordMindAtticApps,
            ToolTipText = "Records any program started from " + string.Join(" or ", _controller.MindAtticRoots.Select(r => r.TrimEnd('\\'))) + " (Settings lists the ones never recorded).",
        });
        menu.DropDownItems.Add(new ToolStripSeparator());
        foreach (var app in _controller.Settings.Apps)
        {
            var item = new ToolStripMenuItem(app.Name.Replace("&", "&&")) { Checked = app.Watching, ToolTipText = app.Path };
            item.DropDownItems.Add(new ToolStripMenuItem("Next Start", null, (_, _) => _controller.ToggleNextStart(app.Path)) { Checked = app.Armed });
            item.DropDownItems.Add(new ToolStripMenuItem("Every Start", null, (_, _) => _controller.ToggleAlways(app.Path)) { Checked = app.Always });
            item.DropDownItems.Add(new ToolStripSeparator());
            item.DropDownItems.Add(new ToolStripMenuItem("Remove", null, (_, _) => _controller.RemoveApp(app.Path)));
            menu.DropDownItems.Add(item);
        }
        if (_controller.Settings.Apps.Count > 0) menu.DropDownItems.Add(new ToolStripSeparator());

        var running = new ToolStripMenuItem("Add Running App");
        foreach (var (w, path) in _controller.AddablePrograms(windows))
            running.DropDownItems.Add(new ToolStripMenuItem(AppWindowMenu.Text(w), AppWindowMenu.Icon(w.Hwnd), (_, _) => _controller.ArmApp(path)) { ToolTipText = path });
        running.Enabled = running.DropDownItems.Count > 0;
        menu.DropDownItems.Add(running);
        menu.DropDownItems.Add(new ToolStripMenuItem("Add Program...", null, (_, _) => PickApp()));
        return menu;
    }

    private void PickApp()
    {
        using var dialog = new OpenFileDialog { Title = "Record this program the next time it starts", Filter = "Programs (*.exe)|*.exe" };
        if (dialog.ShowDialog() == DialogResult.OK) _controller.ArmApp(dialog.FileName);
    }

    /// <summary>
    /// Record From: one entry per running program with a window (its exe, icon and main window's title), MindAttic or
    /// not, sorted by exe name. Picking one records it lossless with audio and follows it (M.CAPT-T363).
    /// </summary>
    private static ToolStripMenuItem RecordFromMenu(IReadOnlyList<WindowInfo> windows, Action<WindowInfo, string?> pick, bool idle)
    {
        var menu = new ToolStripMenuItem("Record From");
        foreach (var (w, path) in TrayController.Programs(windows))
        {
            var exe = path is not null ? Path.GetFileName(path) : w.ProcessName + ".exe";
            var title = w.Title.Length > 50 ? w.Title[..47] + "..." : w.Title;
            menu.DropDownItems.Add(new ToolStripMenuItem($"{exe}  -  {title}".Replace("&", "&&"), AppWindowMenu.Icon(w.Hwnd), (_, _) => pick(w, path))
            {
                ToolTipText = path ?? w.ProcessName,
            });
        }
        menu.Enabled = idle && menu.DropDownItems.Count > 0;
        return menu;
    }

    private void DeleteRegion(string name)
    {
        if (MessageBox.Show($"Delete the saved region \"{name}\"?", "MindAttic Capture", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        _controller.DeleteRegion(name);
    }

    private string StopText() => $"Stop Recording ({TrayFormats.Elapsed(_controller.Elapsed)})";

    /// <summary>
    /// Opens the area selector where the last one left off. Enter arms the area for the hotkeys; the toolbar's
    /// Record and Screenshot buttons capture it straight away.
    /// </summary>
    private async Task PickAreaAsync(AreaChoice? start = null)
    {
        var picked = await RegionOverlay.PickAsync(start ?? _controller.NextArea, _controller.Settings.Regions, _controller.SaveRegion);
        if (picked.Action == OverlayAction.Cancel) return;
        var target = _controller.AreaTarget(picked.Choice);
        switch (picked.Action)
        {
            case OverlayAction.Confirm:
                _controller.Arm(target);
                break;
            case OverlayAction.Record:
                // Let the compositor drop the overlay before the first frame is grabbed.
                await Task.Delay(150);
                await _controller.RecordAsync(target);
                break;
            case OverlayAction.Screenshot:
                await Task.Delay(150);
                await _controller.ScreenshotAsync(target);
                break;
        }
    }

    /// <summary>Audio recorded with program recordings: none, what you hear (default), or that plus the microphone.</summary>
    private ToolStripMenuItem AudioMenu()
    {
        var menu = new ToolStripMenuItem("Audio");
        foreach (var (mode, text) in new[] { (AudioMode.None, "No Audio"), (AudioMode.App, "App Audio (no microphone)"), (AudioMode.AppAndMic, "App Audio and Microphone") })
            menu.DropDownItems.Add(new ToolStripMenuItem(text, null, (_, _) => _controller.SetProgramAudio(mode))
            {
                Checked = _controller.Settings.ProgramAudio == mode,
                ToolTipText = "Recorded with Record From, MindAttic apps and Record on Next Start: lossless in the .mkv, AAC in the .mp4.",
            });
        return menu;
    }

    private void ShowBalloon(TrayNotification n)
    {
        _balloonOpens = n.ClickOpens;
        var icon = n.Level switch
        {
            TrayNotificationLevel.Error => ToolTipIcon.Error,
            TrayNotificationLevel.Warning => ToolTipIcon.Warning,
            _ => ToolTipIcon.Info,
        };
        // Windows ignores the timeout (its own notification setting decides) and cuts balloon text at 255 characters.
        _icon.ShowBalloonTip(8000, n.Title, n.Text.Length > 255 ? n.Text[..252] + "..." : n.Text, icon);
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

    private void ShowState()
    {
        ShowBorder();
        switch (_controller.State)
        {
            case RecorderState.Recording:
                _icon.Icon = TrayIcons.Recording;
                _icon.Text = Truncate($"Recording {TrayFormats.Elapsed(_controller.Elapsed)} - {_controller.RecordingLabel} (click or {_controller.Settings.RecordHotkey} to stop)");
                break;
            case RecorderState.Starting or RecorderState.Stopping:
                _icon.Icon = TrayIcons.Busy;
                _icon.Text = _controller.State == RecorderState.Starting ? "MindAttic Capture - starting..." : "MindAttic Capture - saving...";
                break;
            default:
                _icon.Icon = TrayIcons.Idle;
                var watching = _controller.Settings.Apps.Count(a => a.Watching);
                _icon.Text = Truncate($"MindAttic Capture - {_controller.Settings.RecordHotkey} records {_controller.Armed.Label}"
                    + (_controller.Settings.RecordMindAtticApps ? "; MindAttic apps record on start" : "")
                    + (watching > 0 ? $"; {watching} app(s) record on start" : ""));
                break;
        }
    }

    private static string Truncate(string text) => text.Length <= 127 ? text : text[..127];

    /// <summary>A border around the area while one is being recorded.</summary>
    private void ShowBorder()
    {
        if (_controller.RecordingArea is { } area)
        {
            if (_border is not null) return;
            _border = new RecordingBorder(area);
            _border.Show();
            return;
        }
        _border?.Close();
        _border = null;
    }

    private async Task ExitAsync()
    {
        await _controller.ExitAsync();
        _icon.Visible = false;
        _icon.Dispose();
        ExitThread();
    }
}
