using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BridgeKit.Services;

/// <summary>Everything the app remembers between runs. Stored as JSON under ~/.config/bridgekit.</summary>
public sealed class AppSettings
{
    /// <summary>Primary worker origin. /api/oc/* only answers on the admin host.</summary>
    public string BaseUrl { get; set; } = "https://wird-study-k7q2.pages.dev";

    /// <summary>
    /// Value of the worker secret OC_RUN_KEY, sent as x-oc-key.
    /// It is kept in settings.json, which is written mode 600: only the Linux account that runs
    /// wasla can read it, and only while that account is logged in. There is no passphrase on top
    /// of it, so the machine's own user session is what protects it.
    /// </summary>
    public string RunKey { get; set; } = "";

    /// <summary>How long to wait between claims, in seconds.</summary>
    public int PollSeconds { get; set; } = 10;

    /// <summary>Runner binary. "opencode" by default.</summary>
    public string OpenCodeCommand { get; set; } = "opencode";

    /// <summary>Argument template. {prompt} is replaced with the task text.</summary>
    public string OpenCodeArgs { get; set; } = "run {prompt}";

    /// <summary>Directory the runner works in. Empty means ~/bridgekit-workspace.</summary>
    public string WorkspaceDir { get; set; } = "";

    /// <summary>Run the runner inside bubblewrap when it is installed.</summary>
    public bool UseSandbox { get; set; } = true;

    /// <summary>Hard limit for one task. The worker requeues at 400s, so we stop just before.</summary>
    public int MaxRunSeconds { get; set; } = 390;

    /// <summary>Start polling as soon as the window opens.</summary>
    public bool AutoStart { get; set; } = false;

    /// <summary>
    /// Whether polling was running when the app last changed that state. Saved the moment polling
    /// starts or stops, not when the window closes, because a crash never gets to the close
    /// handler. On launch this is what brings the bridge back without anyone pressing Start.
    /// </summary>
    public bool PollingWasOn { get; set; } = false;

    /// <summary>
    /// Pull the local DOCU checkout (/home/mohamed/docu) up to date before a task starts.
    /// The pull runs outside the sandbox, because the sandbox mounts everything read-only except
    /// the work directory, so git could never write .git from inside it. Pull only, and it never
    /// fails a task: a dirty tree or a failed pull is one log line and the task runs on the code
    /// that is already on the machine.
    /// </summary>
    public bool RefreshDocuBeforeRun { get; set; } = true;
    /// Named commands from the queue (outside the sandbox) are off until the user turns them on.
    /// The vocabulary itself is fixed in CommandRunner; this switch only decides whether the app
    /// will run one at all.
    /// </summary>
    public bool AllowCommands { get; set; } = false;

    /// <summary>owner/repo used by the Update button.</summary>
    public string UpdateRepo { get; set; } = "docmyaser-DOCU/bridgekit";

    /// <summary>
    /// Optional token for the update check while the repo is private. Kept in settings.json
    /// (mode 600) next to the run key, for the same reason and with the same protection.
    /// </summary>
    public string UpdateToken { get; set; } = "";

    [JsonIgnore]
    public string EffectiveWorkspaceDir =>
        string.IsNullOrWhiteSpace(WorkspaceDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "bridgekit-workspace")
            : WorkspaceDir;
}

public static class SettingsStore
{
    public static string ConfigDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "wasla");

    /// <summary>The folder the app used while it was called Bridge Kit.</summary>
    private static string LegacyConfigDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "bridgekit");

    private static bool _migrated;

    /// <summary>
    /// 0.5.0 renamed the app to wasla, so its folder moved too. On the first start the old files
    /// are copied across instead of the app coming up empty: the run key, the update token and
    /// the task history all live in this folder. Nothing in the old folder is changed or deleted.
    /// </summary>
    public static void EnsureMigrated()
    {
        if (_migrated) return;
        _migrated = true;
        try
        {
            if (!Directory.Exists(LegacyConfigDir)) return;
            if (Directory.Exists(ConfigDir) && Directory.GetFileSystemEntries(ConfigDir).Length > 0) return;

            Directory.CreateDirectory(ConfigDir);
            foreach (var name in new[] { "settings.json", "jobs.json" })
            {
                var from = Path.Combine(LegacyConfigDir, name);
                if (!File.Exists(from)) continue;
                var to = Path.Combine(ConfigDir, name);
                if (!File.Exists(to)) File.Copy(from, to);
            }
        }
        catch
        {
            // A migration that fails must never stop the app from opening.
        }
    }

    private static string FilePath => Path.Combine(ConfigDir, "settings.json");

    public static AppSettings Load()
    {
        EnsureMigrated();
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                if (loaded is not null) return loaded;
            }
        }
        catch
        {
            // A broken settings file must never stop the app from opening.
        }

        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        Directory.CreateDirectory(ConfigDir);
        var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(FilePath, json);
        TryRestrictPermissions(FilePath);
    }

    private static void TryRestrictPermissions(string path)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        catch
        {
            // Best effort: the file holds the run key, so 600 matters, but a failure is not fatal.
        }
    }
}

