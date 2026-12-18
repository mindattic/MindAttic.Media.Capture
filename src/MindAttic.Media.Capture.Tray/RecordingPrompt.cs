using MindAttic.Media.Capture.Windows;

namespace MindAttic.Media.Capture.Tray;

/// <summary>
/// "Do you want to start recording?" shown when an app's recording has just started on its own (M.CAPT-T362). The
/// recording is already running: Yes, or letting the countdown run out, keeps it; No throws it away. The window never
/// takes focus, so a game in front keeps its keyboard and mouse (and an exclusive-fullscreen one isn't minimised).
/// </summary>
internal sealed class RecordingPrompt : Form
{
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_TOPMOST = 0x00000008;

    private readonly TaskCompletionSource<bool> _answer = new();
    private readonly System.Windows.Forms.Timer _countdown = new() { Interval = 1000 };
    private readonly Button _yes;
    private int _left;

    private RecordingPrompt(string appLabel, int seconds, PixelRect? near)
    {
        _left = Math.Max(1, seconds);
        Text = "MindAttic Capture";
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Color.FromArgb(32, 32, 36);
        ForeColor = Color.White;
        Padding = new Padding(14);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;

        var layout = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Fill };
        layout.Controls.Add(new Label
        {
            Text = "Do you want to start recording?", AutoSize = true, Font = new Font(Font.FontFamily, 12f, FontStyle.Bold),
            Margin = new Padding(0, 0, 0, 4),
        });
        layout.Controls.Add(new Label
        {
            Text = $"{appLabel}\nAlready recording. No discards it and saves nothing.", AutoSize = true, MaximumSize = new Size(360, 0),
            ForeColor = Color.FromArgb(200, 200, 205), Margin = new Padding(0, 0, 0, 10),
        });
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty };
        var no = new Button { Text = "No", AutoSize = true, MinimumSize = new Size(90, 30), FlatStyle = FlatStyle.Flat, ForeColor = Color.White };
        _yes = new Button
        {
            Text = YesText(), AutoSize = true, MinimumSize = new Size(110, 30), FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(200, 40, 40), ForeColor = Color.White,
        };
        _yes.Click += (_, _) => Answer(true);
        no.Click += (_, _) => Answer(false);
        buttons.Controls.Add(no);
        buttons.Controls.Add(_yes);
        layout.Controls.Add(buttons);
        Controls.Add(layout);
        AcceptButton = _yes;
        CancelButton = no;

        _countdown.Tick += (_, _) =>
        {
            if (--_left <= 0) Answer(true);
            else _yes.Text = YesText();
        };
        Load += (_, _) =>
        {
            var area = Screen.FromRectangle(near is { } r ? new Rectangle(r.X, r.Y, r.Width, r.Height) : new Rectangle(Cursor.Position, new Size(1, 1))).WorkingArea;
            Location = new Point(area.Right - Width - 16, area.Bottom - Height - 16);
            _countdown.Start();
        };
        FormClosed += (_, _) =>
        {
            _countdown.Dispose();
            _answer.TrySetResult(true);
        };
    }

    private string YesText() => $"Yes ({_left})";

    private void Answer(bool keep)
    {
        _countdown.Stop();
        _answer.TrySetResult(keep);
        Close();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST;
            return cp;
        }
    }

    /// <summary>
    /// Shows the prompt near <paramref name="near"/> (the recorded window) and returns true to keep the recording. It
    /// answers Yes after <paramref name="seconds"/>; <paramref name="cancel"/> closes it early (the recording already
    /// stopped), which also counts as Yes so nothing is thrown away.
    /// </summary>
    public static async Task<bool> AskAsync(string appLabel, int seconds, PixelRect? near, CancellationToken cancel)
    {
        var prompt = new RecordingPrompt(appLabel, seconds, near);
        prompt.Show();
        using var _ = cancel.Register(() =>
        {
            try
            {
                if (!prompt.IsDisposed) prompt.BeginInvoke(() => { if (!prompt.IsDisposed) prompt.Close(); });
            }
            catch (InvalidOperationException) { /* already closed */ }
        });
        try
        {
            return await prompt._answer.Task;
        }
        finally
        {
            if (!prompt.IsDisposed) prompt.Dispose();
        }
    }
}
