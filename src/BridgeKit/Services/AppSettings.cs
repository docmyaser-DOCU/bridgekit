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
    /// Never written to settings.json: it lives in the encrypted vault (see SecretVault).
    /// </summary>
    [JsonIgnore]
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
    /// Named commands from the queue (outside the sandbox) are off until the user turns them on.
    /// The vocabulary itself is fixed in CommandRunner; this switch only decides whether the app
    /// will run one at all.
    /// </summary>
    public bool AllowCommands { get; set; } = false;

    /// <summary>owner/repo used by the Update button.</summary>
    public string UpdateRepo { get; set; } = "docmyaser-DOCU/bridgekit";

    /// <summary>Optional token for the update check while the repo is private. Vault only.</summary>
    [JsonIgnore]
    public string UpdateToken { get; set; } = "";

    /// <summary>
    /// Keep the vault key in the system keyring so the app opens without asking. The vault file
    /// itself stays encrypted; only the key is handed to libsecret/gnome-keyring.
    /// </summary>
    public bool RememberOnThisComputer { get; set; } = true;

    [JsonIgnore]
    public string EffectiveWorkspaceDir =>
        string.IsNullOrWhiteSpace(WorkspaceDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "bridgekit-workspace")
            : WorkspaceDir;
}

public static class SettingsStore
{
    public static string ConfigDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "bridgekit");

    private static string FilePath => Path.Combine(ConfigDir, "settings.json");

    public static AppSettings Load()
    {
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
