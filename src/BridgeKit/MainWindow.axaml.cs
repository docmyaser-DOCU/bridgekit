using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;
using BridgeKit.Services;

namespace BridgeKit;

public sealed class CheckRow
{
    public required string Name { get; init; }
    public required string Detail { get; init; }
    public required IBrush Brush { get; init; }
}

public sealed class JobRow
{
    public required string Id { get; init; }
    public required string State { get; init; }
    public required string When { get; init; }
    public required string Duration { get; init; }
    public required string Prompt { get; init; }
    public required IBrush Brush { get; init; }
}

/// <summary>
/// One task's block in the run log. When a new task starts, the previous block collapses to a
/// single line, so a failure can never be read next to the success that came before it.
/// </summary>
public sealed class LogBlock
{
    public required string Title { get; init; }
    public StringBuilder Lines { get; } = new();
    public bool Collapsed { get; set; }
    public string Summary { get; set; } = "";
}

public partial class MainWindow : Window
{
    private static readonly IBrush Green = new SolidColorBrush(Color.Parse("#3DD68C"));
    private static readonly IBrush Amber = new SolidColorBrush(Color.Parse("#E3B341"));
    private static readonly IBrush Red = new SolidColorBrush(Color.Parse("#F07178"));
    private static readonly IBrush Grey = new SolidColorBrush(Color.Parse("#5B6472"));
    private static readonly IBrush Hint = new SolidColorBrush(Color.Parse("#7C8899"));

    private readonly ObservableCollection<CheckRow> _checks = new();
    private readonly ObservableCollection<JobRow> _jobs = new();
    private readonly List<LogBlock> _blocks = new();
    private LogBlock? _activeBlock;
    private DispatcherTimer? _statusTimer;
    private DispatcherTimer? _scrollTimer;
    private bool _runnerBlocked;
    private string _runState = "ready, not polling";
    private IBrush _runBrush = Grey;

    private AppSettings _settings;
    private JobStore _store;

    private CancellationTokenSource? _pollCts;
    private CancellationTokenSource? _runCts;
    private BridgeJob? _current;
    private DateTime _runStarted;
    private DispatcherTimer? _timer;
    private UpdateInfo? _pendingUpdate;
    private bool _polling;

    private byte[]? _vaultKey;
    private byte[] _vaultSalt = Array.Empty<byte>();
    private int _vaultIterations = SecretVault.DefaultIterations;
    private bool _locked;
    private bool _loadingFields;
    private DateTime? _savedAt;
    private string? _lastSummary;

    public MainWindow()
    {
        InitializeComponent();

        _settings = SettingsStore.Load();
        _store = JobStore.Load();

        ChecksList.ItemsSource = _checks;
        JobsList.ItemsSource = _jobs;

        VersionText.Text = $"v{UpdateService.CurrentVersion} · linux-x64";
        UpdateVersionText.Text = UpdateService.CurrentVersion;
        UpdatePathText.Text = AppContext.BaseDirectory.TrimEnd('/');
        LoadFields();
        RunChecks();
        RefreshJobs();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) =>
        {
            if (_current is not null)
            {
                var elapsed = (int)(DateTime.UtcNow - _runStarted).TotalSeconds;
                ElapsedBar.Maximum = Math.Max(1, _settings.MaxRunSeconds);
                ElapsedBar.Value = Math.Min(elapsed, _settings.MaxRunSeconds);
                ElapsedText.Text = $"{elapsed}s";
            }
        };
        _timer.Start();
        RenderLog();
        UpdateSavedIndicators();
        EnsureLauncher();
        _ = UpdateStorageLineAsync();

        Closing += (_, _) => StopPolling();

        ApplyVaultState();

        if (_settings.AutoStart && !string.IsNullOrWhiteSpace(_settings.RunKey))
        {
            _ = StartPollingAsync();
        }
    }

    // ---------- settings ----------

    private void LoadFields()
    {
        _loadingFields = true;
        BaseUrlBox.Text = _settings.BaseUrl;
        KeyBox.Text = _settings.RunKey;
        PollBox.Text = _settings.PollSeconds.ToString(CultureInfo.InvariantCulture);
        RunnerBox.Text = _settings.OpenCodeCommand;
        ArgsBox.Text = _settings.OpenCodeArgs;
        WorkDirBox.Text = _settings.WorkspaceDir;
        MaxRunBox.Text = _settings.MaxRunSeconds.ToString(CultureInfo.InvariantCulture);
        SandboxBox.IsChecked = _settings.UseSandbox;
        AllowCommandsBox.IsChecked = _settings.AllowCommands;
        AutoStartBox.IsChecked = _settings.AutoStart;
        UpdateTokenBox.Text = _settings.UpdateToken;
        KeyringBox.IsChecked = _settings.RememberOnThisComputer;
        _loadingFields = false;
        UpdateSignInHint();
        UpdateSavedIndicators();
    }

    private bool IsSetUp =>
        (KeyBox.Text ?? _settings.RunKey ?? "").Trim().Length > 0 &&
        BridgeClient.Normalize(BaseUrlBox.Text ?? _settings.BaseUrl ?? "").Length > 0;

    private void UpdateSignInHint()
    {
        var seconds = ParseInt(PollBox.Text, _settings.PollSeconds, 3, 3600);
        SignInHint.Text = $"This machine checks for work every {seconds} seconds. Nothing connects to it.";
    }

    private void Field_Changed(object? sender, TextChangedEventArgs e)
    {
        if (_loadingFields) return;
        UpdateSignInHint();
        UpdateSavedIndicators();
    }

    private bool FieldsMatchSaved() =>
        BridgeClient.Normalize(BaseUrlBox.Text ?? "") == _settings.BaseUrl &&
        (KeyBox.Text ?? "").Trim() == _settings.RunKey &&
        ParseInt(PollBox.Text, _settings.PollSeconds, 3, 3600) == _settings.PollSeconds &&
        (RunnerBox.Text ?? "").Trim() == _settings.OpenCodeCommand &&
        (ArgsBox.Text ?? "").Trim() == _settings.OpenCodeArgs &&
        (WorkDirBox.Text ?? "").Trim() == _settings.WorkspaceDir &&
        ParseInt(MaxRunBox.Text, _settings.MaxRunSeconds, 30, 400) == _settings.MaxRunSeconds &&
        (UpdateTokenBox.Text ?? "").Trim() == _settings.UpdateToken;

    /// <summary>
    /// "Saved" is a claim about the fields on screen, so it only appears once the fields that make
    /// the app usable are actually there. A green Saved next to an empty run key reads as "set up"
    /// when nothing is set up.
    /// </summary>
    /// <summary>
    /// Preparation has its own fields, so it gets its own answer. A pending edit on Status is not
    /// an unsaved change on Preparation, and saying it is would put a filled Save next to Run checks.
    /// </summary>
    private bool PrepFieldsMatchSaved() =>
        (RunnerBox.Text ?? "").Trim() == _settings.OpenCodeCommand &&
        (ArgsBox.Text ?? "").Trim() == _settings.OpenCodeArgs &&
        (WorkDirBox.Text ?? "").Trim() == _settings.WorkspaceDir &&
        ParseInt(MaxRunBox.Text, _settings.MaxRunSeconds, 30, 400) == _settings.MaxRunSeconds;

    private void UpdateSavedIndicators()
    {
        if (!IsSetUp)
        {
            SaveStateText.Text = "Not saved";
            SaveStateText.Foreground = Hint;
            SetSaveVisual(true);
            SetPrimary(RunChecksButton, false);
            UpdateHeadline();
            return;
        }

        var stamp = _savedAt is null ? "Saved" : $"Saved · {_savedAt:HH:mm:ss}";

        if (FieldsMatchSaved())
        {
            SaveStateText.Text = stamp;
            SaveStateText.Foreground = Green;
            SetSaveVisual(true);
            SetPrimary(RunChecksButton, true);
        }
        else
        {
            SaveStateText.Text = "Unsaved changes";
            SaveStateText.Foreground = Amber;
            SetSaveVisual(false);
            SetPrimary(RunChecksButton, false);
        }

        UpdateHeadline();
    }

    /// <summary>
    /// A primary (filled) button means "there is something to save". Once the save lands the
    /// buttons go back to the neutral style and the line next to them carries the confirmation,
    /// so a filled button never sits there looking pending. Save sign-in is never primary: one
    /// filled button per screen, and on Status that is Save.
    /// </summary>
    private void SetSaveVisual(bool saved) => SetPrimary(SaveButton, !saved);

    private static void SetPrimary(Button? button, bool primary)
    {
        if (button is null) return;
        var hasPrimary = button.Classes.Contains("primary");
        if (primary && !hasPrimary) button.Classes.Add("primary");
        else if (!primary && hasPrimary) button.Classes.Remove("primary");
    }

    private void MarkDirty() => UpdateSavedIndicators();

    private void ShowSaved(DateTime at)
    {
        _savedAt = at;
        UpdateSavedIndicators();
    }

    private void Save_Click(object? sender, RoutedEventArgs e)
    {
        ReadFieldsIntoSettings();
        SettingsStore.Save(_settings);
        var note = PersistSecrets();
        ShowSaved(DateTime.Now);
        SetStatus(note);
        RunChecks();
    }

    /// <summary>
    /// The update token is a credential, so it never goes into settings.json: it is kept only in
    /// the encrypted vault. Save therefore has to write the vault as well, otherwise a token the
    /// user just typed looks saved and is gone at the next start.
    /// </summary>
    private string PersistSecrets(bool fromSignIn = false)
    {
        var lead = fromSignIn ? "Sign-in saved encrypted" : "Settings saved";
        var settingsOnly = lead + " to ~/.config/bridgekit/settings.json.";
        var token = (_settings.UpdateToken ?? "").Trim();
        var hasToken = token.Length > 0;

        if (_vaultKey is null)
        {
            if (!hasToken) return settingsOnly;

            VaultStatus.Foreground = Amber;
            VaultStatus.Text = "The update token is not stored yet: it is only ever kept in the encrypted vault, and no saved sign-in is open. Choose a passphrase below and press Save sign-in (encrypted).";
            return lead + ", but the update token is not stored: it needs an unlocked saved sign-in.";
        }

        // An empty field is a deliberate clear, so the vault is written either way.
        SecretVault.Save(_vaultKey, _vaultSalt, _vaultIterations,
            new SecretVault.Payload(_settings.RunKey ?? "", token));

        VaultStatus.Foreground = Green;
        VaultStatus.Text = hasToken
            ? $"Saved · {DateTime.Now:HH:mm:ss} — the run key and the update token are sealed in the vault."
            : $"Saved · {DateTime.Now:HH:mm:ss} — the run key is sealed in the vault, and no update token is stored.";
        VaultStateText.Text = $"Saved · {DateTime.Now:HH:mm:ss}";
        VaultStateText.Foreground = Green;
        UpdatePassphraseCard(true);

        return hasToken
            ? lead + "; the run key and the update token are saved encrypted in the vault."
            : lead + "; the run key is saved encrypted in the vault, and the stored update token is cleared.";
    }

    private void ReadFieldsIntoSettings()
    {
        _settings.BaseUrl = BridgeClient.Normalize(BaseUrlBox.Text ?? "");
        _settings.RunKey = (KeyBox.Text ?? "").Trim();
        _settings.PollSeconds = ParseInt(PollBox.Text, _settings.PollSeconds, 3, 3600);
        _settings.OpenCodeCommand = (RunnerBox.Text ?? "").Trim();
        _settings.OpenCodeArgs = (ArgsBox.Text ?? "").Trim();
        _settings.WorkspaceDir = (WorkDirBox.Text ?? "").Trim();
        _settings.MaxRunSeconds = ParseInt(MaxRunBox.Text, _settings.MaxRunSeconds, 30, 400);
        _settings.UseSandbox = SandboxBox.IsChecked == true;
        _settings.AllowCommands = AllowCommandsBox.IsChecked == true;
        _settings.AutoStart = AutoStartBox.IsChecked == true;
        _settings.UpdateToken = (UpdateTokenBox.Text ?? "").Trim();
    }

    private static int ParseInt(string? text, int fallback, int min, int max)
    {
        if (!int.TryParse((text ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            return fallback;
        return Math.Clamp(value, min, max);
    }

    private BridgeClient BuildClient() => new(_settings.BaseUrl, _settings.RunKey);

    // ---------- status ----------

    /// <summary>
    /// The footer is a status line, not a permanent panel: it says what just happened and then
    /// leaves. Anything that must stay visible lives on the screen it belongs to.
    /// </summary>
    private void SetStatus(string text)
    {
        FooterText.Text = text;
        _statusTimer?.Stop();
        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _statusTimer.Tick += (_, _) =>
        {
            _statusTimer?.Stop();
            FooterText.Text = "";
        };
        _statusTimer.Start();
    }

    /// <summary>
    /// Writes a desktop entry that points at the folder this copy runs from, so the menu and the
    /// panel launcher always open the newest copy. No root, no user commands.
    /// </summary>
    private void EnsureLauncher()
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".local", "share", "applications");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "bridgekit.desktop");
            var exe = Path.Combine(AppContext.BaseDirectory.TrimEnd('/'), "BridgeKit");
            var body = string.Join("\n", new[]
            {
                "[Desktop Entry]",
                "Type=Application",
                "Name=Bridge Kit",
                "Comment=Runs tasks from the worker on this machine",
                $"Exec={exe}",
                "Terminal=false",
                "Categories=Utility;",
                "StartupWMClass=BridgeKit",
                "",
            });
            if (File.Exists(file) && File.ReadAllText(file) == body) return;
            File.WriteAllText(file, body);
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            AppendLog($"launcher points at {exe}");
        }
        catch (Exception ex)
        {
            AppendLog("launcher not written: " + ex.Message);
        }
    }

    /// <summary>
    /// One line that answers "where is my key kept" without a terminal: the keyring, or the
    /// passphrase only, with the reason the keyring was not used.
    /// </summary>
    private async Task UpdateStorageLineAsync()
    {
        if (!_settings.RememberOnThisComputer)
        {
            StorageText.Foreground = Hint;
            StorageText.Text = "Storage: passphrase only — the keyring is turned off";
            return;
        }

        StorageText.Foreground = Hint;
        StorageText.Text = "Storage: checking the system keyring…";

        string? key = null;
        try
        {
            var probe = Task.Run(Keyring.TryGetKey);
            if (await Task.WhenAny(probe, Task.Delay(TimeSpan.FromSeconds(4))) == probe)
                key = await probe;
        }
        catch
        {
            key = null;
        }

        if (!string.IsNullOrWhiteSpace(key))
        {
            StorageText.Foreground = Green;
            StorageText.Text = "Storage: system keyring — this computer opens the sign-in without asking";
            AppendLog("storage: the vault key is in the system keyring");
            return;
        }

        StorageText.Foreground = Amber;
        StorageText.Text = "Storage: passphrase only — " + Keyring.Status;
        AppendLog("storage: keyring not used — " + Keyring.Status);
    }

    private void BeginLogBlock(string title)
    {
        _activeBlock = new LogBlock { Title = title };
        _blocks.Add(_activeBlock);
        while (_blocks.Count > 40) _blocks.RemoveAt(0);
    }

    private void CollapseActiveBlock(string summary)
    {
        if (_activeBlock is null) return;
        // A block with no title is not a task (the "polling ..." line that opens the log), so it is
        // dropped rather than folded into a summary line that would read as a task that never ran.
        if (_activeBlock.Title.Length == 0)
        {
            _blocks.Remove(_activeBlock);
            _activeBlock = null;
            return;
        }
        _activeBlock.Summary = summary;
        _activeBlock.Collapsed = true;
        _activeBlock = null;
    }

    private void AppendLog(string line)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => AppendLog(line));
            return;
        }

        if (_activeBlock is null) BeginLogBlock("");
        _activeBlock!.Lines.AppendLine(line);
        RenderLog();
    }

    private void RenderLog()
    {
        var sb = new StringBuilder();
        foreach (var block in _blocks)
        {
            if (block.Collapsed)
            {
                sb.AppendLine(block.Summary);
                continue;
            }

            if (block.Title.Length > 0) sb.AppendLine(block.Title);
            sb.Append(block.Lines);
        }

        var text = sb.ToString();
        LogText.Text = text;
        LogEmptyText.IsVisible = text.Trim().Length == 0;
        ScrollLogToEnd();
    }

    /// <summary>A short ease-out scroll, so a line arriving does not jump the view.</summary>
    private void ScrollLogToEnd()
    {
        var target = Math.Max(0, LogScroll.Extent.Height - LogScroll.Viewport.Height);
        var start = LogScroll.Offset.Y;
        if (Math.Abs(target - start) < 1) return;

        _scrollTimer?.Stop();
        var steps = 9;
        var step = 0;
        _scrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(17) };
        _scrollTimer.Tick += (_, _) =>
        {
            step++;
            var t = Math.Min(1.0, step / (double)steps);
            var eased = 1 - Math.Pow(1 - t, 3);
            var y = start + (target - start) * eased;
            LogScroll.Offset = new Vector(LogScroll.Offset.X, y);
            if (step >= steps) _scrollTimer?.Stop();
        };
        _scrollTimer.Start();
    }

    private async void Test_Click(object? sender, RoutedEventArgs e)
    {
        ReadFieldsIntoSettings();
        TestResultText.Foreground = Hint;
        TestResultText.Text = "checking…";
        try
        {
            using var client = BuildClient();
            await client.PingAsync();
            TestResultText.Foreground = Green;
            TestResultText.Text = "the key was accepted";
            SetStatus($"The worker accepted the run key at {DateTime.Now:HH:mm:ss}. Nothing was claimed by this check.");
        }
        catch (BridgeAuthException)
        {
            TestResultText.Foreground = Red;
            TestResultText.Text = "the key was rejected (403)";
            SetStatus("The worker answered 403. The run key does not match OC_RUN_KEY on the worker.");
        }
        catch (Exception ex)
        {
            TestResultText.Foreground = Red;
            TestResultText.Text = "the worker could not be reached";
            SetStatus(ex.Message);
        }
    }

    // ---------- preparation ----------

    private void Checks_Click(object? sender, RoutedEventArgs e)
    {
        ReadFieldsIntoSettings();
        RunChecks();
    }

    private void RunChecks()
    {
        var runner = new SandboxRunner(_settings);
        _checks.Clear();
        var failing = new List<string>();
        foreach (var check in runner.RunChecks())
        {
            var brush = check.State == "ready" ? Green
                : check.State == "off" ? Grey
                : check.Required ? Red : Amber;
            if (check.Required && check.State != "ready") failing.Add(check.Name);
            _checks.Add(new CheckRow { Name = check.Name, Detail = check.Detail, Brush = brush });
        }

        _runnerBlocked = failing.Count > 0;
        ChecksBlockedText.IsVisible = _runnerBlocked;
        ChecksBlockedText.Text = _runnerBlocked
            ? (failing.Count == 1 && failing[0] == "Runner"
                ? "Running is blocked until the runner is installed."
                : "Running is blocked until these checks pass: " + string.Join(", ", failing) + ".")
            : "";
        UpdateStartStopVisual();
    }

    // ---------- polling ----------

    private async void StartStop_Click(object? sender, RoutedEventArgs e)
    {
        if (_polling) StopPolling();
        else await StartPollingAsync();
    }

    private async Task StartPollingAsync()
    {
        if (_locked)
        {
            SetStatus("Unlock first: the saved sign-in is closed.");
            return;
        }

        ReadFieldsIntoSettings();
        if (string.IsNullOrWhiteSpace(_settings.RunKey))
        {
            SetStatus("Paste the run key on the Preparation screen first.");
            return;
        }

        _polling = true;
        StartStopButton.Content = "Stop polling";
        UpdateStartStopVisual();
        _pollCts = new CancellationTokenSource();
        BeginLogBlock("");
        AppendLog($"polling {BridgeClient.Normalize(_settings.BaseUrl)} every {_settings.PollSeconds}s");
        SetRunState("waiting for work", Amber);

        try
        {
            await PollLoopAsync(_pollCts.Token);
        }
        finally
        {
            _polling = false;
            StartStopButton.Content = "Start polling";
            UpdateStartStopVisual();
            if (_runState is "waiting for work") SetRunState("ready, not polling", Grey);
        }
    }

    private void StopPolling()
    {
        _pollCts?.Cancel();
        _runCts?.Cancel();
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var client = BuildClient();
                var claim = await client.ClaimAsync(ct);

                if (claim.Paused)
                {
                    SetRunState("paused by the worker", Amber);
                }

                LastCheckText.Text = $"Last check {DateTime.Now:HH:mm:ss}";
                if (claim.Paused) LastCheckText.Text += " · the worker is paused";

                if (claim.Job is not null)
                {
                    await RunJobAsync(client, claim.Job, ct);
                }
                else if (!claim.Paused)
                {
                    SetRunState("waiting for work", Amber);
                }
            }
            catch (BridgeAuthException)
            {
                LastCheckText.Text = $"Last check {DateTime.Now:HH:mm:ss} · the worker rejected the run key";
                SetStatus("The worker rejected the run key, so polling stopped. Check OC_RUN_KEY on the worker.");
                AppendLog("claim refused: 403 (key mismatch)");
                StopPolling();
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                LastCheckText.Text = $"Last check {DateTime.Now:HH:mm:ss} · the worker could not be reached";
                AppendLog("claim failed: " + ex.Message);
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(3, _settings.PollSeconds)), ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private static string ShortId(string id) => id.Length <= 6 ? id : "…" + id[^4..];

    private async Task RunJobAsync(BridgeClient client, BridgeJob job, CancellationToken ct)
    {
        // One block per task: the previous task's block becomes a single line before this one
        // starts, so a failure can never sit next to the success that ran before it.
        if (_activeBlock is not null) CollapseActiveBlock(_lastSummary ?? "previous task");
        BeginLogBlock($"--- claimed {job.Id} (attempt {job.Attempt + 1}) ---");

        _current = job;
        _runStarted = DateTime.UtcNow;
        _store.Start(job);
        RefreshJobs();

        JobIdText.Text = job.Id;
        JobPromptText.Text = string.IsNullOrWhiteSpace(job.Cmd) ? job.Prompt : "command: " + job.Cmd;
        JobStateText.IsVisible = false;
        DropButton.IsVisible = true;
        ElapsedBar.Maximum = Math.Max(1, _settings.MaxRunSeconds);
        ElapsedBar.Value = 0;
        ElapsedBar.IsVisible = true;
        ElapsedText.Text = "0s";
        SetRunState("running", Green);
        UpdateLocalRunState();

        var runner = new SandboxRunner(_settings);
        _runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        RunOutcome outcome;
        try
        {
            if (!string.IsNullOrWhiteSpace(job.Cmd))
            {
                // A named command runs in this process, outside the sandbox, and only when the
                // user has turned commands on. The vocabulary lives in CommandRunner.
                outcome = _settings.AllowCommands
                    ? await CommandRunner.RunAsync(job.Cmd!, job.Payload, AppendLog, _runCts.Token)
                    : new RunOutcome(false, "failed",
                        "failed: named commands are off in this app (Advanced -> allow named commands)\n", -1, false);
            }
            else
            {
                outcome = await runner.RunAsync(job.Prompt, AppendLog, _runCts.Token);
            }
        }
        catch (Exception ex)
        {
            outcome = new RunOutcome(false, "failed", "The runner threw: " + ex.Message, -1, false);
        }

        var seconds = (int)(DateTime.UtcNow - _runStarted).TotalSeconds;
        _store.Finish(job.Id, outcome.State, outcome.Output, seconds, outcome.Sandboxed);
        RefreshJobs();

        AppendLog($"--- {outcome.State} in {seconds}s ---");

        // The result must reach the worker even when the run failed, was stopped, or the network
        // hiccuped, so this is the one step that gets retries.
        var published = false;
        for (var attempt = 1; attempt <= 3 && !published; attempt++)
        {
            try
            {
                await client.PublishResultAsync(job.Id, outcome.State, outcome.Output, CancellationToken.None);
                published = true;
                AppendLog($"result published to /api/oc/result ({outcome.State}, {BridgeClient.TrimTail(outcome.Output, 8000).Length} chars)");
            }
            catch (Exception ex)
            {
                AppendLog($"publishing the result failed (attempt {attempt} of 3): {ex.Message}");
                if (attempt < 3) await Task.Delay(2000);
            }
        }

        if (!published)
        {
            SetStatus("The result could not be published after three tries. The worker will put the task back in the queue at 400s.");
        }

        _lastSummary = $"oc-{ShortId(job.Id)} · {outcome.State} in {seconds}s";
        _current = null;
        _runCts?.Dispose();
        _runCts = null;
        DropButton.IsVisible = false;
        ElapsedBar.IsVisible = false;
        SetRunState(outcome.Success ? (_polling ? "waiting for work" : "ready, not polling") : "last task failed",
                    outcome.Success ? Grey : Red);
        JobStateText.Text = published
            ? $"{outcome.State} in {seconds}s · result sent to the worker"
            : $"{outcome.State} in {seconds}s · the result did not reach the worker";
        JobStateText.IsVisible = true;
        ElapsedText.Text = "";
        UpdateLocalRunState();
    }

    private async void Drop_Click(object? sender, RoutedEventArgs e)
    {
        var job = _current;
        _runCts?.Cancel();
        if (job is null) return;

        try
        {
            using var client = BuildClient();
            await client.DropAsync(job.Id);
            AppendLog($"dropped {job.Id} at the worker");
            SetStatus($"Task {job.Id} was dropped.");
        }
        catch (Exception ex)
        {
            AppendLog("drop failed: " + ex.Message);
        }
    }

    private void SetRunState(string text, IBrush brush)
    {
        _runState = text;
        _runBrush = brush;
        RunDot.Fill = brush;
        FadeRunChip(text);
        UpdateHeadline();
    }

    /// <summary>150ms cross-fade on the state chip only. Nothing else in the app animates.</summary>
    private void FadeRunChip(string text)
    {
        RunStrip.Opacity = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            RunStateText.Text = text;
            RunStrip.Opacity = 1;
        };
        timer.Start();
    }

    /// <summary>
    /// The strip is the only place that answers "what is this machine doing". It never says ready
    /// when nothing is set up, and it points at Preparation instead.
    /// </summary>
    private void UpdateHeadline()
    {
        if (!IsSetUp)
        {
            RunDot.Fill = Grey;
            RunStateText.Text = "not set up";
            SetUpButton.IsVisible = true;
            UpdateStartStopVisual();
            return;
        }

        SetUpButton.IsVisible = false;
        if (RunStateText.Text == "not set up")
        {
            RunDot.Fill = Grey;
            RunStateText.Text = "ready, not polling";
        }

        UpdateStartStopVisual();
    }

    private void GoSetup_Click(object? sender, RoutedEventArgs e) => Tabs.SelectedIndex = 2;

    /// <summary>
    /// A filled button means "this is the thing to press". Start polling only earns the fill when
    /// there is a sign-in to poll with and nothing is polling yet.
    /// </summary>
    private void UpdateStartStopVisual()
    {
        var setUp = IsSetUp;
        StartStopButton.IsEnabled = setUp;
        SetPrimary(StartStopButton, setUp && !_polling);
        SetPrimary(SetUpButton, !setUp);
        StartStopHint.Foreground = Amber;
        StartStopHint.IsVisible = !setUp;
    }

    private void PassChange_Click(object? sender, RoutedEventArgs e) => UpdatePassphraseCard(false);

    /// <summary>
    /// A saved passphrase card collapses to its header: the state, Lock now, and a way back in if
    /// he wants to change it. It opens by itself whenever there is nothing saved to open.
    /// </summary>
    private void UpdatePassphraseCard(bool saved)
    {
        PassFields.IsVisible = !saved;
        PassChangeButton.IsVisible = saved;
    }

    private void ShowKey_Changed(object? sender, RoutedEventArgs e)
    {
        KeyBox.PasswordChar = ShowKeyBox.IsChecked == true ? '\0' : '\u25CF';
    }

    private void RefreshLog_Click(object? sender, RoutedEventArgs e) => RenderLog();

    private void OwnPrompt_Changed(object? sender, TextChangedEventArgs e) => UpdateLocalRunState();

    /// <summary>
    /// A local run and a worker task both drive the same runner, so the local button is only live
    /// when nothing is running, and it says why when it is not.
    /// </summary>
    private void UpdateLocalRunState()
    {
        var hasPrompt = (OwnPromptBox.Text ?? "").Trim().Length > 0;
        var busy = _current is not null;
        RunOwnButton.IsEnabled = hasPrompt && !busy;
        LocalRunHint.IsVisible = true;
        LocalRunHint.Foreground = busy ? Amber : Hint;
        LocalRunHint.Text = busy
            ? "A task from the worker is running. Wait for it to finish, or drop it."
            : hasPrompt ? "" : "Type a prompt first";
    }

    private void CheckFolder_Click(object? sender, RoutedEventArgs e)
    {
        var folder = (OwnFolderBox.Text ?? "").Trim();
        if (folder.Length == 0)
        {
            OwnResultBox.Text = "Type the folder path first.";
            return;
        }

        if (!Directory.Exists(folder))
        {
            OwnResultBox.Text = $"No such folder: {folder}";
            return;
        }

        try
        {
            var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Take(2000).Count();
            OwnResultBox.Text = $"Folder is readable: {folder}\n{files} file(s) visible from here. The run gets read-only access to it.";
        }
        catch (Exception ex)
        {
            OwnResultBox.Text = $"The folder could not be read: {ex.Message}";
        }
    }

    private async void RunOwnPrompt_Click(object? sender, RoutedEventArgs e)
    {
        if (_current is not null)
        {
            UpdateLocalRunState();
            return;
        }

        var prompt = (OwnPromptBox.Text ?? "").Trim();
        if (prompt.Length == 0)
        {
            UpdateLocalRunState();
            return;
        }

        var folder = (OwnFolderBox.Text ?? "").Trim();
        if (folder.Length > 0 && !Directory.Exists(folder))
        {
            OwnResultBox.Text = $"No such folder: {folder}";
            return;
        }

        if (_activeBlock is not null) CollapseActiveBlock(_lastSummary ?? "previous run");
        BeginLogBlock("--- local run on this machine ---");

        var runner = new SandboxRunner(_settings);
        var outcome = await runner.RunAsync(prompt, AppendLog, CancellationToken.None,
            workDirOverride: folder.Length > 0 ? folder : null, readOnly: folder.Length > 0);

        _lastSummary = $"local run · {outcome.State}";
    }

    // ---------- tasks ----------

    private void RefreshTasks_Click(object? sender, RoutedEventArgs e)
    {
        ClearConfirm.IsVisible = false;
        RefreshJobs();
    }

    private void ClearTasks_Click(object? sender, RoutedEventArgs e)
    {
        var count = _store.Items.Count;
        if (count == 0) return;
        ClearConfirmText.Text = $"Clear {count} task{(count == 1 ? "" : "s")}? This can't be undone.";
        ClearConfirm.IsVisible = true;
    }

    private void ClearCancel_Click(object? sender, RoutedEventArgs e) => ClearConfirm.IsVisible = false;

    private void ClearYes_Click(object? sender, RoutedEventArgs e)
    {
        _store.Clear();
        ClearConfirm.IsVisible = false;
        RefreshJobs();
        SetStatus("Task history cleared.");
    }

    private static string RelativeWhen(JobRecord job)
    {
        var stamp = job.FinishedAt ?? job.StartedAt ?? job.QueuedAt;
        if (string.IsNullOrWhiteSpace(stamp) || !DateTime.TryParse(stamp, out var at)) return "—";
        var local = at.ToLocalTime();
        var ago = DateTime.Now - local;
        if (ago.TotalMinutes < 1) return "just now";
        if (ago.TotalMinutes < 60) return $"{(int)ago.TotalMinutes} min ago";
        if (local.Date == DateTime.Today) return $"today {local:HH:mm}";
        if (local.Date == DateTime.Today.AddDays(-1)) return $"yesterday {local:HH:mm}";
        return local.ToString("dd MMM HH:mm");
    }

    private void RefreshJobs()
    {
        _jobs.Clear();
        foreach (var job in _store.Items)
        {
            var brush = job.State switch
            {
                "done" => Green,
                "failed" => Red,
                "running" => Amber,
                _ => Grey,
            };

            _jobs.Add(new JobRow
            {
                Id = ShortId(job.Id),
                State = job.State,
                When = RelativeWhen(job),
                Duration = job.DurationSeconds > 0 ? $"{job.DurationSeconds}s" : "—",
                Prompt = job.Prompt.Replace('\n', ' '),
                Brush = brush,
            });
        }

        var done = 0;
        var failed = 0;
        foreach (var job in _store.Items)
        {
            if (job.State == "done") done++;
            else if (job.State == "failed") failed++;
        }

        var count = _store.Items.Count;
        TasksSummary.Text = count == 0
            ? ""
            : $"{count} tasks on this machine · {done} done · {failed} failed";
        TasksEmpty.IsVisible = count == 0;
        ClearButton.IsEnabled = count > 0;
    }

    // ---------- updates ----------

    private async void Update_Click(object? sender, RoutedEventArgs e) => await RunUpdateCheckAsync(sender as Button);

    private async Task RunUpdateCheckAsync(Button? button)
    {
        if (_pendingUpdate is not null)
        {
            await InstallPendingUpdateAsync(button);
            return;
        }

        if (button is not null) button.IsEnabled = false;
        UpdateDetailText.IsVisible = false;
        UpdateMessageText.Foreground = Hint;
        UpdateMessageText.Text = "Checking the update channel…";
        SetStatus("Checking GitHub for a newer release…");
        try
        {
            using var service = new UpdateService();
            var info = await service.CheckAsync(_settings, CancellationToken.None);
            if (info is null)
            {
                UpdateStrip.IsVisible = false;
                UpdateMessageText.Foreground = Red;
                UpdateMessageText.Text = "Couldn't check for updates. This repo is private, so GitHub needs a token, add one below.";
                SetStatus("Update check failed, add a token below.");
                return;
            }

            if (!UpdateService.IsNewer(info.Version, UpdateService.CurrentVersion))
            {
                UpdateStrip.IsVisible = false;
                UpdateMessageText.Foreground = Hint;
                UpdateMessageText.Text = UpdateService.IsNewer(UpdateService.CurrentVersion, info.Version)
                    ? $"You're running a build newer than the latest release ({info.Tag})."
                    : $"You're on the newest version ({info.Tag}).";
                SetStatus("Update check finished: nothing newer to install.");
                return;
            }

            _pendingUpdate = info;
            if (button is not null) button.Content = $"Install v{info.Version}";
            UpdateStripText.Text = $"v{info.Version} is available";
            UpdateStripButton.Content = $"Install v{info.Version}";
            UpdateStrip.IsVisible = true;
            UpdateMessageText.Foreground = Hint;
            UpdateMessageText.Text = $"v{info.Version} is on the update channel. Press the button again to download, verify and install it.";
            SetStatus($"Update check finished: v{info.Version} is available.");
        }
        catch (UpdateCheckException ex)
        {
            UpdateMessageText.Foreground = Red;
            UpdateMessageText.Text = ex.StatusCode == 404
                ? "Couldn't check for updates. This repo is private, so GitHub needs a token, add one below."
                : "Couldn't check for updates. " + ex.Message;
            UpdateDetailText.IsVisible = true;
            UpdateDetailText.Text = $"Details: {ex.Message}";
            SetStatus(ex.StatusCode == 404 ? "Update check failed, add a token below." : "Update check failed.");
        }
        catch (Exception ex)
        {
            UpdateMessageText.Foreground = Red;
            UpdateMessageText.Text = "Couldn't check for updates: " + ex.Message;
            SetStatus("Update check failed.");
        }
        finally
        {
            if (button is not null) button.IsEnabled = true;
        }
    }

    private async Task InstallPendingUpdateAsync(Button? button)
    {
        var info = _pendingUpdate!;
        if (button is not null) button.IsEnabled = false;
        UpdateMessageText.Text = $"Downloading v{info.Version}…";
        UpdateStripText.Text = $"Installing v{info.Version}…";
        UpdateStripButton.IsVisible = false;
        try
        {
            using var service = new UpdateService();
            var staged = await service.DownloadAndStageAsync(info, _settings, AppendLog, CancellationToken.None);
            var currentDir = AppContext.BaseDirectory.TrimEnd('/');
            UpdateService.LaunchSwap(staged, currentDir, AppendLog);
            UpdateMessageText.Text = "Restarting into the new version…";
            await Task.Delay(600);
            Close();
        }
        catch (Exception ex)
        {
            UpdateMessageText.Text = "Update failed: " + ex.Message;
            if (button is not null) button.IsEnabled = true;
        }
    }

    // ---------- saved sign-in (passphrase lock) ----------

    private void ApplyVaultState()
    {
        if (!SecretVault.Exists)
        {
            UnlockUi();
            VaultStateText.Text = "Not saved yet";
            VaultStateText.Foreground = Hint;
            VaultStatus.Text = "No saved sign-in yet. Save one to keep the run key encrypted.";
            return;
        }

        LockUi();

        if (!_settings.RememberOnThisComputer)
        {
            VaultStatus.Text = "Locked. Type your passphrase to open the saved sign-in.";
            return;
        }

        _ = OpenFromKeyringAsync();
    }

    /// <summary>
    /// Launch path: ask the desktop keyring for the vault key. Anything unexpected (no libsecret,
    /// no keyring service, no entry, a key that no longer opens the file) leaves the lock screen
    /// in place and says why, so the passphrase always remains a way in.
    /// </summary>
    private async Task OpenFromKeyringAsync()
    {
        VaultStatus.Foreground = Hint;
        VaultStatus.Text = "Opening the saved sign-in from the system keyring…";

        var lookup = Task.Run(Keyring.TryGetKey);
        if (await Task.WhenAny(lookup, Task.Delay(TimeSpan.FromSeconds(8))) != lookup)
        {
            VaultStatus.Text = "The system keyring did not answer in time, so type the passphrase.";
            UnlockError.Text = VaultStatus.Text;
            UnlockError.IsVisible = true;
            return;
        }

        string? stored;
        try
        {
            stored = await lookup;
        }
        catch
        {
            stored = null;
        }

        if (string.IsNullOrWhiteSpace(stored))
        {
            VaultStatus.Text = Keyring.Status;
            UnlockError.Text = Keyring.Status;
            UnlockError.IsVisible = true;
            return;
        }

        var key = Keyring.FromBase64(stored);
        if (key is null)
        {
            VaultStatus.Text = "The keyring entry is unreadable, so type the passphrase.";
            return;
        }

        var opened = SecretVault.UnlockWithKey(key);
        if (opened is null)
        {
            Keyring.DeleteKey();
            VaultStatus.Text = "The keyring key does not open the saved sign-in any more. Type the passphrase once and it will be remembered again.";
            return;
        }

        ApplyOpened(opened.Value, "Opened from the system keyring. No passphrase was needed.");
    }

    private void ApplyOpened((byte[] Key, byte[] Salt, int Iterations, SecretVault.Payload Payload) opened, string footer)
    {
        _vaultKey = opened.Key;
        _vaultSalt = opened.Salt;
        _vaultIterations = opened.Iterations;
        _settings.RunKey = opened.Payload.RunKey;
        _settings.UpdateToken = opened.Payload.UpdateToken;

        SetKeyFieldSilently(_settings.RunKey);
        _loadingFields = true;
        UpdateTokenBox.Text = _settings.UpdateToken;
        _loadingFields = false;

        UnlockError.IsVisible = false;
        UnlockBox.Text = "";
        UnlockUi();
        VaultStatus.Foreground = Green;
        VaultStatus.Text = "Saved sign-in open. The file on disk stays encrypted.";
        VaultStateText.Text = $"Saved · {DateTime.Now:HH:mm:ss}";
        VaultStateText.Foreground = Green;
        UpdatePassphraseCard(true);
        ShowSaved(DateTime.Now);
        SetStatus(footer);
        SetRunState("ready, not polling", Grey);
        // The run key only exists in memory while the vault is open, so the Preparation checks
        // read "missing" until this point. Re-run them now that it is loaded.
        RunChecks();
        UpdateSavedIndicators();

        _ = AutoCheckForUpdateAsync();
        if (_settings.AutoStart) _ = StartPollingAsync();
    }

    /// <summary>
    /// The strip is only allowed to mention an update when one exists, so the app asks GitHub once
    /// at startup and stays quiet when there is nothing newer.
    /// </summary>
    private async Task AutoCheckForUpdateAsync()
    {
        if (string.IsNullOrWhiteSpace(_settings.UpdateToken)) return;
        try
        {
            using var service = new UpdateService();
            var info = await service.CheckAsync(_settings, CancellationToken.None);
            if (info is null) return;
            if (!UpdateService.IsNewer(info.Version, UpdateService.CurrentVersion)) return;
            _pendingUpdate = info;
            UpdateStripText.Text = $"v{info.Version} is available";
            UpdateStripButton.Content = $"Install v{info.Version}";
            UpdateStrip.IsVisible = true;
            UpdateButton.Content = $"Install v{info.Version}";
            UpdateMessageText.Text = $"v{info.Version} is on the update channel.";
        }
        catch
        {
            // A quiet check never speaks: the button on Advanced is there for a real answer.
        }
    }

    private void AllowCommandsBox_Changed(object? sender, RoutedEventArgs e)
    {
        _settings.AllowCommands = AllowCommandsBox.IsChecked == true;
        SettingsStore.Save(_settings);
    }

    private void KeyringBox_Changed(object? sender, RoutedEventArgs e)
    {
        _settings.RememberOnThisComputer = KeyringBox.IsChecked == true;
        SettingsStore.Save(_settings);
        VaultStatus.Foreground = Hint;

        if (_settings.RememberOnThisComputer)
        {
            VaultStatus.Text = "Remembered on this computer: unlock once with the passphrase and the next launch opens by itself.";
            return;
        }

        _ = Task.Run(() => Keyring.DeleteKey());
        VaultStatus.Text = "Removed from the system keyring: the passphrase will be asked at each launch.";
    }

    private void LockUi()
    {
        VaultStateText.Text = "Locked";
        VaultStateText.Foreground = Amber;
        UpdatePassphraseCard(false);
        _locked = true;
        _vaultKey = null;
        StopPolling();
        LockOverlay.IsVisible = true;
        UnlockError.IsVisible = false;
        UnlockBox.Text = "";
        _settings.RunKey = "";
        SetKeyFieldSilently("");
        SetRunState("locked", Grey);
        UnlockBox.Focus();
    }

    private void SetKeyFieldSilently(string value)
    {
        _loadingFields = true;
        KeyBox.Text = value;
        _loadingFields = false;
    }

    private void UnlockUi()
    {
        _locked = false;
        LockOverlay.IsVisible = false;
    }

    private void ShowPass_Changed(object? sender, RoutedEventArgs e)
    {
        UnlockBox.PasswordChar = ShowPassBox.IsChecked == true ? '\0' : '\u25CF';
    }

    private async void Unlock_Click(object? sender, RoutedEventArgs e)
    {
        var passphrase = UnlockBox.Text ?? "";
        var opened = SecretVault.Unlock(passphrase);

        if (opened is null)
        {
            UnlockError.Text = "The passphrase did not open it, or the file is damaged.";
            UnlockError.IsVisible = true;
            return;
        }

        ApplyOpened(opened.Value, "Unlocked.");

        if (!_settings.RememberOnThisComputer) return;

        var key = Keyring.Base64(opened.Value.Key);
        var stored = await Task.Run(() => Keyring.StoreKey(key));
        VaultStatus.Foreground = stored ? Green : Hint;
        VaultStatus.Text = stored
            ? "Saved sign-in open. The key is in the system keyring, so the next launch opens by itself. The file on disk stays encrypted."
            : "Saved sign-in open. The keyring was not used: " + Keyring.Status;
    }

    private void Forgot_Click(object? sender, RoutedEventArgs e)
    {
        SecretVault.Delete();
        _vaultKey = null;
        _vaultSalt = Array.Empty<byte>();
        _settings.RunKey = "";
        SetKeyFieldSilently("");
        UnlockUi();
        SetRunState("idle", Grey);
        VaultStateText.Text = "Not saved yet";
        VaultStateText.Foreground = Hint;
        UpdatePassphraseCard(false);
        VaultStatus.Text = "Saved sign-in deleted. Paste the run key and save it again with a new passphrase.";
        SetStatus("Sign in again: the old saved sign-in is gone.");
    }

    private void LockNow_Click(object? sender, RoutedEventArgs e)
    {
        LockUi();
        VaultStatus.Text = "Locked. The saved sign-in is still on disk, encrypted.";
    }

    private async void SaveSignIn_Click(object? sender, RoutedEventArgs e)
    {
        VaultStatus.Foreground = Red;
        SetSaveVisual(false);

        var runKey = (KeyBox.Text ?? "").Trim();
        if (runKey.Length == 0)
        {
            VaultStatus.Text = "Nothing saved: paste the run key first.";
            return;
        }

        if (_vaultKey is null)
        {
            var passphrase = NewPassBox.Text ?? "";
            var confirm = ConfirmPassBox.Text ?? "";

            if (passphrase.Length < 8)
            {
                VaultStatus.Text = $"Nothing saved: the passphrase is {passphrase.Length} characters, and it needs at least 8.";
                return;
            }

            if (!string.Equals(passphrase, confirm, StringComparison.Ordinal))
            {
                VaultStatus.Text = "Nothing saved: the two passphrases do not match.";
                return;
            }

            var derived = SecretVault.Derive(passphrase);
            _vaultKey = derived.Key;
            _vaultSalt = derived.Salt;
            _vaultIterations = derived.Iterations;
        }

        _settings.RunKey = runKey;
        // The update token is part of what gets sealed, so this button must read its field too.
        // Sealing the in-memory copy alone silently dropped a token the user had just pasted.
        _settings.UpdateToken = (UpdateTokenBox.Text ?? "").Trim();

        NewPassBox.Text = "";
        ConfirmPassBox.Text = "";
        SettingsStore.Save(_settings);

        SetStatus(PersistSecrets(fromSignIn: true));
        ShowSaved(DateTime.Now);

        if (_settings.RememberOnThisComputer && _vaultKey is not null)
        {
            var key = Keyring.Base64(_vaultKey);
            var stored = await Task.Run(() => Keyring.StoreKey(key));
            VaultStatus.Text += stored
                ? " The key is in the system keyring, so the next launch opens by itself."
                : " " + Keyring.Status;
        }
    }
}
