using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using MindAttic.Media.Capture.Windows;

namespace MindAttic.Media.Capture.Tray;

/// <summary>
/// Record toggles the armed target (Screen 1 until something else is recorded or armed); RecordFocused toggles a
/// lossless recording of whichever window has focus when it is pressed; Screenshot shoots the armed target.
/// </summary>
internal enum TrayHotkey { Record = 1, Screenshot = 2, RecordFocused = 3 }

/// <summary>
/// System-wide hotkeys on a message-only window with its own STA thread, so they need no UI framework or message loop
/// in the process that owns them. Any thread may call it.
/// </summary>
internal sealed class HotkeyWindow : IDisposable
{
    private const uint WM_HOTKEY = 0x0312;
    private const uint WM_RUN_WORK = 0x8000; // WM_APP
    private const uint MOD_NOREPEAT = 0x4000;
    private const nint HWND_MESSAGE = -3;

    private readonly Thread _thread;
    private readonly ConcurrentQueue<(Action Run, TaskCompletionSource Done)> _work = new();
    // Touched only on the window's thread.
    private readonly HashSet<int> _registered = [];
    private nint _hwnd;

    public HotkeyWindow()
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _thread = new Thread(() => Pump(ready)) { IsBackground = true, Name = "MindAttic.Capture tray hotkeys" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        ready.Task.GetAwaiter().GetResult();
    }

    /// <summary>Raised on the window's own thread: a handler posts to wherever it does its work and returns.</summary>
    public event Action<TrayHotkey>? Pressed;

    /// <summary>Binds <paramref name="key"/> (e.g. "Ctrl+Alt+Shift+R"); null when it worked, else why not.</summary>
    public string? Register(TrayHotkey hotkey, string key)
    {
        string? problem = null;
        Invoke(() => problem = RegisterCore(hotkey, key));
        return problem;
    }

    public void Unregister(TrayHotkey hotkey) => Invoke(() => UnregisterCore((int)hotkey));

    public void Dispose()
    {
        try
        {
            Invoke(() =>
            {
                foreach (var id in _registered.ToList()) UnregisterCore(id);
                DestroyWindow(_hwnd);
                PostQuitMessage(0);
            });
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        if (Thread.CurrentThread != _thread) _thread.Join(TimeSpan.FromSeconds(2));
    }

    private string? RegisterCore(TrayHotkey hotkey, string key)
    {
        UnregisterCore((int)hotkey);
        if (string.IsNullOrWhiteSpace(key)) return null;
        if (!GlobalHotkeys.TryParse(key, out var mods, out var vk)) return $"\"{key}\" is not a key this recorder understands.";
        if (!RegisterHotKey(_hwnd, (int)hotkey, mods | MOD_NOREPEAT, vk)) return $"{key} is already used by another app.";
        _registered.Add((int)hotkey);
        return null;
    }

    private void UnregisterCore(int id)
    {
        if (_registered.Remove(id)) UnregisterHotKey(_hwnd, id);
    }

    // Windows ties a hotkey to the thread that owns its window, so every call runs there.
    private void Invoke(Action run)
    {
        if (Thread.CurrentThread == _thread)
        {
            run();
            return;
        }
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _work.Enqueue((run, done));
        // Fails only once the window is destroyed.
        ObjectDisposedException.ThrowIf(!PostMessage(_hwnd, WM_RUN_WORK, 0, 0), this);
        done.Task.GetAwaiter().GetResult();
    }

    private void Pump(TaskCompletionSource ready)
    {
        // The system "Static" class will do: hotkeys and work are posted, so the loop below sees them before any window procedure.
        _hwnd = CreateWindowEx(0, "Static", null, 0, 0, 0, 0, 0, HWND_MESSAGE, 0, 0, 0);
        if (_hwnd == 0)
        {
            ready.SetException(new Win32Exception(Marshal.GetLastPInvokeError()));
            return;
        }
        ready.SetResult();
        while (GetMessage(out var msg, 0, 0, 0) > 0)
        {
            if (msg.message == WM_HOTKEY)
            {
                if (_registered.Contains((int)msg.wParam)) Pressed?.Invoke((TrayHotkey)(int)msg.wParam);
            }
            else if (msg.message == WM_RUN_WORK) RunWork();
            else DispatchMessage(in msg);
        }
        // Work queued as the window went away has nothing left to run on.
        while (_work.TryDequeue(out var late)) late.Done.SetException(new ObjectDisposedException(nameof(HotkeyWindow)));
    }

    private void RunWork()
    {
        if (!_work.TryDequeue(out var item)) return;
        try
        {
            item.Run();
            item.Done.SetResult();
        }
        catch (Exception ex)
        {
            item.Done.SetException(ex);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint hwnd;
        public uint message;
        public nint wParam;
        public nint lParam;
        public uint time;
        public int x, y;
    }

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(nint hwnd, int id);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint exStyle, string className, string? name, uint style, int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, nint hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern nint DispatchMessage(in MSG msg);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint hwnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int exitCode);
}
