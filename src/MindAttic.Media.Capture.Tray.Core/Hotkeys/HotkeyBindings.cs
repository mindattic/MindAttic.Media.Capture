namespace MindAttic.Media.Capture.Tray;

/// <summary>
/// The recorder's hotkeys as they are bound now: which ones aren't and why, and the last change saved in Vault that was
/// refused. One thread drives it.
/// </summary>
internal sealed class HotkeyBindings : IDisposable
{
    private readonly HotkeyWindow _window = new();
    private readonly Dictionary<TrayHotkey, string> _problems = [];

    /// <summary>Raised on the hotkey window's thread; see <see cref="HotkeyWindow.Pressed"/>.</summary>
    public event Action<TrayHotkey>? Pressed
    {
        add => _window.Pressed += value;
        remove => _window.Pressed -= value;
    }

    /// <summary>Why each hotkey that should be bound isn't (another app holds it, or it doesn't parse).</summary>
    public IReadOnlyDictionary<TrayHotkey, string> Problems => _problems;

    /// <summary>A hotkey change saved in Vault that was refused, so the previous hotkeys are still in use; null once one applies.</summary>
    public string? RefusedSave { get; private set; }

    /// <summary>Binds every hotkey; null when all of them worked, else why not, one line each.</summary>
    public string? Register(IReadOnlyList<(TrayHotkey Action, string Keys)> hotkeys)
    {
        _problems.Clear();
        foreach (var (action, keys) in hotkeys)
            if (_window.Register(action, keys) is { } problem) _problems[action] = problem;
        return _problems.Count > 0 ? string.Join(Environment.NewLine, _problems.Values) : null;
    }

    /// <summary>
    /// Puts a saved change into effect. Null when <paramref name="next"/> is bound; else why it was refused, with
    /// <paramref name="current"/> bound again and <see cref="RefusedSave"/> set.
    /// </summary>
    public string? Apply(IReadOnlyList<(TrayHotkey Action, string Keys)> current, IReadOnlyList<(TrayHotkey Action, string Keys)> next)
    {
        Register(next);
        // Only a binding this save changed can refuse it: one that was already unbound (another app holds it)
        // must not veto an unrelated, valid change.
        var refused = next.Where(h => current.First(c => c.Action == h.Action).Keys != h.Keys && _problems.ContainsKey(h.Action))
            .Select(h => _problems[h.Action]).ToList();
        if (refused.Count == 0)
        {
            RefusedSave = null;
            return null;
        }
        Register(current);
        RefusedSave = string.Join(" ", refused);
        return string.Join(Environment.NewLine, refused);
    }

    public void Dispose() => _window.Dispose();
}
