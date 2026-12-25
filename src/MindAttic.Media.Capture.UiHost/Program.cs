using MindAttic.Components.Electron.Host;
using MindAttic.Media.Capture.Tray;
using MindAttic.Media.Capture.UiHost;
using MindAttic.Vault.Settings.Manifest;

// MindAttic.Media.Capture.UiHost.exe (M.CAPT-T333): the hand recorder, headless, for the Electron app, which finds it through
// %LOCALAPPDATA%\MindAttic\MindAttic.Media.Capture\uihost.json. It stands in for capture-tray.exe, so only one of them runs.

// Install step, as capture-tray.exe has: import or seed the settings, write the manifest MindAttic Vault renders, exit.
if (args.Contains(SettingsManifestCommand.Switch, StringComparer.OrdinalIgnoreCase))
{
    TraySettings.LoadHere(startupExe: null);
    return 0;
}

// Held until the recording is saved and the hotkeys are let go, and taken before anything reads the settings or binds a hotkey.
using var single = new Mutex(true, TrayController.InstanceMutex, out var first);
if (!first)
{
    Console.Error.WriteLine("MindAttic Capture is already running (capture-tray.exe, or another MindAttic.Media.Capture.UiHost.exe). Exit it first.");
    return 2;
}

var settings = TraySettings.LoadHere(startupExe: null);
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
builder.AddElectronHost(host =>
{
    host.AppName = "MindAttic.Media.Capture"; // the folder of the discovery file and the log
    host.SingleInstance = true;
    host.LogComponent = "UiHost";
    // Long enough for the hotkeys to outlast a UI restart. With no UI left, nothing would show that it records.
    host.IdleExitAfter = TimeSpan.FromSeconds(Math.Max(1, settings.UiHostIdleExitSeconds));
    // BrowserSessions stays off: only this user's Electron app, which reads the launch token, may drive a screen recorder.
});
builder.Services.AddHostedService<CaptureHost>();

await using var app = builder.Build();
TaskScheduler.UnobservedTaskException += (_, e) => app.Logger.LogError(e.Exception, "Unobserved task exception");
app.MapElectronHost();
await app.RunAsync();
return 0;
