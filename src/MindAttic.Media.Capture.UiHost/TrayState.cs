using MindAttic.Components.Electron.Host;
using MindAttic.Media.Capture.Tray;
using MindAttic.Media.Capture.UiHost.Contract;
using MindAttic.Media.Capture.Windows;

namespace MindAttic.Media.Capture.UiHost;

/// <summary>The recorder's own types as the contract's (contract/Generated).</summary>
internal static class Slices
{
    /// <summary>The contract's enum value of the same name; throws when the contract lacks it.</summary>
    public static T As<T>(this Enum value) where T : struct, Enum => Enum.Parse<T>(value.ToString());

    public static BoundsSlice Bounds(PixelRect r) => new(r.X, r.Y, r.Width, r.Height);

    public static AreaSlice Area(AreaChoice a) => new(Bounds(a.Region), a.Ratio.Name, a.Video.As<VideoFormatName>(), a.Image.As<ImageFormatName>());

    /// <summary>File names only: the host opens a capture itself, so its folder isn't sent.</summary>
    public static SavedCapture Saved(CaptureResult r) => new(r.Files.Select(f => Path.GetFileName(f)).ToList(), r.Duration.TotalSeconds);
}

/// <summary>
/// The controller as the host's state, a path each. Any change publishes them all once the work that made it is done; the state
/// store compares each with what it holds and sends clients a patch of the difference, or nothing. Used on the
/// <see cref="CaptureThread"/>.
/// </summary>
internal sealed class TrayState
{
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
        _state.Set(CaptureStatePaths.Recorder, new RecorderSlice(c.State.As<RecorderStateName>(), active ? (long)c.Elapsed.TotalSeconds : 0, active ? c.RecordingLabel : null,
            c.RecordingArea is { } area ? Slices.Bounds(area) : null));
        _state.Set(CaptureStatePaths.Armed, new ArmedSlice(c.Armed.Label));
        _state.Set(CaptureStatePaths.Monitors, Desktop.GetMonitors().Select(m => new MonitorSlice(m.Index, m.IsPrimary, Slices.Bounds(m.Bounds))).ToList());
        _state.Set(CaptureStatePaths.Regions, settings.Regions.Select(r => new RegionSlice(r.Name, Slices.Area(r.ToChoice()))).ToList());
        _state.Set(CaptureStatePaths.Apps, settings.Apps.Select(a => new AppSlice(a.Path, a.Name, a.Armed, a.Always)).ToList());
        _state.Set(CaptureStatePaths.Hotkeys, new HotkeysSlice(
            settings.Hotkeys().Select(h => new HotkeySlice(h.Action.As<HotkeyName>(), h.Keys, c.HotkeyProblems.GetValueOrDefault(h.Action))).ToList(),
            c.RefusedHotkeySave));
        _state.Set(CaptureStatePaths.LastCapture, c.LastCapture is { } file ? new LastCaptureSlice(Path.GetFileName(file)) : null);
        _state.Set(CaptureStatePaths.Settings, new SettingsSlice(settings.DefaultVideo.As<VideoFormatName>(),
            settings.DefaultImage.As<ImageFormatName>(), settings.ProgramAudio.As<AudioModeName>(), settings.RecordMindAtticApps,
            c.MindAtticRoots.Select(Path.TrimEndingDirectorySeparator).ToList()));
        _state.Set(CaptureStatePaths.Question, _prompt.Current);
    }
}
