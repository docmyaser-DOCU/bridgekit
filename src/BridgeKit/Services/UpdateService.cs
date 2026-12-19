using System;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BridgeKit.Services;

/// <summary>
/// A failed update check that carries the facts the user needs to see: the HTTP status, the exact
/// path that was asked for, and whether a token went with it.
/// </summary>
public sealed class UpdateCheckException : Exception
{
    public UpdateCheckException(string message, int statusCode, string repo, string path, bool tokenSent)
        : base(message)
    {
        StatusCode = statusCode;
        Repo = repo;
        Path = path;
        TokenSent = tokenSent;
    }

    public int StatusCode { get; }
    public string Repo { get; }
    public string Path { get; }
    public bool TokenSent { get; }
}

public sealed record UpdateInfo(
    string Version,
    string Tag,
    string PageUrl,
    string? AssetUrl,
    string? AssetApiUrl,
    string? AssetName,
    string? Sha256,
    string Notes);

/// <summary>
/// The Update button. Releases live in the app's own GitHub repo; each release carries a
/// linux-x64 tarball built by build.sh. The app compares the newest tag with its own version,
/// downloads the tarball, checks its SHA-256, unpacks it next to the running copy and swaps the
/// directory over after the process exits. The repo is private today, so a token can be stored
/// in settings for the check and the download.
/// </summary>
public sealed class UpdateService : IDisposable
{
    /// <summary>The version this binary was built as (build.sh passes -p:Version).</summary>
    public static string CurrentVersion
    {
        get
        {
            var info = typeof(UpdateService).Assembly
                .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            return string.IsNullOrWhiteSpace(info) ? "0.0.0" : info.Split('+')[0];
        }
    }

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(60) };

    public void Dispose() => _http.Dispose();

    public async Task<UpdateInfo?> CheckAsync(AppSettings settings, CancellationToken ct)
    {
        var repo = (settings.UpdateRepo ?? "").Trim();
        if (repo.Length == 0) throw new InvalidOperationException("Update repo is not set.");

        var path = $"/repos/{repo}/releases/latest";
        var tokenSent = !string.IsNullOrWhiteSpace(settings.UpdateToken);
        var tokenNote = tokenSent ? "a token was sent" : "no token was sent";

        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com" + path);
        request.Headers.TryAddWithoutValidation("accept", "application/vnd.github+json");
        request.Headers.TryAddWithoutValidation("user-agent", $"wasla/{CurrentVersion}");
        if (tokenSent)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.UpdateToken.Trim());
        }

        using var response = await _http.SendAsync(request, ct);
        var status = (int)response.StatusCode;

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            var why = tokenSent
                ? "a token was sent, so that token is not accepted for this repo: it has expired, been revoked, or is scoped to a different repository"
                : "the repo is private, and GitHub answers 404 to an anonymous request";
            throw new UpdateCheckException(
                $"No release found for {repo}. HTTP 404 on GET {path} ({why}).", status, repo, path, tokenSent);
        }

        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized ||
            response.StatusCode == System.Net.HttpStatusCode.Forbidden)
        {
            var why = tokenSent
                ? "the token was not accepted: it has expired, been revoked, or lacks Contents: read on this repo"
                : "the repo is private, so save a read token for it first";
            throw new UpdateCheckException(
                $"The update check was refused. HTTP {status} on GET {path} ({why}; {tokenNote}).", status, repo, path, tokenSent);
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new UpdateCheckException(
                $"The update check failed. HTTP {status} on GET {path} ({tokenNote}).", status, repo, path, tokenSent);
        }

        var json = await response.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
        var pageUrl = root.TryGetProperty("html_url", out var h) ? h.GetString() ?? "" : "";
        var notes = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";

        string? assetUrl = null, assetApiUrl = null, assetName = null, sha = null;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                if (!name.Contains("linux-x64", StringComparison.OrdinalIgnoreCase)) continue;
                if (!name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)) continue;

                assetUrl = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                assetApiUrl = asset.TryGetProperty("url", out var au) ? au.GetString() : null;
                assetName = name;
                if (asset.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String)
                {
                    var digest = d.GetString() ?? "";
                    if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) sha = digest[7..];
                }

                break;
            }
        }

        return new UpdateInfo(tag.TrimStart('v', 'V'), tag, pageUrl, assetUrl, assetApiUrl, assetName, sha, notes);
    }

    public static bool IsNewer(string candidate, string current)
    {
        static Version Parse(string v)
        {
            var clean = v.TrimStart('v', 'V').Split('-', '+')[0];
            return Version.TryParse(clean, out var parsed) ? parsed : new Version(0, 0);
        }

        return Parse(candidate) > Parse(current);
    }

    public async Task<string> DownloadAndStageAsync(UpdateInfo info, AppSettings settings, Action<string> log, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(info.AssetUrl) && string.IsNullOrWhiteSpace(info.AssetApiUrl))
            throw new InvalidOperationException("That release has no linux-x64 tarball.");

        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".local", "share", "bridgekit", "updates", info.Version);
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        Directory.CreateDirectory(root);

        var tarball = Path.Combine(root, info.AssetName ?? "bridgekit.tar.gz");

        // On a private repo the public download URL answers 404 to a token; the API asset URL
        // with Accept: application/octet-stream is the route that works for both cases.
        var hasToken = !string.IsNullOrWhiteSpace(settings.UpdateToken);
        var downloadUrl = hasToken && !string.IsNullOrWhiteSpace(info.AssetApiUrl)
            ? info.AssetApiUrl!
            : info.AssetUrl!;
        log($"downloading {downloadUrl}");

        // GitHub answers the asset route with a redirect to a signed storage URL. The token must
        // not follow it there (the storage host rejects a request that carries both), so redirects
        // are followed by hand and only the first hop is authenticated.
        using (var handler = new HttpClientHandler { AllowAutoRedirect = false })
        using (var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) })
        {
            var first = new HttpRequestMessage(HttpMethod.Get, downloadUrl);
            // GitHub's API answers 403 to a request with no User-Agent; the check sets one, so must this.
            first.Headers.TryAddWithoutValidation("user-agent", $"wasla/{CurrentVersion}");
            if (hasToken)
            {
                first.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.UpdateToken.Trim());
                first.Headers.TryAddWithoutValidation("accept", "application/octet-stream");
            }

            var response = await http.SendAsync(first, HttpCompletionOption.ResponseHeadersRead, ct);
            var hops = 0;
            while ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && hops++ < 5)
            {
                var location = response.Headers.Location;
                if (location is null) break;

                var next = new HttpRequestMessage(HttpMethod.Get, location);
                next.Headers.TryAddWithoutValidation("accept", "application/octet-stream");
                response.Dispose();
                response = await http.SendAsync(next, HttpCompletionOption.ResponseHeadersRead, ct);
            }

            using (response)
            {
                response.EnsureSuccessStatusCode();
                await using var file = File.Create(tarball);
                await response.Content.CopyToAsync(file, ct);
            }
        }

        if (!string.IsNullOrWhiteSpace(info.Sha256))
        {
            await using var stream = File.OpenRead(tarball);
            var hash = await SHA256.HashDataAsync(stream, ct);
            var actual = Convert.ToHexString(hash).ToLowerInvariant();
            if (!string.Equals(actual, info.Sha256.ToLowerInvariant(), StringComparison.Ordinal))
                throw new InvalidOperationException($"SHA-256 mismatch: got {actual}, expected {info.Sha256}.");
            log("sha256 verified");
        }
        else
        {
            log("no digest on the release asset, skipping the checksum check");
        }

        var extractDir = Path.Combine(root, "app");
        Directory.CreateDirectory(extractDir);
        await using (var stream = File.OpenRead(tarball))
        {
            using var gzip = new GZipStream(stream, CompressionMode.Decompress);
            await Task.Run(() => TarFile.ExtractToDirectory(gzip, extractDir, overwriteFiles: true), ct);
        }

        var executable = FindExecutable(extractDir);
        if (executable is null) throw new InvalidOperationException($"The tarball does not contain a {ExeName} executable.");

        log($"staged at {Path.GetDirectoryName(executable)}");
        return Path.GetDirectoryName(executable)!;
    }

    /// <summary>The file name this copy runs as, so a renamed build still finds itself in a tarball.</summary>
    private static string ExeName => Path.GetFileName(Environment.ProcessPath ?? "wasla");

    private static string? FindExecutable(string dir)
    {
        foreach (var candidate in Directory.EnumerateFiles(dir, ExeName, SearchOption.AllDirectories))
        {
            return candidate;
        }

        return null;
    }

    /// <summary>
    /// Hands the swap to a small shell script: it waits for this process to exit, moves the old
    /// directory aside, puts the new one in its place and starts it again.
    /// </summary>
    public static void LaunchSwap(string stagedDir, string currentDir, Action<string> log)
    {
        var script = Path.Combine(Path.GetTempPath(), $"wasla-update-{DateTime.UtcNow:HHmmss}.sh");
        var exe = Path.GetFileName(Environment.ProcessPath ?? "wasla");
        var backup = currentDir.TrimEnd('/') + ".old";
        var body = $"""
            #!/bin/bash
            set -e
            pid=$1
            while kill -0 "$pid" 2>/dev/null; do sleep 0.3; done
            rm -rf "{backup}"
            mv "{currentDir}" "{backup}"
            cp -a "{stagedDir}" "{currentDir}"
            rm -rf "{backup}"
            nohup "{currentDir}/{exe}" >/dev/null 2>&1 &
            """;
        File.WriteAllText(script, body);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var startInfo = new ProcessStartInfo("/bin/bash")
        {
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add(script);
        startInfo.ArgumentList.Add(Environment.ProcessId.ToString());
        Process.Start(startInfo);
        log("update staged; the app will restart into the new version");
    }
}

