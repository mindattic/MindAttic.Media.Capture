using Microsoft.Win32;

namespace MindAttic.Media.Capture.Tray;

/// <summary>Start with Windows: a per-user Run entry pointing at the tray's exe, given by its full path.</summary>
internal static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "MindAttic Capture Tray";

    /// <summary>Whether <paramref name="exePath"/> starts with Windows; null asks whether any exe is registered.</summary>
    public static bool IsEnabled(string? exePath)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) is string command && (exePath is null || command.Contains(exePath, StringComparison.OrdinalIgnoreCase));
    }

    public static void Set(string exePath, bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue(ValueName, $"\"{exePath}\"");
        else key.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}
