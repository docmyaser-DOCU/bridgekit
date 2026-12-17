using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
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
    public required string Duration { get; init; }
    public required string Prompt { get; init; }
    public required IBrush Brush { get; init; }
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
    private readonly StringBuilder _log = new();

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
                ElapsedText.Text = $"{elapsed}s of {_settings.MaxRunSeconds}s";
            }
        };
        _timer.Start();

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
        AutoStartBox.IsChecked = _settings.AutoStart;
        UpdateTokenBox.Text = _settings.UpdateToken;
        KeyringBox.IsChecked = _settings.RememberOnThisComputer;
        _loadingFields = false;
        ShowSaved(DateTime.Now);
    }

    private void Field_Changed(object? sender, TextChangedEventArgs e)
    {
        if (_loadingFields) return;

        // A control can raise TextChanged once it is realized, with the value unchanged, so
        // compare against what is stored instead of trusting the event.
        if (FieldsMatchSaved())
        {
            SaveStateText.Text = "Saved";
            SaveStateText.Foreground = Green;
            PrepSaveStateText.Text = "Saved";
            PrepSaveStateText.Foreground = Green;
            return;
        }

        MarkDirty();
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
    /// A primary (filled) button means "there is something to save". Once the save lands the
    /// buttons go back to the neutral style and the line next to them carries the confirmation,
    /// so a filled button never sits there looking pending.
    /// </summary>
    private void SetSaveVisual(bool saved)
    {
        foreach (var button in new[] { SaveButton, PrepSaveButton, SaveSignInButton })
        {
            if (button is null) continue;
            var hasPrimary = button.Classes.Contains("primary");
            if (saved && hasPrimary) button.Classes.Remove("primary");
            else if (!saved && !hasPrimary) button.Classes.Add("primary");
        }
    }

    private void MarkDirty()
    {
        SaveStateText.Text = "Unsaved changes";
        SaveStateText.Foreground = Amber;
        PrepSaveStateText.Text = "Unsaved changes";
        PrepSaveStateText.Foreground = Amber;
        SetSaveVisual(false);
    }

    private void ShowSaved(DateTime at)
    {
        var stamp = $"Saved · {at:HH:mm:ss}";
        SaveStateText.Text = stamp;
        SaveStateText.Foreground = Green;
        PrepSaveStateText.Text = stamp;
        PrepSaveStateText.Foreground = Green;
        SetSaveVisual(true);
    }

    private void Save_Click(object? sender, RoutedEventArgs e)
    {
        ReadFieldsIntoSettings();
        SettingsStore.Save(_settings);
        var note = PersistSecrets();
        ShowSaved(DateTime.Now);
        FooterText.Text = note;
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
            return lead + ", but the update token is not stored: it needs an unlocked saved sign-in. Choose a passphrase and press Save sign-in (encrypted).";
        }

        // An empty field is a deliberate clear, so the vault is written either way.
        SecretVault.Save(_vaultKey, _vaultSalt, _vaultIterations,
            new SecretVault.Payload(_settings.RunKey ?? "", token));

        VaultStatus.Foreground = Green;
        VaultStatus.Text = hasToken
            ? $"Saved · {DateTime.Now:HH:mm:ss} — run key and update token sealed with PBKDF2-SHA256 ({_vaultIterations:N0} rounds) + AES-256-GCM. The passphrase is not stored."
            : $"Saved · {DateTime.Now:HH:mm:ss} — run key sealed with PBKDF2-SHA256 ({_vaultIterations:N0} rounds) + AES-256-GCM, and no update token is stored. The passphrase is not stored.";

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

    private void SetConn(IBrush brush, string text)
    {
        ConnDot.Fill = brush;
        ConnText.Text = text;
    }

    private void AppendLog(string line)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => AppendLog(line));
            return;
        }

        _log.AppendLine(line);
        if (_log.Length > 120_000) _log.Remove(0, _log.Length - 120_000);
        LogBox.Text = _log.ToString();
    }

    private async void Test_Click(object? sender, RoutedEventArgs e)
    {
        ReadFieldsIntoSettings();
        SetConn(Grey, "checking…");
        try
        {
            using var client = BuildClient();
            await client.PingAsync();
            SetConn(Green, "connected · key accepted");
            FooterText.Text = $"The worker accepted the run key at {DateTime.Now:HH:mm:ss}. Nothing was claimed by this check.";
            FooterText.Text = "Connection OK.";
        }
        catch (BridgeAuthException)
        {
            SetConn(Red, "key rejected (403)");
            FooterText.Text = "The worker answered 403. The run key does not match OC_RUN_KEY on the worker.";
        }
        catch (Exception ex)
        {
            SetConn(Red, "worker unreachable");
            FooterText.Text = ex.Message;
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
        foreach (var check in runner.RunChecks())
        {
            var brush = check.State == "ready" ? Green
                : check.State == "off" ? Grey
                : check.Required ? Red : Amber;
            _checks.Add(new CheckRow { Name = check.Name, Detail = check.Detail, Brush = brush });
        }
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
            FooterText.Text = "Unlock first: the saved sign-in is closed.";
            return;
        }

        ReadFieldsIntoSettings();
        if (string.IsNullOrWhiteSpace(_settings.RunKey))
        {
            FooterText.Text = "Paste the run key on the Status screen first.";
            return;
        }

        _polling = true;
        StartStopButton.Content = "Stop polling";
        _pollCts = new CancellationTokenSource();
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
            SetRunState("idle", Grey);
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
                    SetConn(Amber, "connected · paused at the worker");
                    SetRunState("paused by the worker", Amber);
                }
                else
                {
                    SetConn(Green, "connected");
                }

                FooterText.Text = $"Last claim {DateTime.Now:HH:mm:ss} · worker paused: {(claim.Paused ? "yes" : "no")}";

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
                SetConn(Red, "key rejected (403)");
                FooterText.Text = "The worker rejected the run key, so polling stopped. Check OC_RUN_KEY on the worker.";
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
                SetConn(Red, "worker unreachable");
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

    private async Task RunJobAsync(BridgeClient client, BridgeJob job, CancellationToken ct)
    {
        _current = job;
        _runStarted = DateTime.UtcNow;
        _store.Start(job);
        RefreshJobs();

        JobIdText.Text = job.Id;
        JobPromptText.Text = job.Prompt;
        DropButton.IsEnabled = true;
        SetRunState("running", Green);
        AppendLog($"--- claimed {job.Id} (attempt {job.Attempt + 1}) ---");

        var runner = new SandboxRunner(_settings);
        _runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        RunOutcome outcome;
        try
        {
            outcome = await runner.RunAsync(job.Prompt, AppendLog, _runCts.Token);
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
            FooterText.Text = "The result could not be published after three tries. The worker will put the task back in the queue at 400s.";
        }

        _current = null;
        _runCts?.Dispose();
        _runCts = null;
        DropButton.IsEnabled = false;
        SetRunState(outcome.Success ? "idle" : "last task failed", outcome.Success ? Grey : Red);
        ElapsedText.Text = "";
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
            FooterText.Text = $"Task {job.Id} was dropped.";
        }
        catch (Exception ex)
        {
            AppendLog("drop failed: " + ex.Message);
        }
    }

    private void SetRunState(string text, IBrush brush)
    {
        RunStateText.Text = text;
        RunDot.Fill = brush;

        HeadlineDot.Fill = brush;
        HeadlineText.Text = text switch
        {
            "running" => "Running a task. The log below is live.",
            "waiting for work" => "Polling the worker. Ready and idle. Nothing is running.",
            "paused by the worker" => "The worker is paused, so nothing is claimed.",
            "locked" => "Locked. Unlock to use the saved sign-in.",
            "last task failed" => "Last task failed. See the log for the reason.",
            _ => "Ready and idle. Nothing is running.",
        };
    }

    private void ShowKey_Changed(object? sender, RoutedEventArgs e)
    {
        KeyBox.PasswordChar = ShowKeyBox.IsChecked == true ? '\0' : '\u25CF';
    }

    private void RefreshLog_Click(object? sender, RoutedEventArgs e) => RefreshTailLog();

    private void RefreshTailLog()
    {
        var lines = _log.ToString().Replace("\r\n", "\n").Split('\n');
        var tail = lines.Length <= 500 ? lines : lines[^500..];
        TailLogBox.Text = string.Join(Environment.NewLine, tail);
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
        var prompt = (OwnPromptBox.Text ?? "").Trim();
        if (prompt.Length == 0)
        {
            OwnResultBox.Text = "Type a prompt first.";
            return;
        }

        var folder = (OwnFolderBox.Text ?? "").Trim();
        if (folder.Length > 0 && !Directory.Exists(folder))
        {
            OwnResultBox.Text = $"No such folder: {folder}";
            return;
        }

        OwnResultBox.Text = "Running…";
        AppendLog("--- own prompt ---");

        var runner = new SandboxRunner(_settings);
        var outcome = await runner.RunAsync(prompt, AppendLog, CancellationToken.None,
            workDirOverride: folder.Length > 0 ? folder : null, readOnly: folder.Length > 0);

        OwnResultBox.Text = outcome.Output;
        RefreshTailLog();
    }

    // ---------- tasks ----------

    private void RefreshTasks_Click(object? sender, RoutedEventArgs e) => RefreshJobs();

    private void ClearTasks_Click(object? sender, RoutedEventArgs e)
    {
        _store.Clear();
        RefreshJobs();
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

            var when = DateTime.TryParse(job.StartedAt, out var started)
                ? started.ToLocalTime().ToString("dd MMM HH:mm")
                : "—";

            _jobs.Add(new JobRow
            {
                Id = job.Id,
                State = job.State,
                Duration = job.DurationSeconds > 0 ? $"{job.DurationSeconds}s" : when,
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

        TasksSummary.Text = $"{_store.Items.Count} tasks on this machine · {done} done · {failed} failed";
    }

    // ---------- updates ----------

    private async void Update_Click(object? sender, RoutedEventArgs e)
    {
        var button = sender as Button;

        if (_pendingUpdate is not null)
        {
            await InstallPendingUpdateAsync(button);
            return;
        }

        if (button is not null) button.IsEnabled = false;
        UpdateMessageText.Foreground = Hint;
        UpdateMessageText.Text = "Checking the update channel…";
        FooterText.Text = "Checking GitHub releases…";
        try
        {
            using var service = new UpdateService();
            var info = await service.CheckAsync(_settings, CancellationToken.None);
            if (info is null)
            {
                UpdateMessageText.Foreground = Red;
                UpdateMessageText.Text = $"No release found for {_settings.UpdateRepo}.";
                FooterText.Text = "Update check: no release found. The status and path are in the Update card.";
                return;
            }

            if (!UpdateService.IsNewer(info.Version, UpdateService.CurrentVersion))
            {
                UpdateMessageText.Foreground = Hint;
                UpdateMessageText.Text = $"This is the newest version on the update channel (latest release {info.Tag}).";
                FooterText.Text = "Update check finished: you are on the newest version.";
                return;
            }

            _pendingUpdate = info;
            if (button is not null) button.Content = $"Install v{info.Version}";
            UpdateMessageText.Foreground = Hint;
            UpdateMessageText.Text = $"v{info.Version} is on the update channel. Press the button again to download, verify and install it.";
            FooterText.Text = $"Update check finished: v{info.Version} is available.";
        }
        catch (UpdateCheckException ex)
        {
            UpdateMessageText.Foreground = Red;
            UpdateMessageText.Text = ex.Message;
            FooterText.Text = "Update check failed. The HTTP status and path are in the Update card.";
        }
        catch (Exception ex)
        {
            UpdateMessageText.Foreground = Red;
            UpdateMessageText.Text = "Update check failed: " + ex.Message;
            FooterText.Text = "Update check failed.";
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
        ShowSaved(DateTime.Now);
        FooterText.Text = footer;
        SetRunState("idle", Grey);

        if (_settings.AutoStart) _ = StartPollingAsync();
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
        VaultStatus.Text = "Saved sign-in deleted. Paste the run key and save it again with a new passphrase.";
        FooterText.Text = "Sign in again: the old saved sign-in is gone.";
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

        FooterText.Text = PersistSecrets(fromSignIn: true);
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
