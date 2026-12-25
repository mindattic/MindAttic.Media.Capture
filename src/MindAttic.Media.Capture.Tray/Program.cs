namespace MindAttic.Media.Capture.Tray;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // Install step: import tray.json / seed defaults and write the manifest MindAttic Vault renders, then exit.
        if (args.Contains(MindAttic.Vault.Settings.Manifest.SettingsManifestCommand.Switch, StringComparer.OrdinalIgnoreCase))
        {
            TraySettings.LoadHere(TrayApp.ExePath);
            return;
        }

        using var single = new Mutex(true, TrayController.InstanceMutex, out var first);
        if (!first) return;
        ApplicationConfiguration.Initialize();
        Application.Run(new TrayApp());
    }
}
