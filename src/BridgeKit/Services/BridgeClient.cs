using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BridgeKit.Services;

/// <summary>One queued task as the worker hands it out.</summary>
public sealed record BridgeJob(
    string Id,
    string Prompt,
    string State,
    string? QueuedAt,
    string? ClaimedAt,
    int Attempt);

public sealed record ClaimResult(bool Ok, bool Paused, BridgeJob? Job, string Raw);

/// <summary>Thrown when the worker rejects the key (403).</summary>
public sealed class BridgeAuthException : Exception
{
    public BridgeAuthException() : base("The worker rejected the run key (403).") { }
}

/// <summary>
/// The worker contract, exactly as public/_worker.js implements it:
///   POST /api/oc/claim  -> { ok, paused, job|null }
///   POST /api/oc/result -> { ok, id, state, ask }
///   POST /api/oc/drop   -> { ok, id, dropped, replyDropped }
/// Every call carries x-oc-key, must be a POST, and must go to the admin host.
/// The worker stamps oc.hb.v1 on every claim, which is how the app knows the bridge is alive.
/// </summary>
public sealed class BridgeClient : IDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public string BaseUrl { get; set; } = "";
    public string RunKey { get; set; } = "";

    public BridgeClient(string baseUrl, string runKey)
    {
        BaseUrl = Normalize(baseUrl);
        RunKey = runKey ?? "";
    }

    public static string Normalize(string url)
    {
        var value = (url ?? "").Trim();
        if (value.Length == 0) return "";
        if (!value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            value = "https://" + value;
        }

        return value.TrimEnd('/');
    }

    public async Task<ClaimResult> ClaimAsync(CancellationToken ct = default)
    {
        using var response = await PostAsync("/api/oc/claim", null, ct);
        var raw = await response.Content.ReadAsStringAsync(ct);
        if (response.StatusCode == HttpStatusCode.Forbidden) throw new BridgeAuthException();
        EnsureOk(response, raw);

        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(raw) ? "{}" : raw);
        var root = doc.RootElement;
        var paused = root.TryGetProperty("paused", out var p) && p.ValueKind == JsonValueKind.True;

        BridgeJob? job = null;
        if (root.TryGetProperty("job", out var j) && j.ValueKind == JsonValueKind.Object)
        {
            job = new BridgeJob(
                Id: Str(j, "id"),
                Prompt: Str(j, "prompt"),
                State: Str(j, "state", "running"),
                QueuedAt: NullableStr(j, "at"),
                ClaimedAt: NullableStr(j, "claimed_at"),
                Attempt: Int(j, "attempt"));
        }

        return new ClaimResult(true, paused, job, raw);
    }

    public async Task<string> PublishResultAsync(string id, string state, string output, CancellationToken ct = default)
    {
        // The worker stores out up to 8000 characters. Keep the end of a long run, because the
        // tail carries the result and the error; say plainly that the head was dropped.
        var trimmed = TrimTail(output, 8000);
        var body = JsonSerializer.Serialize(new { id, state, @out = trimmed });
        using var response = await PostAsync("/api/oc/result", body, ct);
        var raw = await response.Content.ReadAsStringAsync(ct);
        if (response.StatusCode == HttpStatusCode.Forbidden) throw new BridgeAuthException();
        EnsureOk(response, raw);
        return raw;
    }

    public async Task DropAsync(string id, CancellationToken ct = default)
    {
        var body = JsonSerializer.Serialize(new { id });
        using var response = await PostAsync("/api/oc/drop", body, ct);
        var raw = await response.Content.ReadAsStringAsync(ct);
        if (response.StatusCode == HttpStatusCode.Forbidden) throw new BridgeAuthException();
        EnsureOk(response, raw);
    }

    /// <summary>
    /// Key check that consumes nothing: drop a throwaway id. 403 means the key is wrong,
    /// 200 means the worker accepts us.
    /// </summary>
    public async Task PingAsync(CancellationToken ct = default)
    {
        await DropAsync("__bridgekit_ping__", ct);
    }

    private async Task<HttpResponseMessage> PostAsync(string path, string? jsonBody, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(BaseUrl)) throw new InvalidOperationException("Worker URL is empty.");
        if (string.IsNullOrWhiteSpace(RunKey)) throw new InvalidOperationException("Run key is empty.");

        using var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl + path);
        request.Headers.TryAddWithoutValidation("x-oc-key", RunKey);
        request.Headers.TryAddWithoutValidation("user-agent", $"BridgeKit/{UpdateService.CurrentVersion}");
        if (jsonBody is not null)
        {
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }
        else
        {
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        }

        return await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
    }

    private static void EnsureOk(HttpResponseMessage response, string raw)
    {
        if (response.IsSuccessStatusCode) return;
        var snippet = Trim(raw, 300);
        throw new HttpRequestException($"Worker answered {(int)response.StatusCode}. {snippet}");
    }

    private static string Str(JsonElement e, string name, string fallback = "")
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : fallback;

    private static string? NullableStr(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int Int(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;

    /// <summary>Keep the last <paramref name="max"/> characters, marking what was dropped.</summary>
    public static string TrimTail(string? value, int max)
    {
        var text = value ?? "";
        if (text.Length <= max) return text;

        const string marker = "[... earlier output dropped, showing the end of the run ...]\n";
        var keep = Math.Max(0, max - marker.Length);
        return marker + text[^keep..];
    }

    public static string Trim(string? value, int max)
    {
        var text = value ?? "";
        return text.Length <= max ? text : text[..max];
    }

    public void Dispose() => _http.Dispose();
}
