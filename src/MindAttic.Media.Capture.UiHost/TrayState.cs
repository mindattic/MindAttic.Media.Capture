using MindAttic.Components.Electron.Host;
using MindAttic.Media.Capture.Tray;
using MindAttic.Media.Capture.Windows;

namespace MindAttic.Media.Capture.UiHost;

/// <summary>A rectangle in physical pixels on the virtual desktop.</summary>
internal sealed record BoundsSlice(int X, int Y, int Width, int Height)
{
    public static BoundsSlice Of(PixelRect r) => new(r.X, r.Y, r.Width, r.Height);
}

/// <summary>The <c>capture.recorder</c> path.</summary>
/// <param name="ElapsedSeconds">0 when nothing is recorded.</param>
/// <param name="Label">What is being recorded; null when nothing is.</param>
/// <param name="Area">The screen area being recorded, for a border around it; null when idle or recording a screen or window.</param>
internal sealed record RecorderSlice(RecorderState State, long ElapsedSeconds, string? Label, BoundsSlice? Area);

/// <summary>The <c>capture.armed</c> path: what the hotkeys capture.</summary>
internal sealed record ArmedSlice(string Label);

/// <summary>One of the <c>capture.monitors</c> path; its first is index 0, "Screen 1".</summary>
internal sealed record MonitorSlice(int Index, bool Primary, BoundsSlice Bounds);

/// <summary>One of the <c>capture.regions</c> path, known by its name.</summary>
internal sealed record RegionSlice(string Name, string Ratio, BoundsSlice Bounds);

/// <summary>One of the <c>capture.apps</c> path: a program recorded when it starts, known by its exe's path.</summary>
internal sealed record AppSlice(string Path, string Name, bool NextStart, bool EveryStart);

/// <param name="Keys">E.g. "Ctrl+Alt+Shift+R"; empty when it is off.</param>
/// <param name="Problem">Why it isn't bound; null when it is, or is off.</param>
internal sealed record HotkeySlice(TrayHotkey Action, string Keys, string? Problem);

/// <summary>The <c>capture.hotkeys</c> path.</summary>
/// <param name="RefusedSave">Why the last change saved in Vault was refused, the hotkeys listed staying in use; else null.</param>
internal sealed record HotkeysSlice(IReadOnlyList<HotkeySlice> Keys, string? RefusedSave);

/// <summary>The <c>capture.lastCapture</c> path; null with none, or once the file is gone. The host opens it, so its folder isn't sent.</summary>
internal sealed record LastCaptureSlice(string FileName);

/// <summary>The <c>capture.settings</c> path: the settings the recorder's own menu shows. The rest are Vault's to show.</summary>
/// <param name="MindAtticFolders">The folders whose programs <paramref name="RecordMindAtticApps"/> records on start.</param>
internal sealed record SettingsSlice(VideoFormat DefaultVideo, ImageFormat DefaultImage, AudioMode ProgramAudio, bool RecordMindAtticApps,
    IReadOnlyList<string> MindAtticFolders);

/// <summary>
/// The controller as the host's state, a path each. Any change publishes them all once the work that made it is done; the state
/// store compares each with what it holds and sends clients a patch of the difference, or nothing. Used on the
/// <see cref="CaptureThread"/>.
/// </summary>
internal sealed class TrayState
{
    public const string Recorder = "capture.recorder", Armed = "capture.armed", Monitors = "capture.monitors", Regions = "capture.regions",
        Apps = "capture.apps", Hotkeys = "capture.hotkeys", LastCapture = "capture.lastCapture", Settings = "capture.settings",
        Question = "capture.question";

    private readonly TrayController _controller;
    private readonly KeepPrompt _prompt;
    private readonly IElectronState _state;
    private readonly CaptureThread _thread;
    private bool _pending;

    public TrayState(TrayController controller, KeepPrompt prompt, IElectronState state, CaptureThread thread)
    {
        (_controller, _prompt, _state, _thread) = (controller, prompt, state, thread);
        controller.StateChanged += Changed; // once a second while recording, too
        prompt.Changed += Changed;
    }

    private void Changed()
    {
        if (_pending) return;
        _pending = true;
        _thread.Post(() =>
        {
            _pending = false;
            Publish();
        });
    }

    public void Publish()
    {
        var c = _controller;
        var settings = c.Settings;
        var active = c.State is RecorderState.Recording or RecorderState.Stopping;
        _state.Set(Recorder, new RecorderSlice(c.State, active ? (long)c.Elapsed.TotalSeconds : 0, active ? c.RecordingLabel : null,
            c.RecordingArea is { } area ? BoundsSlice.Of(area) : null));
        _state.Set(Armed, new ArmedSlice(c.Armed.Label));
        _state.Set(Monitors, Desktop.GetMonitors().Select(m => new MonitorSlice(m.Index, m.IsPrimary, BoundsSlice.Of(m.Bounds))).ToList());
        _state.Set(Regions, settings.Regions.Select(r => new RegionSlice(r.Name, r.Ratio, BoundsSlice.Of(r.Rect))).ToList());
        _state.Set(Apps, settings.Apps.Select(a => new AppSlice(a.Path, a.Name, a.Armed, a.Always)).ToList());
        _state.Set(Hotkeys, new HotkeysSlice(
            settings.Hotkeys().Select(h => new HotkeySlice(h.Action, h.Keys, c.HotkeyProblems.GetValueOrDefault(h.Action))).ToList(),
            c.RefusedHotkeySave));
        _state.Set(LastCapture, c.LastCapture is { } file ? new LastCaptureSlice(Path.GetFileName(file)) : null);
        _state.Set(Settings, new SettingsSlice(settings.DefaultVideo, settings.DefaultImage, settings.ProgramAudio, settings.RecordMindAtticApps,
            c.MindAtticRoots.Select(Path.TrimEndingDirectorySeparator).ToList()));
        _state.Set(Question, _prompt.Current);
    }
}
