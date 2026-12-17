using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace BridgeKit.Services;

/// <summary>One task as this machine saw it.</summary>
public sealed class JobRecord
{
    public string Id { get; set; } = "";
    public string Prompt { get; set; } = "";
    public string State { get; set; } = "queued";
    public string? QueuedAt { get; set; }
    public string? StartedAt { get; set; }
    public string? FinishedAt { get; set; }
    public int DurationSeconds { get; set; }
    public bool Sandboxed { get; set; }
    public string Out { get; set; } = "";
}

/// <summary>
/// Local task list. The bridge can only see tasks it claimed, so the list is built from
/// claim responses and kept on disk between runs.
/// </summary>
public sealed class JobStore
{
    private const int Keep = 200;
    private readonly List<JobRecord> _items = new();

    public static string FilePath => Path.Combine(SettingsStore.ConfigDir, "jobs.json");

    public IReadOnlyList<JobRecord> Items => _items;

    public static JobStore Load()
    {
        var store = new JobStore();
        try
        {
            if (File.Exists(FilePath))
            {
                var loaded = JsonSerializer.Deserialize<List<JobRecord>>(File.ReadAllText(FilePath));
                if (loaded is not null) store._items.AddRange(loaded);
            }
        }
        catch
        {
            // A corrupt history must not block the app.
        }

        return store;
    }

    public JobRecord Start(BridgeJob job)
    {
        var existing = _items.FirstOrDefault(i => i.Id == job.Id);
        if (existing is not null) _items.Remove(existing);

        var record = new JobRecord
        {
            Id = job.Id,
            Prompt = job.Prompt,
            State = "running",
            QueuedAt = job.QueuedAt,
            StartedAt = DateTime.UtcNow.ToString("o"),
        };

        _items.Insert(0, record);
        Trim();
        Save();
        return record;
    }

    public void Finish(string id, string state, string output, int durationSeconds, bool sandboxed)
    {
        var record = _items.FirstOrDefault(i => i.Id == id);
        if (record is null) return;

        record.State = state;
        record.Out = BridgeClient.Trim(output, 8000);
        record.FinishedAt = DateTime.UtcNow.ToString("o");
        record.DurationSeconds = durationSeconds;
        record.Sandboxed = sandboxed;
        Save();
    }

    public void Clear()
    {
        _items.Clear();
        Save();
    }

    private void Trim()
    {
        if (_items.Count > Keep) _items.RemoveRange(Keep, _items.Count - Keep);
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(SettingsStore.ConfigDir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(_items, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // History is a convenience; never fail the run because of it.
        }
    }
}
