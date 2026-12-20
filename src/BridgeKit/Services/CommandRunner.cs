using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace BridgeKit.Services;

/// <summary>
/// Named commands that run OUTSIDE the sandbox, in the app process.
///
/// The queue can only name one of the commands in <see cref="Allowed"/>. There are no free-form
/// arguments, no shell and no paths from the queue: every path below is a constant, and the only
/// commands that accept data validate it against a strict shape before anything is written.
///
/// Secrets never travel back: no command returns a key. provider.key.set writes the key to
/// auth.json (0600) and reports the provider name plus the first and last four characters only.
/// Every command is appended to a local audit log with its name, time and outcome - never a secret.
/// </summary>
public static class CommandRunner
{
    public const int MaxCommandsPerHour = 12;
    public const int CommandTimeoutSeconds = 15;
    private const int MaxChainModels = 100;

    /// <summary>The whole vocabulary. Anything else is refused before it can touch the disk.</summary>
    private static readonly string[] Allowed =
    {
        "providers.list",
        "config.sha",
        "config.chain.write",
        "provider.key.set",
        "log.tail",
        "bridge.state",
    };

    /// <summary>Providers a key may be stored for. A name outside this list is refused.</summary>
    private static readonly string[] KnownProviders =
    {
        // Only the five free-tier providers. Anything that can carry a bill is refused here:
        // the queue is not a place to put a paid key, and that limit is a condition of the design.
        "nvidia", "groq", "google", "cohere", "zai", "z-ai",
    };

    private static readonly Regex ModelId = new(
        "^[a-z0-9][a-z0-9._-]*/[A-Za-z0-9][A-Za-z0-9._:\\-/]*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex CommandName = new(
        "^[a-z][a-z0-9._-]{2,40}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex ProviderName = new(
        "^[a-z][a-z0-9-]{1,30}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly object Gate = new();

    public static IReadOnlyList<string> Names => Allowed;

    public static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static string SandboxConfigPath =>
        Path.Combine(Home, "bridgekit-workspace", ".config", "opencode", "opencode.jsonc");

    public static string AuthPath =>
        Path.Combine(Home, ".local", "share", "opencode", "auth.json");

    /// <summary>
    /// Always absolute. ApplicationData can come back empty on a stripped-down Linux session,
    /// which would drop the audit log into whatever directory the app happened to start in.
    /// </summary>
    public static string ConfigDir =>
        Path.IsPathRooted(SettingsStore.ConfigDir)
            ? SettingsStore.ConfigDir
            : Path.Combine(Home, ".config", "bridgekit");

    public static string AuditLogPath => Path.Combine(ConfigDir, "commands.log");

    public static string AppLogPath => Path.Combine(ConfigDir, "bridgekit.log");

    public static async Task<RunOutcome> RunAsync(
        string name,
        string? payload,
        Action<string> log,
        CancellationToken ct)
    {
        var clean = (name ?? "").Trim();
        var started = DateTime.UtcNow;

        if (!CommandName.IsMatch(clean) || !Allowed.Contains(clean, StringComparer.Ordinal))
        {
            Audit(clean, false, "unknown");
            return new RunOutcome(false, "failed", "failed: unknown command: " + Shorten(clean) + "\n", -1, false);
        }

        if (CommandsInLastHour() >= MaxCommandsPerHour)
        {
            Audit(clean, false, "rate-limited");
            return new RunOutcome(false, "failed",
                "failed: rate limited (" + MaxCommandsPerHour + " commands per hour)\n", -1, false);
        }

        log("command: " + clean);

        RunOutcome outcome;
        try
        {
            var work = Task.Run(() => Execute(clean, payload, log));
            var finished = await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(CommandTimeoutSeconds + 2), ct));
            if (finished != work)
            {
                Audit(clean, false, "timeout");
                return new RunOutcome(false, "failed",
                    "failed: command timed out after " + CommandTimeoutSeconds + "s: " + clean + "\n", -1, false);
            }

            outcome = await work;
        }
        catch (Exception ex)
        {
            outcome = new RunOutcome(false, "failed", "failed: command threw " + ex.GetType().Name + "\n", -1, false);
        }

        var seconds = (int)(DateTime.UtcNow - started).TotalSeconds;
        Audit(clean, outcome.Success, outcome.Success ? "ok" : "failed");
        log("command " + clean + ": " + outcome.State + " in " + seconds + "s");
        return outcome;
    }

    private static RunOutcome Execute(string name, string? payload, Action<string> log)
    {
        switch (name)
        {
            case "providers.list": return ProvidersList();
            case "config.sha": return ConfigSha();
            case "config.chain.write": return ChainWrite(payload);
            case "provider.key.set": return KeySet(payload, log);
            case "log.tail": return LogTail();
            case "bridge.state": return BridgeState();
            default: return Fail("unknown command");
        }
    }

    // ---- 1) provider names only ----
    private static RunOutcome ProvidersList()
    {
        if (!File.Exists(AuthPath))
            return new RunOutcome(true, "done", "auth.json not found at " + AuthPath + "\nproviders: (none)\n", 0, false);

        var names = new List<string>();
        using (var doc = JsonDocument.Parse(File.ReadAllText(AuthPath)))
        {
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                    if (prop.Value.ValueKind == JsonValueKind.Object) names.Add(prop.Name);
            }
        }

        names.Sort(StringComparer.Ordinal);
        var sb = new StringBuilder();
        sb.AppendLine("providers: " + (names.Count == 0 ? "(none)" : string.Join(", ", names)));
        sb.AppendLine("count: " + names.Count);
        return new RunOutcome(true, "done", sb.ToString(), 0, false);
    }

    // ---- 2) config fingerprint ----
    private static RunOutcome ConfigSha()
    {
        if (!File.Exists(SandboxConfigPath))
            return Fail("config not found: " + SandboxConfigPath);

        var text = File.ReadAllText(SandboxConfigPath);
        var sb = new StringBuilder();
        sb.AppendLine("path: " + SandboxConfigPath);
        sb.AppendLine("sha256: " + Sha256(text).Substring(0, 16));
        sb.AppendLine("bytes: " + Encoding.UTF8.GetByteCount(text));
        try
        {
            using var doc = JsonDocument.Parse(StripJsonc(text));
            var root = doc.RootElement;
            if (root.TryGetProperty("model", out var model)) sb.AppendLine("model: " + model.GetString());
            sb.AppendLine("fallback_models: " + ChainFrom(root).Count);
        }
        catch (Exception ex)
        {
            sb.AppendLine("parse: " + ex.GetType().Name);
        }

        return new RunOutcome(true, "done", sb.ToString(), 0, false);
    }

    // ---- 3) write the chain ----
    private static RunOutcome ChainWrite(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return Fail("payload required: {\"model\":\"...\",\"fallback_models\":[...]}");

        string model;
        List<string> chain;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Fail("payload must be an object");
            foreach (var prop in root.EnumerateObject())
                if (prop.Name != "model" && prop.Name != "fallback_models") return Fail("unexpected key: " + prop.Name);

            if (!root.TryGetProperty("model", out var m) || m.ValueKind != JsonValueKind.String)
                return Fail("model must be a string");
            model = m.GetString() ?? "";
            if (!ModelId.IsMatch(model)) return Fail("model is not a provider/model id");

            if (!root.TryGetProperty("fallback_models", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return Fail("fallback_models must be an array");

            chain = new List<string>();
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) return Fail("fallback_models must be strings");
                var id = item.GetString() ?? "";
                if (!ModelId.IsMatch(id)) return Fail("bad model id: " + Shorten(id));
                if (chain.Contains(id, StringComparer.Ordinal)) return Fail("duplicate model: " + Shorten(id));
                chain.Add(id);
            }

            if (chain.Count == 0) return Fail("fallback_models is empty");
            if (chain.Count > MaxChainModels) return Fail("fallback_models over " + MaxChainModels);
        }
        catch (JsonException)
        {
            return Fail("payload is not valid JSON");
        }

        if (!File.Exists(SandboxConfigPath)) return Fail("config not found: " + SandboxConfigPath);

        var before = File.ReadAllText(SandboxConfigPath);
        var backup = Backup(SandboxConfigPath, "chain");
        if (backup is null) return Fail("backup failed, nothing written");

        string written;
        try
        {
            using var doc = JsonDocument.Parse(StripJsonc(before));
            var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(doc.RootElement.GetRawText())
                       ?? new Dictionary<string, JsonElement>();
            dict["model"] = JsonSerializer.SerializeToElement(model);

            var plugins = new List<JsonElement>();
            if (dict.TryGetValue("plugins", out var existing) && existing.ValueKind == JsonValueKind.Array)
                plugins.AddRange(existing.EnumerateArray());
            else if (dict.TryGetValue("plugin", out var single) && single.ValueKind == JsonValueKind.Array)
                plugins.AddRange(single.EnumerateArray());

            var replaced = false;
            var rebuilt = new List<JsonElement>();
            foreach (var entry in plugins)
            {
                if (entry.ValueKind == JsonValueKind.Object &&
                    entry.TryGetProperty("package", out var pkg) &&
                    (pkg.GetString() ?? "").Contains("model-fallback", StringComparison.Ordinal))
                {
                    var obj = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(entry.GetRawText())
                              ?? new Dictionary<string, JsonElement>();
                    var options = obj.TryGetValue("options", out var o) && o.ValueKind == JsonValueKind.Object
                        ? JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(o.GetRawText())
                          ?? new Dictionary<string, JsonElement>()
                        : new Dictionary<string, JsonElement>();
                    options["fallback_models"] = JsonSerializer.SerializeToElement(chain);
                    obj["options"] = JsonSerializer.SerializeToElement(options);
                    rebuilt.Add(JsonSerializer.SerializeToElement(obj));
                    replaced = true;
                }
                else
                {
                    rebuilt.Add(entry);
                }
            }

            if (!replaced) return Fail("no local-model-fallback entry in the config");

            dict["plugins"] = JsonSerializer.SerializeToElement(rebuilt);
            dict.Remove("plugin");
            written = JsonSerializer.Serialize(dict, new JsonSerializerOptions { WriteIndented = true }) + "\n";
            File.WriteAllText(SandboxConfigPath, written);
        }
        catch (Exception ex)
        {
            return Fail("write failed: " + ex.GetType().Name);
        }

        var sb = new StringBuilder();
        sb.AppendLine("backup: " + backup);
        sb.AppendLine("sha before: " + Sha256(before).Substring(0, 16));
        sb.AppendLine("sha after: " + Sha256(written).Substring(0, 16));
        sb.AppendLine("model: " + model);
        sb.AppendLine("fallback_models: " + chain.Count);
        for (var i = 0; i < Math.Min(5, chain.Count); i++) sb.AppendLine("  " + (i + 1) + ". " + chain[i]);
        sb.AppendLine("rollback: cp -a " + backup + " " + SandboxConfigPath);
        return new RunOutcome(true, "done", sb.ToString(), 0, false);
    }

    // ---- 4) store one provider key ----
    private static RunOutcome KeySet(string? payload, Action<string> log)
    {
        if (string.IsNullOrWhiteSpace(payload)) return Fail("payload required: {\"provider\":\"...\",\"key\":\"...\"}");

        string provider, key;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Fail("payload must be an object");
            foreach (var prop in root.EnumerateObject())
                if (prop.Name != "provider" && prop.Name != "key") return Fail("unexpected key: " + prop.Name);

            if (!root.TryGetProperty("provider", out var p) || p.ValueKind != JsonValueKind.String)
                return Fail("provider must be a string");
            provider = (p.GetString() ?? "").Trim().ToLowerInvariant();
            if (!ProviderName.IsMatch(provider)) return Fail("provider name is not valid");
            if (!KnownProviders.Contains(provider, StringComparer.Ordinal))
                return Fail("provider not in the allowed list: " + Shorten(provider));

            if (!root.TryGetProperty("key", out var k) || k.ValueKind != JsonValueKind.String)
                return Fail("key must be a string");
            key = (k.GetString() ?? "").Trim();
            if (key.Length < 8 || key.Length > 200) return Fail("key length out of range");
            foreach (var ch in key)
                if (ch < 0x21 || ch > 0x7e) return Fail("key has a character outside printable ASCII");
        }
        catch (JsonException)
        {
            return Fail("payload is not valid JSON");
        }

        Dictionary<string, object> store;
        string before = "";
        if (File.Exists(AuthPath))
        {
            before = File.ReadAllText(AuthPath);
            try
            {
                store = JsonSerializer.Deserialize<Dictionary<string, object>>(before) ?? new Dictionary<string, object>();
            }
            catch (JsonException)
            {
                return Fail("auth.json is not valid JSON; nothing written");
            }
        }
        else
        {
            store = new Dictionary<string, object>();
            Directory.CreateDirectory(Path.GetDirectoryName(AuthPath)!);
        }

        var backup = File.Exists(AuthPath) ? Backup(AuthPath, "auth") : null;
        store[provider] = new Dictionary<string, object> { ["type"] = "api", ["key"] = key };

        try
        {
            File.WriteAllText(AuthPath, JsonSerializer.Serialize(store, new JsonSerializerOptions { WriteIndented = true }));
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(AuthPath, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
                catch { /* best effort */ }
            }
        }
        catch (Exception ex)
        {
            return Fail("write failed: " + ex.GetType().Name);
        }

        var masked = key.Length >= 8 ? key.Substring(0, 4) + "..." + key.Substring(key.Length - 4) : new string('*', key.Length);
        log("provider key stored: " + provider + " (value never logged)");

        var sb = new StringBuilder();
        sb.AppendLine("provider set: " + provider);
        sb.AppendLine("key: " + masked);
        sb.AppendLine("auth.json: " + AuthPath);
        sb.AppendLine("backup: " + (backup ?? "(new file)"));
        if (backup is not null) sb.AppendLine("rollback: cp -a " + backup + " " + AuthPath);
        return new RunOutcome(true, "done", sb.ToString(), 0, false);
    }

    // ---- 5) tail the local log ----
    private static RunOutcome LogTail()
    {
        var path = File.Exists(AppLogPath) ? AppLogPath : AuditLogPath;
        if (!File.Exists(path)) return Fail("no log file yet: " + path);

        var lines = File.ReadAllLines(path);
        var sb = new StringBuilder();
        sb.AppendLine("log: " + path + " (" + lines.Length + " lines)");
        foreach (var line in lines.Skip(Math.Max(0, lines.Length - 80))) sb.AppendLine(line);
        return new RunOutcome(true, "done", sb.ToString(), 0, false);
    }

    // ---- 6) bridge state ----
    private static RunOutcome BridgeState()
    {
        var sb = new StringBuilder();
        sb.AppendLine("version: " + (Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "?"));
        sb.AppendLine("bwrap: " + (SandboxRunner.Which("bwrap") ?? "(missing)"));
        sb.AppendLine("config: " + (File.Exists(SandboxConfigPath) ? SandboxConfigPath : "(missing)"));
        sb.AppendLine("auth.json: " + (File.Exists(AuthPath) ? AuthPath : "(missing)"));
        sb.AppendLine("commands last hour: " + CommandsInLastHour() + "/" + MaxCommandsPerHour);
        sb.AppendLine("allowed: " + string.Join(", ", Allowed));
        return new RunOutcome(true, "done", sb.ToString(), 0, false);
    }

    // ---- helpers ----
    private static RunOutcome Fail(string why) =>
        new(false, "failed", "failed: " + why + "\n", -1, false);

    private static string Shorten(string value) =>
        string.IsNullOrEmpty(value) ? "(empty)" : (value.Length <= 40 ? value : value.Substring(0, 40) + "...");

    private static List<string> ChainFrom(JsonElement root)
    {
        var list = new List<string>();
        if (!root.TryGetProperty("plugins", out var plugins) || plugins.ValueKind != JsonValueKind.Array) return list;
        foreach (var entry in plugins.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            if (!entry.TryGetProperty("package", out var pkg)) continue;
            if (!(pkg.GetString() ?? "").Contains("model-fallback", StringComparison.Ordinal)) continue;
            if (!entry.TryGetProperty("options", out var options)) continue;
            if (!options.TryGetProperty("fallback_models", out var chain)) continue;
            if (chain.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in chain.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String) list.Add(item.GetString() ?? "");
        }

        return list;
    }

    private static string StripJsonc(string text)
    {
        var noBlock = Regex.Replace(text, @"/\*.*?\*/", "", RegexOptions.Singleline);
        var noLine = Regex.Replace(noBlock, @"(^|[^:])//[^\n]*", "$1");
        return Regex.Replace(noLine, @",(\s*[}\]])", "$1");
    }

    private static string Sha256(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static string? Backup(string path, string tag)
    {
        try
        {
            var target = path + ".bak-" + tag + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
            File.Copy(path, target, overwrite: false);
            Prune(path, tag);
            return target;
        }
        catch
        {
            return null;
        }
    }

    private static void Prune(string path, string tag)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (dir is null) return;
            foreach (var f in Directory.GetFiles(dir, Path.GetFileName(path) + ".bak-" + tag + "-*")
                         .OrderByDescending(f => f).Skip(10))
                File.Delete(f);
        }
        catch
        {
            // housekeeping only
        }
    }

    private static void Audit(string name, bool success, string detail)
    {
        try
        {
            Directory.CreateDirectory(ConfigDir);
            var line = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ") + "\t" + Shorten(name) + "\t" +
                       (success ? "ok" : "fail") + "\t" + detail + "\n";
            lock (Gate) File.AppendAllText(AuditLogPath, line);
        }
        catch
        {
            // the audit log never fails a command
        }
    }

    private static int CommandsInLastHour()
    {
        try
        {
            if (!File.Exists(AuditLogPath)) return 0;
            var cutoff = DateTime.UtcNow.AddHours(-1);
            var count = 0;
            foreach (var line in File.ReadLines(AuditLogPath))
            {
                var tab = line.IndexOf('\t');
                if (tab <= 0) continue;
                if (DateTime.TryParse(line.Substring(0, tab), null,
                        System.Globalization.DateTimeStyles.AdjustToUniversal |
                        System.Globalization.DateTimeStyles.AssumeUniversal, out var when) && when >= cutoff)
                    count++;
            }

            return count;
        }
        catch
        {
            return 0;
        }
    }
}
