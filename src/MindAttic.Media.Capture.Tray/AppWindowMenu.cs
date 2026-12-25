using MindAttic.Media.Capture.Windows;

namespace MindAttic.Media.Capture.Tray;

/// <summary>How a window from <see cref="AppWindowList"/> looks in a WinForms menu.</summary>
internal static class AppWindowMenu
{
    public static string Text(WindowInfo w)
    {
        var title = w.Title.Length > 60 ? w.Title[..57] + "..." : w.Title;
        // '&' would turn the next letter into a menu mnemonic.
        return $"{title.Replace("&", "&&")}  ({w.ProcessName})";
    }

    /// <summary>The window's small icon, or null.</summary>
    public static Image? Icon(nint hwnd)
    {
        if (AppWindowList.IconPng(hwnd) is not { } png) return null;
        using var stream = new MemoryStream(png);
        using var decoded = Image.FromStream(stream);
        // A copy, because GDI+ needs a decoded image's stream open for as long as the image lives.
        return new Bitmap(decoded);
    }
}
