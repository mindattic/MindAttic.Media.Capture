using System.Text.Json;
using System.Text.Json.Serialization;
using MindAttic.Media.Capture.Windows;
using MindAttic.Vault.Paths;
using MindAttic.Vault.Settings;
using MindAttic.Vault.Settings.Manifest;

namespace MindAttic.Media.Capture.Tray;

/// <summary>A named area to record again without redrawing it, e.g. "YouTube Short".</summary>
internal sealed class SavedRegion
{
    [Setting("Name", Order = 1, Help = "Shown in Saved Regions.")]
    public string Name { get; set; } = "";

    [Setting("Left (px)", Order = 2, Help = "Physical pixels from the left of the virtual desktop.")]
    public int X { get; set; }

    [Setting("Top (px)", Order = 3)]
    public int Y { get; set; }

    [Setting("Width (px)", Order = 4)]
    [SettingRange(2, 16384)]
    public int Width { get; set; } = 1280;

    [Setting("Height (px)", Order = 5)]
    [SettingRange(2, 16384)]
    public int Height { get; set; } = 720;

    [Setting("Aspect ratio", Order = 6, Help = "Ratio the area keeps when resized, e.g. 9:16, 16:9 or Free.")]
    public string Ratio { get; set; } = AspectRatio.Free.Name;

    [Setting("Video files", Order = 7)]
    public VideoFormat Video { get; set; } = VideoFormat.LosslessAndMp4;

    [Setting("Screenshot format", Order = 8)]
    public ImageFormat Image { get; set; } = ImageFormat.Png;

    [JsonIgnore]
    public PixelRect Rect => new(X, Y, Width, Height);

    public AreaChoice ToChoice() => new(Rect, AspectRatio.Find(Ratio), Video, Image);

    public static SavedRegion From(string name, AreaChoice c) => new()
    {
        Name = name, X = c.Region.X, Y = c.Region.Y, Width = c.Region.Width, Height = c.Region.Height,
        Ratio = c.Ratio.Name, Video = c.Video, Image = c.Image,
    };
}

/// <summary>
/// A program the tray records when it starts, by its exe's full path: a Debug and a Release build are two apps.
/// Its window is recorded lossless at its own size and exported to MP4 at the same size when the recording stops.
/// </summary>
internal sealed class WatchedApp
{
    [Setting("Program", Order = 1, Help = "Full path of the .exe. A Debug and a Release build of the same app are separate entries.")]
    [PathPicker(PathKind.File)]
    public string Path { get; set; } = "";

    [Setting("Record its next start", Order = 2, Help = "Records it once, the next time it starts; cleared when that recording starts.")]
    public bool Armed { get; set; }

    [Setting("Record every start", Order = 3, Help = "Records it every time it starts.")]
    public bool Always { get; set; }

    [JsonIgnore]
    public bool Watching => Armed || Always;

    /// <summary>"SpaceGod.exe (Debug)": the file and its folder, so two builds of one app read apart.</summary>
    [JsonIgnore]
    public string Name =>
        System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(Path)) is { Length: > 0 } folder
            ? $"{System.IO.Path.GetFileName(Path)} ({folder})"
            : System.IO.Path.GetFileName(Path);

    public bool Is(string? exePath) => exePath is not null && string.Equals(Path, exePath, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The tray recorder's settings: a per-machine MindAttic Vault settings app in
/// <c>%LOCALAPPDATA%\MindAttic\Capture\settings.json</c>, edited in MindAttic.Vault.Desktop (tray Settings...).
/// The tray applies saved edits live. Imported once from the older <c>tray.json</c> beside it.
/// </summary>
[SettingsApp(AppId, "MindAttic.Capture", Local = true, Icon = "video",
    Description = "Tray recorder: hotkeys, where captures go, default formats, saved regions and apps recorded when they start.")]
internal sealed class TraySettings
{
    public const string AppId = "Capture";

    /// <summary>The pre-Vault settings file, imported once.</summary>
    public static string LegacyPath => Path.Combine(VaultPaths.LocalApp(AppId), "tray.json");

    // Enums as names keep the file readable and match the manifest's choice values.
    private static readonly JsonSerializerOptions StoreJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly JsonSerializerOptions LegacyJson = new() { Converters = { new JsonStringEnumConverter() } };

    /// <summary>Starts recording the armed target, or stops the recording in progress.</summary>
    [Setting("Start / stop recording the armed target", Group = "Hotkeys", Order = 1,
        Help = "Records the screen, app or area last chosen in the tray menu. Ctrl, Alt and/or Shift plus a key, e.g. "
            + "Ctrl+Alt+Shift+R. Empty turns the hotkey off. A key another app holds is refused (the tray's Hotkeys menu says so) and the previous one kept.")]
    public string RecordHotkey { get; set; } = "Ctrl+Alt+Shift+R";

    /// <summary>
    /// One hotkey for every app: starts a lossless (FFV1) recording of whichever window has focus when pressed
    /// (Unity, Unreal, a WPF app...), at that window's own resolution; pressing it again stops. Nothing records until it is pressed.
    /// </summary>
    [Setting("Start / stop recording the focused window", Group = "Hotkeys", Order = 2,
        Help = "Records whichever app has focus, lossless at its own size; press again to stop. Empty turns it off.")]
    public string FocusedRecordHotkey { get; set; } = "Ctrl+Alt+Shift+F";

    /// <summary>Takes a screenshot of the armed target.</summary>
    [Setting("Screenshot the armed target", Group = "Hotkeys", Order = 3, Help = "Takes a screenshot of the armed target, e.g. Ctrl+Alt+Shift+S. Empty turns it off.")]
    public string ScreenshotHotkey { get; set; } = "Ctrl+Alt+Shift+S";

    /// <summary>Where captures go; empty uses capture.json's outputRoot or the engine default (R:\MindAttic\Media\Capture).</summary>
    [Setting("Save captures to", Group = "Output", Order = 1,
        Help = "Folder for recordings and screenshots. Empty uses capture.json's outputRoot, or R:\\MindAttic\\Media\\Capture.")]
    [PathPicker(PathKind.Folder)]
    public string? OutputRoot { get; set; }

    /// <summary>Files written for screen and app recordings and for a fresh area selection.</summary>
    [Setting("Video files", Group = "Output", Order = 2, Help = "What screen, app and new-area recordings write.")]
    public VideoFormat DefaultVideo { get; set; } = VideoFormat.LosslessAndMp4;

    [Setting("Screenshot format", Group = "Output", Order = 3)]
    public ImageFormat DefaultImage { get; set; } = ImageFormat.Png;

    [Setting("Start with Windows", Group = "Startup", Order = 1, Help = "Start the tray recorder when you sign in.")]
    public bool StartWithWindows { get; set; }

    [Setting("Saved regions", Group = "Regions", Order = 1, Help = "Areas to record again without redrawing them.")]
    [SettingCollection(ItemName = "region", ItemLabel = nameof(SavedRegion.Name))]
    public List<SavedRegion> Regions { get; set; } = [];

    [Setting("Record when they start", Group = "Apps", Order = 1,
        Help = "Programs the tray watches; one set to record is recorded lossless when its window appears, and exported to MP4 at the same size when it stops. Set them up from the tray's Record on Next Start menu.")]
    [SettingCollection(ItemName = "app", ItemLabel = nameof(WatchedApp.Path))]
    public List<WatchedApp> Apps { get; set; } = [];

    /// <summary>Records every MindAttic app (Unity or Unreal game, or program) when it starts (M.CAPT-T362).</summary>
    [Setting("Record every MindAttic app", Group = "MindAttic apps", Order = 1,
        Help = "Records any program started from the Release folder (R:\\Apps) or the workspace when its window appears: lossless, "
            + "then an MP4 when it stops. Only one recording runs at a time.")]
    public bool RecordMindAtticApps { get; set; } = true;

    [Setting("Ask before keeping a recording", Group = "MindAttic apps", Order = 2,
        Help = "Shows 'Do you want to start recording?' as an app's recording starts. It is already recording: Yes or the "
            + "countdown keeps it, No discards it. Also applies to Record on Next Start apps.")]
    public bool AskBeforeRecording { get; set; } = true;

    [Setting("Prompt countdown (seconds)", Group = "MindAttic apps", Order = 3, Help = "How long the prompt waits before answering Yes.")]
    [SettingRange(1, 120)]
    public int PromptSeconds { get; set; } = 5;

    [Setting("MindAttic folders", Group = "MindAttic apps", Order = 4,
        Help = "Folders whose programs count as MindAttic apps, separated by ';'. Empty uses the Release folder and the workspace "
            + "chosen at setup (setup.json).")]
    public string? MindAtticFolders { get; set; }

    [Setting("Never record", Group = "MindAttic apps", Order = 5,
        Help = "Exe names or folder names (e.g. a repo folder) never recorded on start, separated by ';'; '*' matches anything. "
            + "Defaults to the always-on MindAttic tools.")]
    public string? ExcludedApps { get; set; } = MindAtticApps.DefaultExclusions;

    /// <summary>Audio recorded with Record From, MindAttic app and Record on Next Start recordings (M.CAPT-T363).</summary>
    [Setting("Audio with program recordings", Group = "Programs", Order = 1,
        Help = "Sound recorded with a program's video (Record From, MindAttic apps, Record on Next Start), lossless FLAC in "
            + "the .mkv and AAC in the .mp4. App is everything you hear (the system mix); App and mic adds the default microphone.")]
    public AudioMode ProgramAudio { get; set; } = AudioMode.App;

    [Setting("Stop without a window after (seconds)", Group = "Electron app", Order = 1,
        Help = "How long the Electron app's recorder keeps running once no window is connected to it. It saves any recording first. "
            + "Applies the next time it starts.")]
    [SettingRange(10, 3600)]
    public int UiHostIdleExitSeconds { get; set; } = 60;

    [Setting("Check monitors every (seconds)", Group = "Electron app", Order = 2,
        Help = "How often the Electron app looks for a monitor added or removed, and whether the last capture's file is still there.")]
    [SettingRange(1, 3600)]
    public int UiHostRefreshSeconds { get; set; } = 5;

    /// <summary>The registered app for <paramref name="exePath"/>, added when it isn't one yet.</summary>
    public WatchedApp App(string exePath)
    {
        var full = System.IO.Path.GetFullPath(exePath);
        if (Apps.FirstOrDefault(a => a.Is(full)) is { } app) return app;
        app = new WatchedApp { Path = full };
        Apps.Add(app);
        return app;
    }

    /// <summary>The Vault store (camelCase, enum names) in the app's per-machine folder.</summary>
    public static JsonSettingsStore<TraySettings> CreateStore(string? directory = null) =>
        new(directory ?? VaultPaths.LocalApp(AppId), JsonSettingsStore<TraySettings>.DefaultFileName, StoreJson);

    /// <summary>This machine's settings, with its primary monitor for a first run; see <see cref="Load"/>.</summary>
    /// <param name="startupExe">The exe Start with Windows starts, or null for whichever is registered.</param>
    public static TraySettings LoadHere(string? startupExe, JsonSettingsStore<TraySettings>? store = null)
    {
        var primary = Desktop.GetMonitors().FirstOrDefault(m => m.IsPrimary)?.Bounds ?? new PixelRect(0, 0, 1920, 1080);
        return Load(primary, () => StartupRegistration.IsEnabled(startupExe), store);
    }

    /// <summary>
    /// The settings. First run: today's <c>tray.json</c> (and the registry's start-with-Windows) are imported;
    /// with neither, a "YouTube Short" frame on <paramref name="primaryMonitor"/>. Writes the manifest Vault renders.
    /// </summary>
    /// <param name="startWithWindows">Whether the tray's exe starts with Windows now (<see cref="StartupRegistration.IsEnabled"/>); read on first run only.</param>
    public static TraySettings Load(PixelRect primaryMonitor, Func<bool> startWithWindows,
        JsonSettingsStore<TraySettings>? store = null, string? legacyPath = null)
    {
        store ??= CreateStore();
        if (!store.Exists())
        {
            var seeded = ReadLegacy(legacyPath ?? LegacyPath) ?? Defaults(primaryMonitor);
            seeded.StartWithWindows = startWithWindows();
            store.Save(seeded);
        }
        return store.LoadOrSeed();
    }

    private static TraySettings? ReadLegacy(string path)
    {
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<TraySettings>(File.ReadAllText(path), LegacyJson); }
        catch (JsonException) { return null; }
    }

    /// <summary>First run: a "YouTube Short" 9:16 frame, 80% of the primary monitor's height, centred on it.</summary>
    public static TraySettings Defaults(PixelRect primary)
    {
        var height = (int)(primary.Height * 0.8) & ~1;
        var width = (int)(height * 9.0 / 16) & ~1;
        var shortFrame = new PixelRect(primary.X + (primary.Width - width) / 2, primary.Y + (primary.Height - height) / 2, width, height);
        return new TraySettings
        {
            Regions = [SavedRegion.From("YouTube Short", new AreaChoice(shortFrame, AspectRatio.Find("9:16"), VideoFormat.LosslessAndMp4, ImageFormat.Png))],
        };
    }

    /// <summary>Adds <paramref name="region"/>, replacing one with the same name (ignoring case).</summary>
    public void Upsert(SavedRegion region)
    {
        var i = Regions.FindIndex(r => string.Equals(r.Name, region.Name, StringComparison.OrdinalIgnoreCase));
        if (i >= 0) Regions[i] = region;
        else Regions.Add(region);
    }

    public void Remove(string name) => Regions.RemoveAll(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The output folder a recording uses: this setting when set, else whatever capture.json chose.</summary>
    public void ApplyTo(CaptureOptions options)
    {
        if (!string.IsNullOrWhiteSpace(OutputRoot)) options.OutputRoot = OutputRoot;
    }

    /// <summary>A fresh area selection's formats.</summary>
    public AreaChoice NewArea() => new(default, AspectRatio.Free, DefaultVideo, DefaultImage);

    /// <summary>The hotkeys the tray registers, by action.</summary>
    public IReadOnlyList<(TrayHotkey Action, string Keys)> Hotkeys() =>
        [(TrayHotkey.Record, RecordHotkey), (TrayHotkey.Screenshot, ScreenshotHotkey), (TrayHotkey.RecordFocused, FocusedRecordHotkey)];
}
