using System.Diagnostics;
using System.Runtime.InteropServices;
using MindAttic.Media.Capture.Windows;

namespace MindAttic.Media.Capture.Tray;

// Program recordings: which apps record on start, and following a recorded program across its windows and sizes.
internal sealed partial class TrayController
{
    // The started app being recorded; its exit stops the recording.
    private Process? _recordingApp;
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

    /// <summary>Every running program with a window: its largest window and its exe's path (null when unreadable), sorted by exe name.</summary>
    public static IReadOnlyList<(WindowInfo Window, string? Path)> Programs(IReadOnlyList<WindowInfo> windows) =>
        windows.Where(w => w.Bounds.Width >= 100 && w.Bounds.Height >= 100)
            .GroupBy(w => w.ProcessId)
            .Select(g => g.OrderByDescending(w => w.Bounds.Area).First())
            .Select(w => (Window: w, Path: AppWatcher.ExePath(w.ProcessId)))
            .GroupBy(x => x.Path ?? x.Window.ProcessName, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.Window.Bounds.Area).First())
            .OrderBy(x => x.Path is { } p ? Path.GetFileName(p) : x.Window.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>The programs of <paramref name="windows"/> that aren't registered to record on start yet.</summary>
    public IReadOnlyList<(WindowInfo Window, string Path)> AddablePrograms(IReadOnlyList<WindowInfo> windows) =>
        windows.Select(w => (Window: w, Path: AppWatcher.ExePath(w.ProcessId)!))
            .Where(x => x.Path is not null && FindApp(x.Path) is null)
            .DistinctBy(x => x.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>Registers the program when it isn't yet and records its next start.</summary>
    public void ArmApp(string exePath)
    {
        var app = _settings.App(exePath);
        app.Armed = true;
        SaveApps();
        Notify($"Ready: {app.Name}", "Records it the next time it starts: lossless, then an MP4 at the same size when you stop it from the tray or the app exits.");
    }

    /// <summary>Turns recording the registered app's next start on or off; false when it isn't registered.</summary>
    public bool ToggleNextStart(string exePath) => ChangeApp(exePath, app => app.Armed = !app.Armed);

    /// <summary>Turns recording every start of the registered app on or off; false when it isn't registered.</summary>
    public bool ToggleAlways(string exePath) => ChangeApp(exePath, app => app.Always = !app.Always);

    /// <summary>Unregisters the app; false when it isn't registered.</summary>
    public bool RemoveApp(string exePath) => ChangeApp(exePath, app => _settings.Apps.Remove(app));

    /// <summary>Turns recording every MindAttic app on start on or off.</summary>
    public void ToggleMindAtticApps()
    {
        _settings.RecordMindAtticApps = !_settings.RecordMindAtticApps;
        SaveApps();
    }

    private WatchedApp? FindApp(string exePath) => _settings.Apps.FirstOrDefault(a => a.Is(exePath));

    private bool ChangeApp(string exePath, Action<WatchedApp> change)
    {
        if (FindApp(exePath) is not { } app) return false;
        change(app);
        SaveApps();
        return true;
    }

    private void SaveApps()
    {
        _store.Save(_settings);
        _watcher.Refresh();
        RaiseStateChanged();
    }

    // Once a second while recording.
    private void CheckProgram()
    {
        if (_recordingApp is { HasExited: true }) _ = StopAsync();
        else if (_session is { } session && !_following) CheckProgramWindow(session);
    }

    /// <summary>
    /// A registered app, or any MindAttic app (M.CAPT-T362), started and showed its window: records that window
    /// lossless at its own size with audio (the MP4 is exported from it on stop), then asks whether to keep it.
    /// A one-shot arm is used up once the recording has started.
    /// </summary>
    private async Task OnAppStartedAsync(string path, int pid, WindowInfo window)
    {
        var app = FindApp(path) is { Watching: true } registered ? registered : null;
        if (app is null && !(_settings.RecordMindAtticApps && _mindAttic.Matches(path))) return;
        // A TourGroup (agp tourgroup play) records the apps it starts itself, one capture per entry (M.CAPT-T365).
        if (TourGroupRecording()) return;
        var name = ProgramName(path, window);
        var display = app?.Name ?? Display(name, window);
        if (State != RecorderState.Idle)
        {
            Notify($"{display} started", "Not recorded: another recording is running."
                + (app is not null ? " It stays set to record its next start." : ""), TrayNotificationLevel.Warning);
            return;
        }
        if ((await StartProgramAsync(name, display, pid, window, automatic: true)).Session is not { } session) return;
        // Looked up again: a settings save applied during the start replaces the registered apps.
        if (app is not null && FindApp(path) is { Armed: true } armed)
        {
            armed.Armed = false;
            SaveApps();
        }
        if (_settings.AskBeforeRecording) await AskToKeepAsync(session, window.Bounds);
        else Notify($"Recording {display}", KeepHint);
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
    /// <returns>Null once it records; else why it doesn't.</returns>
    public async Task<CaptureFailure?> RecordProgramAsync(WindowInfo window, string? path)
    {
        if (State != RecorderState.Idle) return CaptureFailure.Busy;
        var name = ProgramName(path, window);
        var display = Display(name, window);
        if ((await StartProgramAsync(name, display, window.ProcessId, window, automatic: false)).Failure is { } failure) return failure;
        Notify($"Recording {display}", "Lossless with audio. If it changes resolution or opens a new window, the recording follows it. "
            + KeepHint);
        return null;
    }

    private const string KeepHint = "Right-click the tray icon: Stop saves it (lossless, then MP4), Dispose throws it away. It also stops when the app exits.";

    private static string ProgramName(string? path, WindowInfo window) =>
        window.ProcessName.Length > 0 ? window.ProcessName : path is not null ? Path.GetFileNameWithoutExtension(path) : "App";

    private static string Display(string name, WindowInfo window) =>
        window.Title.Length > 0 && window.Title != name ? $"{name} ({window.Title})" : name;

    /// <summary>Starts recording <paramref name="window"/> and follows its program; or why the recording didn't start.</summary>
    private async Task<(ProgramSession? Session, CaptureFailure? Failure)> StartProgramAsync(string name, string display, int pid, WindowInfo window, bool automatic)
    {
        var session = new ProgramSession(name, display, pid, window, automatic);
        var failure = await RecordAsync(ProgramTarget(session, window), arm: false);
        if (State != RecorderState.Recording)
            return (null, failure ?? new CaptureFailure(CaptureKind.Recording, "The recording ended as it started.", null));
        try
        {
            _recordingApp = Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
            _recordingApp = null;
        }
        _session = session;
        return (session, null);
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
            keep = await _askToKeep(new KeepQuestion(session.Name, _settings.PromptSeconds, near), closed.Token);
        }
        finally
        {
            session.Prompt = null;
        }
        if (!ReferenceEquals(_session, session)) return;
        if (keep)
        {
            Notify($"Recording {session.Name}", KeepHint);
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
            if (State != RecorderState.Recording) EndSession();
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

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint hwnd);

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
        Notify($"Joining {session.Name}", $"Making one MP4 from its {parts.Count} parts...");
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
            SetLastCapture(joined);
            Notify($"{session.Name}: one MP4", $"{parts.Count} parts joined into {Path.GetFileName(joined)}.", clickOpens: joined);
        }
        catch (CaptureException ex)
        {
            NotifyError("Joining the parts failed", $"{ex.Message} The parts are saved one by one.");
        }
    }
}
