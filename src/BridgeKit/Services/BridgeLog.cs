using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace BridgeKit.Services;

/// <summary>
/// The bridge keeps a small log on disk so a session that dies leaves a trace.
///
/// Everything that changes the polling state, every failed request and every unhandled exception
/// lands here with a timestamp. Without it, the only evidence of a crash was a frozen heartbeat on
/// the server and nobody could say when or why the app stopped.
/// </summary>
public static class BridgeLog
{
    private const long RotateBytes = 512 * 1024;
    private const int KeepErrors = 10;
    private static readonly object Gate = new();
    private static readonly LinkedList<string> Errors = new();

    public static string FilePath => Path.Combine(SettingsStore.ConfigDir, "bridge.log");
    private static string PreviousPath => FilePath + ".1";

    /// <summary>The last <see cref="KeepErrors"/> problems, newest first, for the Run screen.</summary>
    public static IReadOnlyList<string> RecentErrors
    {
        get
        {
            lock (Gate)
            {
                var copy = new List<string>(Errors.Count);
                foreach (var line in Errors) copy.Add(line);
                return copy;
            }
        }
    }

    /// <summary>A state change or a fact worth keeping: polling started, stopped, restarted.</summary>
    public static void Write(string message) => Append("info", message, false);

    /// <summary>A problem: a failed claim, a rejected key, an exception. Also kept in memory.</summary>
    public static void Problem(string message) => Append("error", message, true);

    private static void Append(string kind, string message, bool keep)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{kind}] {message}";
        lock (Gate)
        {
            if (keep)
            {
                Errors.AddFirst(line);
                while (Errors.Count > KeepErrors) Errors.RemoveLast();
            }

            try
            {
                Directory.CreateDirectory(SettingsStore.ConfigDir);
                Rotate();
                File.AppendAllText(FilePath, line + Environment.NewLine, Encoding.UTF8);
                TryRestrict();
            }
            catch
            {
                // A log that cannot be written must never take the app down with it.
            }
        }
    }

    private static void Rotate()
    {
        try
        {
            var info = new FileInfo(FilePath);
            if (!info.Exists || info.Length < RotateBytes) return;
            if (File.Exists(PreviousPath)) File.Delete(PreviousPath);
            File.Move(FilePath, PreviousPath);
        }
        catch
        {
            // Best effort: rotation failing is not a reason to lose the new line.
        }
    }

    private static void TryRestrict()
    {
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        catch
        {
            // Best effort.
        }
    }
}
