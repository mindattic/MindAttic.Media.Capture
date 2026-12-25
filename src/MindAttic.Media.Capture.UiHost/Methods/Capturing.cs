using MindAttic.Media.Capture.Tray;
using MindAttic.Media.Capture.UiHost.Contract;

namespace MindAttic.Media.Capture.UiHost.Methods;

// capture.* and targets.*
internal sealed partial class CaptureMethods
{
    public Task<Done> RecordAsync(CaptureParams parameters, CancellationToken cancellationToken) => Try(c =>
    {
        // Before the target is resolved: an area becomes the one the next selection starts from.
        RequireIdle(c);
        return c.RecordAsync(Target(c, parameters.Target));
    });

    public Task<Done> RecordFocusedAsync(NoParams parameters, CancellationToken cancellationToken) => Try(c => c.RecordFocusedAsync());

    public Task<Done> RecordProgramAsync(WindowParams parameters, CancellationToken cancellationToken) => Try(c =>
    {
        var window = Window(parameters.Window);
        return c.RecordProgramAsync(window, AppWatcher.ExePath(window.ProcessId));
    });

    public Task<SavedCapture> StopAsync(NoParams parameters, CancellationToken cancellationToken) => Run(async c =>
    {
        RequireRecording(c);
        var result = await c.StopAsync() ?? throw NothingRecorded();
        return result.Succeeded ? Slices.Saved(result) : throw Error(TrayController.FailureOf(result));
    });

    public Task<Done> DisposeAsync(NoParams parameters, CancellationToken cancellationToken) => Run(async c =>
    {
        RequireRecording(c);
        return await c.DisposeRecordingAsync() ? Ok : throw NothingRecorded();
    });

    public Task<Done> ScreenshotAsync(CaptureParams parameters, CancellationToken cancellationToken) =>
        Try(c => c.ScreenshotAsync(Target(c, parameters.Target)));

    public Task<Done> ArmAsync(CaptureParams parameters, CancellationToken cancellationToken) => Do(c => c.Arm(Target(c, parameters.Target)));

    public async Task<Done> AnswerQuestionAsync(CaptureAnswerQuestionParams parameters, CancellationToken cancellationToken) =>
        await host.AnswerAsync(parameters.Id, parameters.Keep) ? Ok : throw NotFound("That question is no longer open.");

    public async Task<TargetsWindowsResult> TargetsWindowsAsync(NoParams parameters, CancellationToken cancellationToken)
    {
        // Off the recorder's thread, which a few hung windows would hold up: each can take 100 ms to give no icon.
        var windows = AppWindowList.Get();
        var programs = TrayController.Programs(windows).Select(p => p.Window.Hwnd).ToHashSet();
        var found = windows.Select(w => (Window: w, Path: AppWatcher.ExePath(w.ProcessId), Icon: AppWindowList.IconPng(w.Hwnd))).ToList();
        var addable = await Run(c => Task.FromResult(c.AddablePrograms(windows).Select(p => p.Window.Hwnd).ToHashSet()));
        return new TargetsWindowsResult(found.Select(f => new WindowSlice(WindowId(f.Window), f.Window.Title, f.Window.ProcessName, f.Window.ProcessId,
            f.Path, f.Icon is { } png ? "data:image/png;base64," + Convert.ToBase64String(png) : null,
            programs.Contains(f.Window.Hwnd), addable.Contains(f.Window.Hwnd))).ToList());
    }

    public Task<TargetsNextAreaResult> TargetsNextAreaAsync(NoParams parameters, CancellationToken cancellationToken) => Run(c =>
        Task.FromResult(new TargetsNextAreaResult(c.NextArea is { Region.Width: > 0 } area ? Slices.Area(area) : null)));

    private static void RequireIdle(TrayController c)
    {
        if (c.State != RecorderState.Idle) throw Error(CaptureFailure.Busy);
    }

    private static void RequireRecording(TrayController c)
    {
        if (c.State == RecorderState.Idle) throw NothingRecorded();
        if (c.State != RecorderState.Recording) throw Busy("The recording is still starting or being saved.");
    }

    private static Exception NothingRecorded() => Refused("Nothing is being recorded.");
}
