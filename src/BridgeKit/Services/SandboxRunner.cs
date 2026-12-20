using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BridgeKit.Services;

public sealed record PrepCheck(string Name, string State, string Detail, bool Required);

public sealed record RunOutcome(bool Success, string State, string Output, int ExitCode, bool Sandboxed);

/// <summary>
/// Prepares and runs the runner (OpenCode) for one task.
/// The sandbox is bubblewrap when it is installed: the whole filesystem is mounted read-only
/// and only the work directory is writable. Network stays available because the runner needs it
/// to reach its model. When bubblewrap is missing the task still runs, unsandboxed, and the
/// Preparation screen says so in plain words.
/// </summary>
public sealed class SandboxRunner
{
    private const int MaxCapturedChars = 20000;

    private readonly AppSettings _settings;

    public SandboxRunner(AppSettings settings) => _settings = settings;

    public static string? Which(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        if (command.Contains(Path.DirectorySeparatorChar)) return File.Exists(command) ? command : null;

        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, command);
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }

    public IReadOnlyList<PrepCheck> RunChecks()
    {
        var checks = new List<PrepCheck>();

        var runner = Which(_settings.OpenCodeCommand);
        checks.Add(new PrepCheck(
            "Runner",
            runner is null ? "missing" : "ready",
            runner is null
                ? $"'{_settings.OpenCodeCommand}' is not on PATH. Install it or point Runner at its full path."
                : runner,
            Required: true));

        var bwrap = Which("bwrap");
        checks.Add(new PrepCheck(
            "Sandbox",
            bwrap is null ? (_settings.UseSandbox ? "missing" : "off") : "ready",
            bwrap is null
                ? (_settings.UseSandbox
                    ? "bubblewrap is not installed, so tasks would run with full access to this machine."
                    : "Sandbox is switched off in settings.")
                : bwrap,
            Required: false));

        var dir = _settings.EffectiveWorkspaceDir;
        var writable = TryWrite(dir, out var dirError);
        checks.Add(new PrepCheck(
            "Work directory",
            writable ? "ready" : "blocked",
            writable ? dir : $"{dir}: {dirError}",
            Required: true));

        var git = Which("git");
        checks.Add(new PrepCheck(
            "git",
            git is null ? "missing" : "ready",
            git ?? "git is not on PATH. Tasks that touch repositories will fail.",
            Required: false));

        var keySet = !string.IsNullOrWhiteSpace(_settings.RunKey);
        checks.Add(new PrepCheck(
            "Run key",
            keySet ? "ready" : "missing",
            keySet ? "stored in settings.json (mode 600)" : "Paste the worker's OC_RUN_KEY on the Status screen.",
            Required: true));

        var urlSet = !string.IsNullOrWhiteSpace(_settings.BaseUrl);
        checks.Add(new PrepCheck(
            "Worker URL",
            urlSet ? "ready" : "missing",
            urlSet ? BridgeClient.Normalize(_settings.BaseUrl) : "Set the worker URL on the Status screen.",
            Required: true));

        return checks;
    }

    private static bool TryWrite(string dir, out string error)
    {
        error = "";
        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, ".bridgekit-write-test");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public async Task<RunOutcome> RunAsync(string prompt, Action<string> log, CancellationToken ct,
        string? workDirOverride = null, bool readOnly = false)
    {
        var workDir = string.IsNullOrWhiteSpace(workDirOverride) ? _settings.EffectiveWorkspaceDir : workDirOverride!;
        Directory.CreateDirectory(workDir);

        var runner = Which(_settings.OpenCodeCommand);
        if (runner is null)
        {
            return new RunOutcome(false, "failed",
                $"Runner '{_settings.OpenCodeCommand}' was not found on PATH, so the task could not start.", -1, false);
        }

        var template = string.IsNullOrWhiteSpace(_settings.OpenCodeArgs) ? "{prompt}" : _settings.OpenCodeArgs;
        var arguments = BuildArguments(template, prompt);

        // The DOCU checkout is refreshed after a run, never during one: a checkout moving under a
        // task that is reading it is worse than a task on slightly older code. The next task starts
        // on whatever the last run pulled. It runs outside the sandbox on purpose (git has to write
        // .git), and it can never fail a run: whatever goes wrong is one log line.
        var refreshLine = "";

        var bwrap = _settings.UseSandbox ? Which("bwrap") : null;
        var sandboxed = bwrap is not null;

        var startInfo = new ProcessStartInfo
        {
            FileName = sandboxed ? bwrap! : runner,
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
        };

        if (sandboxed)
        {
            // (٢٠ ديسمبر) حصر الملفات: النظام قراءة فقط، ومفيش bind للبيت كله.
            // قبل كده كان "--ro-bind / /" يعني أي مهمة تقرا ~/.ssh و~/.vault
            // وبروفايلات المتصفح وكل اللابتوب. دلوقتي: مجلدات النظام بس + workDir.
            var sandboxArgs = new List<string>
            {
                "--dev", "/dev",
                "--proc", "/proc",
                "--tmpfs", "/tmp",
            };
            foreach (var sysDir in new[] { "/usr", "/usr/local", "/bin", "/sbin", "/lib", "/lib64", "/etc" })
            {
                if (Directory.Exists(sysDir)) sandboxArgs.AddRange(new[] { "--ro-bind", sysDir, sysDir });
            }

            // (٢٠ ديسمبر) مفاتيح opencode: الملفات اللي في ~/.local/share/opencode وبس —
            // مش الفولدر كله، ومش البيت، ومش ~/.ssh. الدليل إن opencode بيقراها من هنا:
            // مهمة موديل على 0.5.6 رجعت OK في ٧ ثواني (٢٠/١٢ ٧:١٤م) وكان --ro-bind / / شغال.
            var ocData = Path.Combine(CommandRunner.Home, ".local", "share", "opencode");
            if (Directory.Exists(ocData))
            {
                foreach (var keyFile in Directory.EnumerateFiles(ocData, "*.json", SearchOption.TopDirectoryOnly))
                {
                    sandboxArgs.AddRange(new[] { "--ro-bind", keyFile, keyFile });
                }
            }

            // (٢٠ ديسمبر) الـrunner لازم يبقى ظاهر جوه الساندبوكس: /tmp بقى tmpfs خاص،
            // وأي مسار بره مجلدات النظام (زي ~/.local/bin/opencode) مش مربوط أصلًا.
            var runnerCovered = new[] { "/usr/", "/bin/", "/sbin/", "/lib/", "/lib64/", "/etc/" }
                .Any((p) => runner.StartsWith(p, StringComparison.Ordinal));
            if (!runnerCovered)
            {
                sandboxArgs.AddRange(new[] { "--ro-bind", runner, runner });
            }

            sandboxArgs.AddRange(new[]
            {
                readOnly ? "--ro-bind" : "--bind", workDir, workDir,
                "--chdir", workDir,
                "--die-with-parent",
                "--new-session",
                "--setenv", "HOME", workDir,
                "--",
                runner,
            });

            foreach (var arg in sandboxArgs) startInfo.ArgumentList.Add(arg);
        }

        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

        var captured = new StringBuilder();
        var gate = new object();

        void Capture(string? line)
        {
            if (line is null) return;
            lock (gate)
            {
                if (captured.Length < MaxCapturedChars) captured.AppendLine(line);
            }

            log(line);
        }

        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => Capture(e.Data);
        process.ErrorDataReceived += (_, e) => Capture(e.Data);

        log($"$ {(sandboxed ? "bwrap " : "")}{_settings.OpenCodeCommand} {string.Join(' ', arguments)}");
        log($"cwd {workDir}");

        var started = DateTime.UtcNow;
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            return new RunOutcome(false, "failed", $"The runner would not start: {ex.Message}", -1, sandboxed);
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try { process.StandardInput.Close(); } catch { /* the runner may not read stdin */ }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(30, _settings.MaxRunSeconds)));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

        var killed = false;
        try
        {
            await process.WaitForExitAsync(linked.Token);
        }
        catch (OperationCanceledException)
        {
            killed = true;
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Already gone.
            }

            try { await process.WaitForExitAsync(CancellationToken.None); } catch { /* ignore */ }
        }

        var elapsed = (int)(DateTime.UtcNow - started).TotalSeconds;
        var body = captured.ToString();

        RunOutcome outcome;
        if (killed)
        {
            var reason = ct.IsCancellationRequested
                ? $"Stopped by hand after {elapsed}s."
                : $"Stopped after {elapsed}s: the worker puts a task back in the queue at 400s, so the run is cut before that and reported as failed.";
            outcome = new RunOutcome(false, "failed", $"{Prefix(refreshLine)}{reason}\n\n{body}", -1, sandboxed);
        }
        else
        {
            var code = process.ExitCode;
            var ok = code == 0;
            var output = string.IsNullOrWhiteSpace(body) ? "(the runner printed nothing)" : body;
            outcome = new RunOutcome(ok, ok ? "done" : "failed", $"{Prefix(refreshLine)}exit {code} in {elapsed}s\n\n{output}", code, sandboxed);
        }

        // Now that nothing is reading the checkout, bring it up to date for the next task. The run's
        // own token is ignored here on purpose: a cancelled run still leaves a stale checkout behind.
        if (!readOnly)
        {
            try { await DocuRefresh.RunAsync(_settings, log, CancellationToken.None); }
            catch (Exception ex) { log?.Invoke($"docu: skipped ({ex.GetType().Name})"); }
        }

        return outcome;
    }

    /// <summary>
    /// The update line rides at the top of the task output, so the result the worker receives says
    /// which commit the task actually ran on even when nobody is watching the window.
    /// </summary>
    private static string Prefix(string line)
        => string.IsNullOrWhiteSpace(line) ? "" : line + "\n\n";

    /// <summary>
    /// Builds the runner's argument list. The task text is handed over as one argument after
    /// "--", so a prompt that begins with a dash ("-n ...", "--help ...") is read as text by the
    /// runner instead of being parsed as a flag. Splitting the prompt on whitespace is what broke
    /// every task whose first word started with a dash: OpenCode answered "Unrecognized flag".
    /// </summary>
    private static List<string> BuildArguments(string template, string prompt)
    {
        const string slot = "{prompt}";
        var parts = SplitArguments(template);
        var arguments = new List<string>();

        foreach (var part in parts)
        {
            if (part == slot)
            {
                arguments.Add("--");
                arguments.Add(prompt);
            }
            else
            {
                arguments.Add(part);
            }
        }

        if (!parts.Contains(slot))
        {
            arguments.Add("--");
            arguments.Add(prompt);
        }

        return arguments;
    }

    private static List<string> SplitArguments(string template)
    {
        // Simple whitespace split with double-quote support: enough for a runner command line.
        var result = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        foreach (var ch in template)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            current.Append(ch);
        }

        if (current.Length > 0) result.Add(current.ToString());
        return result;
    }
}
