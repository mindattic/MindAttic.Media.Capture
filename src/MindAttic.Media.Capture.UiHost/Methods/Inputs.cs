using MindAttic.Media.Capture.Tray;
using MindAttic.Media.Capture.UiHost.Contract;
using MindAttic.Media.Capture.Windows;

namespace MindAttic.Media.Capture.UiHost.Methods;

// What a client sent, checked and turned into the recorder's own types.
internal sealed partial class CaptureMethods
{
    private const int MaxSide = 16384;
    private const int MaxName = 100;

    /// <summary>The recorder's enum value of the same name.</summary>
    private static T Value<T>(Enum sent, string field) where T : struct, Enum =>
        Enum.IsDefined(sent.GetType(), sent) ? sent.As<T>() : throw Invalid(field, "is not one of its values");

    private static ArmedTarget Target(TrayController c, TargetParams target) => target.Kind switch
    {
        TargetKindName.Armed => c.Armed,
        TargetKindName.Screen => Screen(c, target.Screen ?? throw Missing("target.screen")),
        TargetKindName.Window => c.AppTarget(Window(target.Window ?? throw Missing("target.window"))),
        TargetKindName.Region => Region(c, target.Region ?? throw Missing("target.region")),
        TargetKindName.Area => c.AreaTarget(Area(target.Area ?? throw Missing("target.area"), "target.area")),
        _ => throw Invalid("target.kind", "is not one of its values"),
    };

    private static Exception Missing(string field) => Invalid(field, "is required for this kind of target");

    private static ArmedTarget Screen(TrayController c, long index) =>
        Desktop.GetMonitors().FirstOrDefault(m => m.Index == index) is { } monitor
            ? c.ScreenTarget(monitor.Index)
            : throw NotFound($"There is no screen {index}.");

    private static ArmedTarget Region(TrayController c, string name) => c.RegionTarget(SavedRegion(c, name));

    private static SavedRegion SavedRegion(TrayController c, string name) =>
        c.Settings.Regions.FirstOrDefault(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase))
        ?? throw NotFound($"There is no saved region \"{name}\".");

    private static WatchedApp App(TrayController c, string path) =>
        c.Settings.Apps.FirstOrDefault(a => a.Is(path)) ?? throw NotFound($"{path} is not in Record on Next Start.");

    /// <summary>A window's handle with its process, so a handle Windows gives to another program's window names nothing.</summary>
    private static string WindowId(WindowInfo w) => $"{w.Hwnd:x}-{w.ProcessId:x}";

    private static WindowInfo Window(string id) =>
        AppWindowList.Get().FirstOrDefault(w => WindowId(w) == id) ?? throw NotFound("That window is no longer open.");

    private static AreaChoice Area(AreaSlice area, string field)
    {
        var (x, y, width, height) = area.Bounds;
        // Windows keeps the virtual desktop inside 16-bit coordinates.
        if (x is < short.MinValue or > short.MaxValue || y is < short.MinValue or > short.MaxValue)
            throw Invalid($"{field}.bounds", "is off the desktop");
        if (width is < RegionMath.MinSide or > MaxSide || height is < RegionMath.MinSide or > MaxSide)
            throw Invalid($"{field}.bounds", $"must be {RegionMath.MinSide} to {MaxSide} pixels wide and high");
        var ratio = AspectRatio.All.FirstOrDefault(r => r.Name == area.Ratio) ?? throw Invalid($"{field}.ratio", "is not one of its values");
        return new AreaChoice(new PixelRect((int)x, (int)y, (int)width, (int)height), ratio,
            Value<VideoFormat>(area.Video, $"{field}.video"), Value<ImageFormat>(area.Image, $"{field}.image"));
    }

    private static string RegionName(string name)
    {
        name = name.Trim();
        if (name.Length is 0 or > MaxName || name.Any(char.IsControl)) throw Invalid("name", $"must be 1 to {MaxName} characters on one line");
        return name;
    }

    /// <summary>An .exe that exists on a drive. A network path is refused unlooked at: only checking one signs in to its server.</summary>
    private static string Program(string path)
    {
        if (!IsDrivePath(path) || path.Any(char.IsControl)) throw Invalid("path", "must be a full path on a drive, such as C:\\Apps\\App.exe");
        path = Path.GetFullPath(path);
        if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) throw Invalid("path", "must be an .exe");
        return File.Exists(path) ? path : throw NotFound($"There is no program {path}.");
    }

    private static bool IsDrivePath(string path) =>
        path is { Length: > 3 } && char.IsAsciiLetter(path[0]) && path[1] == ':' && (path[2] is '\\' or '/');
}
