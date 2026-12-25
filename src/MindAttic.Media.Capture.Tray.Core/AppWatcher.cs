using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using MindAttic.Media.Capture.Windows;

namespace MindAttic.Media.Capture.Tray;

/// <summary>
/// Watches for program starts: the registered apps set to record, and (M.CAPT-T362) every MindAttic app the
/// <c>autoRecord</c> test accepts. While either is on it polls every 1.5 s for new processes (no admin, no hooks),
/// reads each new one's full exe path once, then waits for the process's window (at least 100x100, the same window
/// seen on two polls so it has its real size) and raises <see cref="WindowReady"/>. Processes already running when
/// watching starts are not starts. The timer only posts each poll to the owner's thread, so everything here,
/// <see cref="WindowReady"/> included, runs on that one thread.
/// </summary>
internal sealed class AppWatcher : IDisposable
{
    private static readonly TimeSpan WindowTimeout = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(1500);

    private readonly Timer _timer;
    private bool _polling;
    // 1 while a poll is posted but not yet run, so a busy owner doesn't collect a backlog of them.
    private int _posted;
    private readonly Func<IReadOnlyList<WatchedApp>> _apps;
    private readonly Func<string, bool> _autoRecord;
    private readonly Func<bool> _autoRecordOn;
    // Every process id seen since watching started; only ids that appear later are starts.
    private readonly HashSet<int> _seen = [];
    private readonly Dictionary<int, Pending> _pending = [];
    private bool _primed;

    private sealed class Pending(string path)
    {
        public string Path { get; } = path;
        public Stopwatch Since { get; } = Stopwatch.StartNew();
        public nint Window { get; set; }
    }

    /// <summary>A watched app started and its window is up: exe path, process id, window.</summary>
    public event Action<string, int, WindowInfo>? WindowReady;

    /// <param name="apps">The registered apps; one that is <see cref="WatchedApp.Watching"/> is recorded on start.</param>
    /// <param name="autoRecordOn">Whether MindAttic apps are recorded on start at all.</param>
    /// <param name="autoRecord">Whether an exe path is a MindAttic app to record.</param>
    /// <param name="post">Queues work on the owner's thread, the one that constructs, refreshes and disposes this.</param>
    public AppWatcher(Func<IReadOnlyList<WatchedApp>> apps, Func<bool> autoRecordOn, Func<string, bool> autoRecord, Action<Action> post)
    {
        _apps = apps;
        _autoRecordOn = autoRecordOn;
        _autoRecord = autoRecord;
        _timer = new Timer(_ =>
        {
            if (Interlocked.Exchange(ref _posted, 1) == 0) post(PostedPoll);
        });
        Refresh();
    }

    private bool Needed => _autoRecordOn() || _apps().Any(a => a.Watching && a.Path.Length > 0);

    /// <summary>Call after the settings change: notes what is already running at once, and polls only while needed.</summary>
    public void Refresh()
    {
        if (!Needed)
        {
            StopPolling();
            _primed = false;
            _seen.Clear();
            _pending.Clear();
            return;
        }
        Poll();
        if (_polling) return;
        _polling = true;
        _timer.Change(PollInterval, PollInterval);
    }

    private void StopPolling()
    {
        _polling = false;
        _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    private void PostedPoll()
    {
        Volatile.Write(ref _posted, 0);
        // Watching may have stopped between the tick and this call.
        if (_polling) Poll();
    }

    private void Poll()
    {
        var watched = _apps().Where(a => a.Watching && a.Path.Length > 0).Select(a => a.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var auto = _autoRecordOn();
        var alive = new HashSet<int>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                alive.Add(p.Id);
                if (!_seen.Add(p.Id) || !_primed) continue;
                if (ExePath(p.Id) is { } path && (watched.Contains(path) || (auto && _autoRecord(path))))
                    _pending[p.Id] = new Pending(path);
            }
        }
        _primed = true;
        _seen.IntersectWith(alive);
        foreach (var pid in _pending.Keys.Where(pid => !alive.Contains(pid) || _pending[pid].Since.Elapsed > WindowTimeout).ToList())
            _pending.Remove(pid);
        if (_pending.Count == 0) return;

        var windows = Desktop.GetWindows();
        foreach (var (pid, pending) in _pending.ToList())
        {
            var window = windows.Where(w => w.ProcessId == pid && w.Bounds.Width >= 100 && w.Bounds.Height >= 100)
                .OrderByDescending(w => w.Bounds.Area).FirstOrDefault();
            if (window is null) continue;
            if (pending.Window != window.Hwnd)
            {
                pending.Window = window.Hwnd;
                continue;
            }
            _pending.Remove(pid);
            WindowReady?.Invoke(pending.Path, pid, window);
        }
    }

    /// <summary>The full path of <paramref name="pid"/>'s exe, or null when it can't be read (gone, or elevated).</summary>
    public static string? ExePath(int pid)
    {
        var handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (handle == 0) return null;
        try
        {
            var text = new StringBuilder(1024);
            var size = (uint)text.Capacity;
            return QueryFullProcessImageName(handle, 0, text, ref size) ? text.ToString(0, (int)size) : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    public void Dispose()
    {
        _polling = false;
        _timer.Dispose();
    }

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    private static extern bool QueryFullProcessImageName(nint process, uint flags, StringBuilder name, ref uint size);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);
}
