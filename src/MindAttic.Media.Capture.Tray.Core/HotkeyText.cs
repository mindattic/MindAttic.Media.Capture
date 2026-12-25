namespace MindAttic.Media.Capture.Tray;

/// <summary>Turns a key press into the hotkey text <see cref="Windows.GlobalHotkeys.TryParse"/> reads ("Ctrl+Alt+Shift+R").</summary>
internal static class HotkeyText
{
    // RegisterHotKey's modifier flags, the ones TryParse returns.
    public const uint Alt = 1, Ctrl = 2, Shift = 4, Win = 8;

    /// <summary>The hotkey for virtual key <paramref name="vk"/>, or null for a lone modifier or a key hotkeys can't use.</summary>
    public static string? From(uint modifiers, uint vk)
    {
        var key = Name(vk);
        if (key is null) return null;
        var parts = new List<string>();
        if ((modifiers & Ctrl) != 0) parts.Add("Ctrl");
        if ((modifiers & Alt) != 0) parts.Add("Alt");
        if ((modifiers & Shift) != 0) parts.Add("Shift");
        if ((modifiers & Win) != 0) parts.Add("Win");
        parts.Add(key);
        return string.Join("+", parts);
    }

    private static string? Name(uint vk) => vk switch
    {
        (>= 'A' and <= 'Z') or (>= '0' and <= '9') => ((char)vk).ToString(),
        >= 0x70 and <= 0x87 => $"F{vk - 0x70 + 1}",
        0x2C => "PrintScreen",
        0x13 => "Pause",
        0x91 => "ScrollLock",
        0x2D => "Insert",
        0x24 => "Home",
        0x23 => "End",
        0x21 => "PageUp",
        0x22 => "PageDown",
        0x20 => "Space",
        _ => null,
    };
}
