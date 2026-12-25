using System.Text.Json;
using System.Text.RegularExpressions;

namespace MindAttic.Media.Capture.Tray;

/// <summary>
/// Which programs count as MindAttic apps the tray records on start (M.CAPT-T362): any exe under the Release folder
/// (every deployed app, e.g. R:\Apps\SpaceGod.Game) or the workspace (Debug, Unity and Unreal builds), unless the
/// exclusion list names its exe or one of its folders (the always-on MindAttic tools: Orchestrator, Helm, Vault...).
/// </summary>
internal sealed class MindAtticApps
{
    /// <summary>The always-on MindAttic tools, recorded by no one by default; ';'-separated, '*' matches any run of characters.</summary>
    public const string DefaultExclusions =
        "MindAttic.Orchestrator*;MindAttic.Helm;MindAttic.SideBar;MindAttic.Components*;MindAttic.Tickets;MindAttic.Vault;"
        + "MindAttic.Launcher;_Launcher;MindAttic Apps;MindAttic.Media.Capture;MindAttic.Media.Viewer;MindAttic.Scheduler;"
        + "MindAttic.Psst;MindAttic.Deploy;MindAttic.DeploymentIcon;MindAttic.Browser;MindAttic.MessageBus;MindAttic.Agency;"
        + "mindattic-agent-standard;Run;Unstuck;ProcessLogger;node_modules;.staging;capture-tray;capture;"
        + "crashpad_handler;CrashReportClient;UnityCrashHandler64;UnityCrashHandler32";

    private readonly IReadOnlyList<string> _roots;
    private readonly IReadOnlyList<Regex> _excluded;

    public MindAtticApps(IEnumerable<string> roots, string? exclusions)
    {
        _roots = roots.Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => Path.TrimEndingDirectorySeparator(Path.GetFullPath(r.Trim())) + Path.DirectorySeparatorChar)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        _excluded = Split(exclusions)
            .Select(p => new Regex("^" + Regex.Escape(p).Replace("\\*", ".*") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            .ToList();
    }

    public IReadOnlyList<string> Roots => _roots;

    /// <summary>From the tray's settings: its own folder list when set, else the machine's Release folder and workspace.</summary>
    public static MindAtticApps From(TraySettings settings) =>
        new(Split(settings.MindAtticFolders) is { Count: > 0 } own ? own : DefaultRoots(), settings.ExcludedApps);

    /// <summary>True when <paramref name="exePath"/> lives under a MindAttic folder and nothing in the exclusion list names it.</summary>
    public bool Matches(string? exePath)
    {
        if (string.IsNullOrEmpty(exePath)) return false;
        var root = _roots.FirstOrDefault(r => exePath.StartsWith(r, StringComparison.OrdinalIgnoreCase));
        if (root is null) return false;
        // The exe's name and every folder between the root and it (the repo folder, bin, Release...) can be excluded.
        var parts = exePath[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).ToList();
        if (parts.Count == 0) return false;
        parts.Add(Path.GetFileNameWithoutExtension(exePath));
        return !parts.Any(part => _excluded.Any(x => x.IsMatch(part)));
    }

    private static List<string> Split(string? list) =>
        (list ?? "").Split([';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    /// <summary>
    /// The Release folder and the workspace, resolved like mindattic-agent-standard\shared\paths.ps1: the user's
    /// MINDATTIC_RELEASE / MINDATTIC_WORKSPACE, then %LOCALAPPDATA%\MindAttic\Setup\setup.json, then R:\Apps and D:\Projects\MindAttic.
    /// </summary>
    public static IReadOnlyList<string> DefaultRoots()
    {
        string? release = Env("MINDATTIC_RELEASE"), workspace = Env("MINDATTIC_WORKSPACE"), temp = Env("MINDATTIC_TEMP");
        var setup = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MindAttic", "Setup", "setup.json");
        try
        {
            if (File.Exists(setup))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(setup));
                release ??= Value(doc, "ReleaseFolder");
                workspace ??= Value(doc, "Workspace");
                temp ??= Value(doc, "TempFolder");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { /* defaults below */ }
        release ??= Path.Combine(temp ?? @"R:\", "Apps");
        workspace ??= @"D:\Projects\MindAttic";
        return [release, workspace];
    }

    private static string? Env(string name) =>
        Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.User) is { Length: > 0 } user ? user
        : Environment.GetEnvironmentVariable(name) is { Length: > 0 } process ? process : null;

    private static string? Value(JsonDocument doc, string name) =>
        doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(name, out var v)
        && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;
}
