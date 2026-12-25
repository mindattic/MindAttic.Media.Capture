using System.Diagnostics;

namespace MindAttic.Media.Capture.Tray;

/// <summary>Opens saved captures and their folders; both do nothing when the path is gone.</summary>
internal static class CaptureFiles
{
    /// <summary>Shows a file selected in Explorer, or opens a folder there.</summary>
    public static void Show(string path)
    {
        if (File.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        else if (Directory.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    /// <summary>Opens a file in its own program.</summary>
    public static void Open(string path)
    {
        if (File.Exists(path)) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }
}
