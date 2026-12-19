using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BridgeKit.Services;

/// <summary>
/// Brings the local DOCU checkout up to date before a task starts.
///
/// It runs outside the sandbox on purpose: the sandbox mounts the whole filesystem read-only and
/// only the work directory writable, so git could never write .git from inside it. The pull
/// itself is deliberately narrow: fetch, look at the tree, and only move when it is clean.
/// Pull only — no rebase, no reset, no stash, no commit, no push, and no other path than
/// <see cref="RepoDir"/>. Nothing here may fail a task: every problem becomes one log line and
/// the run continues on whatever code the laptop already has.
/// </summary>
public static class DocuRefresh
{
    /// <summary>The one repository this touches. Fixed on purpose: it is not a setting.</summary>
    public const string RepoDir = "/home/mohamed/docu";

    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(120);

    public sealed record Result(bool Changed, string Summary);

    public static async Task<Result> RunAsync(AppSettings settings, Action<string> log, CancellationToken ct)
    {
        if (settings is null || !settings.RefreshDocuBeforeRun) return Done(log, "docu: skipped (off)");
        if (!Directory.Exists(RepoDir)) return Done(log, $"docu: skipped (no {RepoDir})");

        var git = SandboxRunner.Which("git");
        if (git is null) return Done(log, "docu: skipped (git is not on PATH)");

        var deadline = DateTime.UtcNow + TotalBudget;

        try
        {
            var head = await GitAsync(git, deadline, ct, "rev-parse", "HEAD");
            if (head.ExitCode != 0) return Done(log, "docu: skipped (not a git repository)");
            var before = head.StdOut.Trim();

            var fetch = await GitAsync(git, deadline, ct, "fetch", "--prune");
            if (fetch.ExitCode != 0) return Done(log, $"docu: skipped (fetch failed: {FirstLine(fetch.StdErr)})");

            var status = await GitAsync(git, deadline, ct, "status", "--porcelain");
            if (status.ExitCode != 0) return Done(log, $"docu: skipped (status failed: {FirstLine(status.StdErr)})");
            var dirty = CountLines(status.StdOut);
            if (dirty > 0)
            {
                var word = dirty == 1 ? "file" : "files";
                return Done(log, $"docu: skipped (local changes: {dirty} {word}) — the task runs on the code that is already there");
            }

            var checkout = await GitAsync(git, deadline, ct, "checkout", "main");
            if (checkout.ExitCode != 0) return Done(log, $"docu: skipped (checkout main failed: {FirstLine(checkout.StdErr)})");

            var pull = await GitAsync(git, deadline, ct, "pull", "--ff-only");
            if (pull.ExitCode != 0) return Done(log, $"docu: skipped (pull --ff-only failed: {FirstLine(pull.StdErr)})");

            var after = (await GitAsync(git, deadline, ct, "rev-parse", "HEAD")).StdOut.Trim();
            if (string.Equals(before, after, StringComparison.Ordinal))
            {
                return Done(log, $"docu: {Short(before)} (already up to date)");
            }

            return new Result(true, Log(log, $"docu: {Short(before)} -> {Short(after)} (ff-only)"));
        }
        catch (Exception ex)
        {
            return Done(log, $"docu: skipped ({ex.GetType().Name}: {FirstLine(ex.Message)})");
        }
    }

    private static Result Done(Action<string> log, string summary) => new(false, Log(log, summary));

    private static string Log(Action<string> log, string line)
    {
        try { log?.Invoke(line); } catch { /* the log is best effort */ }
        return line;
    }

    private sealed record GitResult(int ExitCode, string StdOut, string StdErr);

    /// <summary>
    /// One git command, no shell, fixed argument list. GIT_TERMINAL_PROMPT=0 so a remote that
    /// wants a password fails at once instead of hanging the task behind an invisible prompt.
    /// </summary>
    private static async Task<GitResult> GitAsync(string git, DateTime deadline, CancellationToken ct, params string[] args)
    {
        var remaining = deadline - DateTime.UtcNow;
        if (remaining <= TimeSpan.Zero) throw new TimeoutException("the update step ran out of time");

        var startInfo = new ProcessStartInfo
        {
            FileName = git,
            WorkingDirectory = RepoDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
        };

        startInfo.ArgumentList.Add("-C");
        startInfo.ArgumentList.Add(RepoDir);
        foreach (var arg in args) startInfo.ArgumentList.Add(arg);

        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["GIT_ASKPASS"] = "true";

        using var process = new Process { StartInfo = startInfo };
        process.Start();
        try { process.StandardInput.Close(); } catch { /* git does not read stdin here */ }

        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();

        var limit = remaining < CommandTimeout ? remaining : CommandTimeout;
        using var timeout = new CancellationTokenSource(limit);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

        try
        {
            await process.WaitForExitAsync(linked.Token);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            if (ct.IsCancellationRequested) throw;
            throw new TimeoutException("git did not answer in time");
        }

        var outText = await stdout;
        var errText = await stderr;
        return new GitResult(process.ExitCode, outText, errText);
    }

    private static int CountLines(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var count = 0;
        foreach (var line in text.Split('\n'))
        {
            if (!string.IsNullOrWhiteSpace(line)) count++;
        }

        return count;
    }

    private static string FirstLine(string text)
    {
        var value = (text ?? "").Trim();
        if (value.Length == 0) return "no message";
        var cut = value.IndexOf('\n');
        var line = cut >= 0 ? value[..cut] : value;
        return line.Length > 160 ? line[..160] : line;
    }

    private static string Short(string hash)
    {
        var value = (hash ?? "").Trim();
        return value.Length > 7 ? value[..7] : value;
    }
}
