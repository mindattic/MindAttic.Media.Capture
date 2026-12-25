using MindAttic.Media.Capture.Tray;
using MindAttic.Media.Capture.UiHost.Contract;

namespace MindAttic.Media.Capture.UiHost.Methods;

// regions.*, apps.*, files.* and settings.*
internal sealed partial class CaptureMethods
{
    public Task<Done> RegionsSaveAsync(RegionsSaveParams parameters, CancellationToken cancellationToken) =>
        Do(c => c.SaveRegion(RegionName(parameters.Name), Area(parameters.Area, "area")));

    public Task<Done> RegionsDeleteAsync(NameParams parameters, CancellationToken cancellationToken) =>
        Do(c => c.DeleteRegion(SavedRegion(c, parameters.Name).Name));

    public Task<Done> AppsAddAsync(PathParams parameters, CancellationToken cancellationToken)
    {
        var path = Program(parameters.Path);
        return Do(c => c.ArmApp(path));
    }

    public Task<Done> AppsSetNextStartAsync(AppSwitchParams parameters, CancellationToken cancellationToken) => Do(c =>
    {
        var app = App(c, parameters.Path);
        if (app.Armed != parameters.On) c.ToggleNextStart(app.Path);
    });

    public Task<Done> AppsSetEveryStartAsync(AppSwitchParams parameters, CancellationToken cancellationToken) => Do(c =>
    {
        var app = App(c, parameters.Path);
        if (app.Always != parameters.On) c.ToggleAlways(app.Path);
    });

    public Task<Done> AppsRemoveAsync(PathParams parameters, CancellationToken cancellationToken) =>
        Do(c => c.RemoveApp(App(c, parameters.Path).Path));

    public Task<Done> AppsSetMindAtticAsync(AppsSetMindAtticParams parameters, CancellationToken cancellationToken) => Do(c =>
    {
        if (c.Settings.RecordMindAtticApps != parameters.On) c.ToggleMindAtticApps();
    });

    public Task<Done> FilesOpenLastAsync(NoParams parameters, CancellationToken cancellationToken) => Do(c => CaptureFiles.Open(LastCapture(c)));

    public Task<Done> FilesRevealLastAsync(NoParams parameters, CancellationToken cancellationToken) => Do(c => CaptureFiles.Show(LastCapture(c)));

    public Task<Done> FilesOpenCapturesFolderAsync(NoParams parameters, CancellationToken cancellationToken) =>
        Do(c => CaptureFiles.Show(c.CapturesFolder()));

    public Task<Done> SettingsSetProgramAudioAsync(SettingsSetProgramAudioParams parameters, CancellationToken cancellationToken) =>
        Do(c => c.SetProgramAudio(Value<AudioMode>(parameters.Audio, "audio")));

    public Task<Done> SettingsOpenAsync(NoParams parameters, CancellationToken cancellationToken) => Do(c =>
    {
        if (!c.OpenSettings()) throw Refused("MindAttic Vault isn't installed.");
    });

    private static string LastCapture(TrayController c) => c.LastCapture ?? throw NotFound("There is no last capture, or its file is gone.");
}
