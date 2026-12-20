using System;
using System.Collections.Generic;
using System.Diagnostics;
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
/// Runs what the queue asks for, outside the sandbox, in the app process.
///
/// There are two shapes, both carried in the task text because the worker contract carries one
/// string and the deployed worker cannot be changed without a redeploy:
///
///     @@sh:any shell command@@          a free command, run by bash -lc
///     @@cmd:providers.list@@            one of the quick commands below
///     @@cmd:config.chain.write:<b64>@@  a quick command with a JSON payload
///
/// A free command is the main thing: the user asked for an open terminal on this machine. The
/// only gate is the switch in the app (AllowCommands, off by default). What the app adds on top
/// is bookkeeping, not permission: a timeout, a cap on output, an audit line for every run, and
/// masking of anything that looks like a key before a line reaches a log or the worker.
/// </summary>
public static class CommandRunner
{
    /// <summary>How long one free command may run before it is killed with its children.</summary>
    public const int ShellTimeoutSeconds = 180;

    /// <summary>How long one quick command may run. They only read or write a small file.</summary>
    public const int QuickTimeoutSeconds = 15;

    private const int MaxOutputChars = 200_000;
    private const int HeadLines = 40;
    private const int TailLines = 40;
    private const int MaxChainModels = 100;

    /// <summary>The quick commands. Optional shortcuts; a free command does not need them.</summary>
    private static readonly string[] Allowed =
    {
        "providers.list",
        "config.sha",
        "config.chain.write",
        "provider.key.set",
        "log.tail",
        "bridge.state",
    };

    /// <summary>Providers a key may be stored for: the free-tier ones only.</summary>
    private static readonly string[] KnownProviders =
    {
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

    /// <summary>Key shapes that must never reach a log line whole.</summary>
    private static readonly Regex[] SecretShapes =
    {
        new(@"(?<keep>(?:nvapi-|sk-|ghp_|gho_|ghs_|ghu_|github_pat_|xoxb-|xoxp-|AIza|glpat-)[A-Za-z0-9_\-]{6,})",
            RegexOptions.Compiled | RegexOptions.CultureInvariant),
        new(@"(?<keep>eyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{6,})",
            RegexOptions.Compiled | RegexOptions.CultureInvariant),
    };

    private static readonly Regex SecretField = new(
        "(?<head>\"?(?:api[_-]?key|apikey|token|password|passwd|secret|client_secret|key)\"?\\s*[:=]\\s*\")(?<value>[^\"]{8,})(?<tail>\")",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex BearerToken = new(
        @"(?<head>[Bb]earer\s+)(?<value>[A-Za-z0-9._\-]{10,})",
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
            : Path.Combine(Home, ".config", "wasla");

    public static string AuditLogPath => Path.Combine(ConfigDir, "commands.log");

    public static string AppLogPath => Path.Combine(ConfigDir, "bridgekit.log");

    /// <summary>True when the task text asks for one of these commands at all.</summary>
    public static bool IsCommandText(string? prompt) => CommandEnvelope.Parse(prompt) is not null;

    /// <summary>What the app shows for a command task instead of the raw envelope.</summary>
    public static string DisplayText(string? prompt)
    {
        var envelope = CommandEnvelope.Parse(prompt);
        if (envelope is null) return prompt ?? "";
        return envelope.Name == CommandEnvelope.ShellName
            ? envelope.Payload ?? ""
            : envelope.Name + (string.IsNullOrEmpty(envelope.Payload) ? "" : " + payload");
    }

    public static async Task<RunOutcome> RunAsync(
        string name,
        string? payload,
        Action<string> log,
        CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        var clean = (name ?? "").Trim();

        if (clean == CommandEnvelope.ShellName)
        {
            var command = payload ?? "";
            if (string.IsNullOrWhiteSpace(command))
                return Fail("empty command");

            log("command: " + Mask(command));

            RunOutcome shellOutcome;
            try
            {
                shellOutcome = await RunShellAsync(command, log, ct);
            }
            catch (Exception ex)
            {
                shellOutcome = new RunOutcome(false, "failed", "failed: the shell threw " + ex.GetType().Name + "\n", -1, false);
            }

            var took = (int)(DateTime.UtcNow - started).TotalSeconds;
            Audit("sh", shellOutcome.Success, "exit " + shellOutcome.ExitCode + " in " + took + "s: " + Mask(command));
            return shellOutcome;
        }

        if (!CommandName.IsMatch(clean) || !Allowed.Contains(clean, StringComparer.Ordinal))
        {
            Audit(clean, false, "unknown");
            return new RunOutcome(false, "failed", "failed: unknown command: " + Shorten(clean) + "\n", -1, false);
        }

        log("command: " + clean);

        RunOutcome outcome;
        try
        {
            var work = Task.Run(() => Execute(clean, payload, log), CancellationToken.None);
            var finished = await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(QuickTimeoutSeconds + 2), ct));
            if (finished != work)
            {
                Audit(clean, false, "timeout");
                return new RunOutcome(false, "failed",
                    "failed: command timed out after " + QuickTimeoutSeconds + "s: " + clean + "\n", -1, false);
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

    // ---- the free command ----
    private static async Task<RunOutcome> RunShellAsync(string command, Action<string> log, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();

        var psi = new ProcessStartInfo("/bin/bash")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Home,
        };
        psi.ArgumentList.Add("-lc");
        psi.ArgumentList.Add(command);
        psi.Environment["BRIDGEKIT_COMMAND"] = "1";

        using var process = new Process { StartInfo = psi };
        var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = 2;

        void Done()
        {
            if (Interlocked.Decrement(ref pending) == 0) closed.TrySetResult(true);
        }

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) { Done(); return; }
            lock (stdout) if (stdout.Length < MaxOutputChars) stdout.AppendLine(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) { Done(); return; }
            lock (stderr) if (stderr.Length < MaxOutputChars) stderr.AppendLine(e.Data);
        };

        if (!process.Start()) return Fail("the shell could not start");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var limit = TimeSpan.FromSeconds(ShellTimeoutSeconds);
        var timedOut = false;
        using (var timer = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var wait = process.WaitForExitAsync(timer.Token);
            var finished = await Task.WhenAny(wait, Task.Delay(limit, CancellationToken.None));
            if (finished != wait)
            {
                timedOut = true;
                try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            }
            else
            {
                await wait;
            }
        }

        // Both readers report the closed stream; give them a moment so the last lines are in.
        await Task.WhenAny(closed.Task, Task.Delay(TimeSpan.FromSeconds(2)));

        var seconds = (int)(DateTime.UtcNow - started).TotalSeconds;
        var exit = timedOut ? -1 : process.ExitCode;
        var combined = Compose(stdout.ToString(), stderr.ToString());
        var masked = Mask(combined);

        var sb = new StringBuilder();
        sb.AppendLine("command: " + Mask(command));
        sb.AppendLine("exit: " + (timedOut ? "killed after " + ShellTimeoutSeconds + "s" : exit.ToString()));
        sb.AppendLine("time: " + seconds + "s");
        if (timedOut) sb.AppendLine("note: the command hit the " + ShellTimeoutSeconds + "s limit and was killed with its children");
        sb.AppendLine("---");
        sb.Append(Shorten_HeadTail(masked));

        var state = timedOut || exit != 0 ? "failed" : "done";
        return new RunOutcome(!timedOut && exit == 0, state, sb.ToString(), exit, false);
    }

    /// <summary>First lines, a marker, then the last lines. A long build says more at both ends.</summary>
    private static string Shorten_HeadTail(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        if (lines.Length <= HeadLines + TailLines + 1)
            return string.Join("\n", lines) + (text.EndsWith("\n") ? "" : "\n");

        var sb = new StringBuilder();
        sb.AppendLine(string.Join("\n", lines.Take(HeadLines)));
        sb.AppendLine("... " + (lines.Length - HeadLines - TailLines) + " lines dropped ...");
        sb.AppendLine(string.Join("\n", lines.Skip(lines.Length - TailLines)));
        return sb.ToString();
    }

    private static string Compose(string stdout, string stderr)
    {
        if (stderr.Length == 0) return stdout;
        if (stdout.Length == 0) return stderr;
        return stdout.TrimEnd('\n') + "\n" + stderr;
    }

    /// <summary>Keeps the last four characters of anything that looks like a key.</summary>
    public static string Mask(string? value)
    {
        var text = value ?? "";
        foreach (var shape in SecretShapes)
        {
            text = shape.Replace(text, m =>
            {
                var v = m.Groups["keep"].Value;
                return v.Length <= 4 ? "****" : v.Substring(0, Math.Min(3, v.Length - 4)) + "…" + v.Substring(v.Length - 4);
            });
        }

        text = SecretField.Replace(text, m =>
        {
            var v = m.Groups["value"].Value;
            return m.Groups["head"].Value + (v.Length <= 4 ? "****" : "…" + v.Substring(v.Length - 4)) + m.Groups["tail"].Value;
        });

        text = BearerToken.Replace(text, m =>
        {
            var v = m.Groups["value"].Value;
            return m.Groups["head"].Value + (v.Length <= 4 ? "****" : "…" + v.Substring(v.Length - 4));
        });

        return text;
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

        string provider;
        string key;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Fail("payload must be an object");
            foreach (var prop in root.EnumerateObject())
                if (prop.Name != "provider" && prop.Name != "key") return Fail("unexpected key: " + prop.Name);

            if (!root.TryGetProperty("provider", out var p) || p.ValueKind != JsonValueKind.String) return Fail("provider must be a string");
            if (!root.TryGetProperty("key", out var k) || k.ValueKind != JsonValueKind.String) return Fail("key must be a string");
            provider = (p.GetString() ?? "").Trim();
            key = (k.GetString() ?? "").Trim();
        }
        catch (JsonException)
        {
            return Fail("payload is not valid JSON");
        }

        if (!ProviderName.IsMatch(provider)) return Fail("provider name is not valid");
        if (!KnownProviders.Contains(provider, StringComparer.Ordinal))
            return Fail("provider not in the allowed list: " + Shorten(provider));
        if (key.Length < 12 || key.Length > 400) return Fail("key length out of range");
        if (key.Any(char.IsWhiteSpace)) return Fail("key contains whitespace");

        var backup = File.Exists(AuthPath) ? Backup(AuthPath, "auth") : null;
        if (File.Exists(AuthPath) && backup is null) return Fail("backup failed, nothing written");

        try
        {
            var dict = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            if (File.Exists(AuthPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(AuthPath));
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(doc.RootElement.GetRawText())
                           ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            }

            dict[provider] = JsonSerializer.SerializeToElement(new Dictionary<string, string>
            {
                ["type"] = "api",
                ["key"] = key,
            });

            var dir = Path.GetDirectoryName(AuthPath);
            if (dir is not null) Directory.CreateDirectory(dir);
            File.WriteAllText(AuthPath, JsonSerializer.Serialize(dict, new JsonSerializerOptions { WriteIndented = true }));
            try { File.SetUnixFileMode(AuthPath, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
        }
        catch (Exception ex)
        {
            return Fail("write failed: " + ex.GetType().Name);
        }

        log("provider key stored: " + provider + " (value never logged)");

        var sb = new StringBuilder();
        sb.AppendLine("provider set: " + provider);
        sb.AppendLine("key: " + key.Substring(0, 4) + "…" + key.Substring(key.Length - 4));
        sb.AppendLine("auth.json: " + AuthPath);
        if (backup is not null)
        {
            sb.AppendLine("backup: " + backup);
            sb.AppendLine("rollback: cp -a " + backup + " " + AuthPath);
        }

        return new RunOutcome(true, "done", sb.ToString(), 0, false);
    }

    // ---- 5) the local log ----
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

    /// <summary>One line per run, on disk, whatever happened. Never a whole key.</summary>
    private static void Audit(string name, bool success, string detail)
    {
        try
        {
            Directory.CreateDirectory(ConfigDir);
            var line = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ") + "\t" + Shorten(name) + "\t" +
                       (success ? "ok" : "fail") + "\t" + Mask(Shorten(detail)) + "\n";
            lock (Gate) File.AppendAllText(AuditLogPath, line);
        }
        catch
        {
            // the audit log never fails a command
        }
    }
}
