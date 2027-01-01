using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Launcher.Core;
using Launcher.Desktop.Notifications;

namespace Launcher.Desktop.ViewModels;

/// <summary>The launcher's one screen. State rules (ADR-0015 §6): Play is enabled whenever a
/// version is installed and nothing is mid-install — feed failures only change the status line,
/// never the Play button. Nothing an update does may weaken that, which is the constraint the whole
/// auto-update flow below is written around: a build is downloaded beside the one that is running
/// and only becomes the one Play launches when the player says so.</summary>
public partial class MainWindowViewModel : ObservableObject
{
    private readonly HttpClient _http = LauncherHttp.Create();
    private readonly SelfUpdateService _selfUpdate = new();
    private readonly string _platformKey = PlatformKey.Current;
    private readonly LauncherSettingsStore _settingsStore = new();
    private readonly AnnouncedVersions _announced = new();
    private readonly UpdateScheduler _scheduler;

    // All of these follow the settings, so they are rebuilt by Bind() and not fixed at construction.
    private LauncherSettings _settings;
    private CompositeFeed _feed;
    private InstallService _installs;
    private GameLauncher _game;
    private IUpdateNotifier _notifier;

    private ReleaseManifest? _latest;
    private UpdateVerdict? _pendingVerdict;
    private CancellationTokenSource? _installCts;

    /// <summary>Downloaded and sitting in versions/ with current.json still pointing elsewhere.
    /// The "prompt to apply" half of the default update mode.</summary>
    private InstalledState? _staged;

    /// <summary>The game we launched, so an update never swaps the build out from under a running
    /// session and early crashes are surfaced cleanly.</summary>
    private Process? _gameProcess;

    [ObservableProperty] private string _statusText = "Starting…";
    [ObservableProperty] private bool _statusIsError;
    [ObservableProperty] private string _installedText = "Not installed";
    [ObservableProperty] private string _installedSubText = "No game build yet";
    [ObservableProperty] private string _latestText = "Checking…";
    [ObservableProperty] private string _channelBadgeText = "BETA";
    [ObservableProperty] private bool _isBetaChannel = true;
    [ObservableProperty] private string _channelText = "";
    [ObservableProperty] private string _notesTitle = "Release notes";
    [ObservableProperty] private string _notesVersionBadge = "";
    [ObservableProperty] private string _notesText = "";
    [ObservableProperty] private double _progress;
    [ObservableProperty] private bool _progressVisible;

    /// <summary>The banner. Separate from <see cref="StatusText"/> because the status line is
    /// overwritten by every download tick and an update notice has to survive that.</summary>
    [ObservableProperty] private bool _bannerVisible;
    [ObservableProperty] private string _bannerText = "";

    [ObservableProperty] private string _selfUpdateText = "";

    /// <summary>Why the launcher cannot update itself from where it is running, or null. Fixed for
    /// the life of the process (the location cannot change under a running app), and not dismissable:
    /// it is the one thing on screen telling the player their launcher will otherwise go stale.</summary>
    public string? LocationWarning { get; } = InstallLocation.Current;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RestartForLauncherUpdateCommand))]
    private bool _launcherUpdateReady;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DownloadLauncherUpdateCommand))]
    private bool _launcherUpdatePending;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PlayCommand))]
    [NotifyCanExecuteChangedFor(nameof(UpdateCommand))]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
    [NotifyCanExecuteChangedFor(nameof(PrimaryActionCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenSettingsCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenSourceBuildCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplyStagedCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestartForLauncherUpdateCommand))]
    [NotifyCanExecuteChangedFor(nameof(DownloadLauncherUpdateCommand))]
    [NotifyCanExecuteChangedFor(nameof(SwitchToReleaseCommand))]
    [NotifyPropertyChangedFor(nameof(ShowSwitchToRelease))]
    private bool _busy;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PlayCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplyStagedCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestartForLauncherUpdateCommand))]
    [NotifyCanExecuteChangedFor(nameof(SwitchToReleaseCommand))]
    [NotifyPropertyChangedFor(nameof(PlayButtonText))]
    private bool _isGameRunning;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PlayCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenInstalledFolderCommand))]
    [NotifyCanExecuteChangedFor(nameof(SwitchToReleaseCommand))]
    [NotifyPropertyChangedFor(nameof(PrimaryActionText))]
    [NotifyPropertyChangedFor(nameof(HasInstalled))]
    [NotifyPropertyChangedFor(nameof(IsSourceBuildInstalled))]
    [NotifyPropertyChangedFor(nameof(InstalledDotGreen))]
    [NotifyPropertyChangedFor(nameof(InstalledDotBlue))]
    [NotifyPropertyChangedFor(nameof(InstalledDotMuted))]
    [NotifyPropertyChangedFor(nameof(ShowSwitchToRelease))]
    private InstalledState? _installed;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UpdateCommand))]
    [NotifyPropertyChangedFor(nameof(PrimaryActionText))]
    [NotifyPropertyChangedFor(nameof(InstalledDotGreen))]
    [NotifyPropertyChangedFor(nameof(InstalledDotBlue))]
    [NotifyPropertyChangedFor(nameof(InstalledDotMuted))]
    private bool _updateAvailable;

    /// <summary>Set once a build is downloaded and waiting for the player to switch to it.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyStagedCommand))]
    [NotifyPropertyChangedFor(nameof(StagedText))]
    [NotifyPropertyChangedFor(nameof(PrimaryActionText))]
    [NotifyPropertyChangedFor(nameof(InstalledDotGreen))]
    [NotifyPropertyChangedFor(nameof(InstalledDotBlue))]
    private bool _stagedReady;

    public bool HasInstalled => Installed is not null;
    public bool IsSourceBuildInstalled => Installed?.IsSourceBuild == true;
    public bool InstalledDotMuted => Installed is null;
    public bool InstalledDotBlue => Installed is not null && !IsSourceBuildInstalled && (UpdateAvailable || StagedReady);
    public bool InstalledDotGreen => Installed is not null && !InstalledDotBlue;

    public bool ShowSwitchToRelease =>
        IsSourceBuildInstalled
        && _latest is not null
        && _latest.IsInstallableOn(_platformKey)
        && !(_latest.Prerelease && !_settings.IsBeta)
        && !Busy;

    public string PlayButtonText => IsGameRunning ? "RUNNING" : "PLAY";

    public string StagedText => _staged is null ? "" : $"Version {_staged.Version} is downloaded and ready.";

    /// <summary>The label on the one button that is not Play.</summary>
    public string PrimaryActionText => LabelFor(StagedReady, UpdateAvailable, Installed is not null);

    /// <summary>Two-argument overload preserved for compatibility; assumes an existing install.</summary>
    public static string LabelFor(bool stagedReady, bool updateAvailable) =>
        LabelFor(stagedReady, updateAvailable, hasInstalled: true);

    /// <summary>The label as a function of the state, callable without a view model.</summary>
    public static string LabelFor(bool stagedReady, bool updateAvailable, bool hasInstalled) =>
        stagedReady ? "Update Now"
        : updateAvailable ? (hasInstalled ? "Update Now" : "Install")
        : "Check for Updates";

    /// <summary>Formats an installed state for the sidebar card without exposing raw internal
    /// layout jargon for source builds (e.g. <c>source:linux-client:main@a1b2c3d</c> becomes
    /// <c>main@a1b2c3d</c> + <c>Local source build · linux-client</c>).</summary>
    public static (string Title, string Subtitle) FormatInstalledDisplay(InstalledState? state)
    {
        if (state is null)
            return ("Not installed", "No game build yet");

        if (state.IsSourceBuild)
        {
            // Canonical BuildId shape: "source:<preset>:<ref>@<sha7>"
            var id = state.BuildId ?? "";
            var parts = id.Split(':', 3);
            if (parts.Length == 3 && !string.IsNullOrWhiteSpace(parts[2]))
                return (parts[2], $"Local build · {parts[1]}");

            return (state.Version, $"Local build · {state.Root}");
        }

        var layoutLabel = string.Equals(state.Layout, InstalledState.LayoutCore, StringComparison.OrdinalIgnoreCase)
            ? "Split install (shared assets)"
            : "Complete install";
        return (state.Version, layoutLabel);
    }

    /// <summary>Whether background/startup update actions should be deferred or skipped to protect
    /// either the unanswered first-run prompt or a deliberately pinned local source build.</summary>
    internal static bool ShouldActOnBackgroundUpdate(bool firstRunOpen, InstalledState? installed) =>
        !firstRunOpen && installed?.IsSourceBuild != true;

    /// <summary>The settings sheet, shown over this screen.</summary>
    public SettingsViewModel Settings { get; }

    /// <summary>The build-from-source sheet.</summary>
    public SourceBuildViewModel SourceBuild { get; }

    /// <summary>The first-run notification question, shown over everything else.</summary>
    public FirstRunViewModel FirstRun { get; }

    /// <summary>Raised when something outside the window wants it on screen.</summary>
    public event Action? ActivateRequested;

    /// <summary>Raised when the player quits from the tray.</summary>
    public event Action? ExitRequested;

    public MainWindowViewModel()
    {
        _settings = _settingsStore.Load();

        SourceBuild = new SourceBuildViewModel(new LauncherPaths(_settings.InstallRoot));
        SourceBuild.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(SourceBuildViewModel.Busy) or nameof(SourceBuildViewModel.IsOpen))
            {
                OpenSettingsCommand.NotifyCanExecuteChanged();
                OpenSourceBuildCommand.NotifyCanExecuteChanged();
                RestartForLauncherUpdateCommand.NotifyCanExecuteChanged();
            }
        };

        Bind(_settings);

        SourceBuild.IsGameRunning = () => GameIsRunning;
        SourceBuild.Applied += () =>
        {
            ShowInstalled(_installs.LoadCurrent());
            UpdateAvailable = false;
            ClearStaged();
            StatusIsError = false;
            StatusText = Installed is null
                ? "Ready."
                : $"Switched to local build {InstalledText} — ready to play.";
            OnPropertyChanged(nameof(ShowSwitchToRelease));
            SwitchToReleaseCommand.NotifyCanExecuteChanged();
        };

        Settings = new SettingsViewModel(_settingsStore, _settings);
        Settings.Applied += OnSettingsApplied;

        FirstRun = new FirstRunViewModel(_settingsStore, _settings);
        FirstRun.Chosen += OnFirstRunChosen;

        _scheduler = new UpdateScheduler(
            BackgroundCheckAsync,
            () => _settings.UpdateCheckMinutes);

        ShowInstalled(_installs.LoadCurrent());
        _ = InitializeAsync();
    }

    [MemberNotNull(nameof(_installs), nameof(_game), nameof(_feed), nameof(_notifier))]
    private void Bind(LauncherSettings settings)
    {
        var paths = new LauncherPaths(settings.InstallRoot);
        _installs = new InstallService(paths, new DownloadService(_http));
        _game = new GameLauncher(_installs);
        _feed = ChannelFeeds.FeedFor(_http, settings.Channel);
        _notifier = Notifiers.For(settings);
        IsBetaChannel = settings.IsBeta;
        ChannelBadgeText = settings.IsBeta ? "BETA" : "STABLE";
        ChannelText = settings.IsBeta ? "Pre-releases included" : "Stable releases only";

        SourceBuild.Bind(paths);
    }

    private void OnSettingsApplied(LauncherSettings settings)
    {
        _settings = settings;
        Bind(settings);
        ShowInstalled(_installs.LoadCurrent());
        ClearStaged();
        _latest = null;
        UpdateAvailable = false;
        OnPropertyChanged(nameof(ShowSwitchToRelease));
        SwitchToReleaseCommand.NotifyCanExecuteChanged();
        _ = RefreshAsync();
    }

    private void OnFirstRunChosen(LauncherSettings settings)
    {
        _settings = settings;
        _notifier = Notifiers.For(settings);
        Settings.Reload(settings);

        if (_pendingVerdict is { } pending)
        {
            _pendingVerdict = null;
            _ = ActOnUpdateAsync(pending);
        }
    }

    private void ShowInstalled(InstalledState? state)
    {
        Installed = state;
        var (title, subtitle) = FormatInstalledDisplay(state);
        InstalledText = title;
        InstalledSubText = subtitle;
    }

    private async Task InitializeAsync()
    {
        // Ask before doing anything that would notify or auto-download, so the first notification
        // or background download never happens before the player makes their choice.
        if (!_settings.HasChosenNotificationReach)
            FirstRun.Open();

        _ = RunSelfUpdateAsync(); // inert for unpackaged dev builds
        await RefreshAsync();

        _scheduler.Start();
    }

    /// <summary>The scheduler's callback. Hops to the UI thread because everything it touches is
    /// bound.</summary>
    private Task BackgroundCheckAsync(CancellationToken ct) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (Busy || SourceBuild.Busy)
                return;
            await RefreshAsync();
            await RunSelfUpdateAsync();
        });

    private async Task RunSelfUpdateAsync()
    {
        if (LocationWarning is not null)
        {
            SelfUpdateText = "launcher updates paused until it is moved — see the notice above";
            return;
        }

        var result = await _selfUpdate.CheckAsync(_settings, CancellationToken.None);
        SelfUpdateText = result.Message;
        LauncherUpdateReady = result.State == SelfUpdateState.Ready;
        LauncherUpdatePending = result.State == SelfUpdateState.Available;

        if (LauncherUpdateReady
            && LauncherUpdateModes.Normalize(_settings.LauncherUpdates) == LauncherUpdateModes.Automatic
            && CanRestartNow())
        {
            StatusIsError = false;
            StatusText = $"Updating the launcher to {result.Version} — it will restart.";
            await Task.Delay(TimeSpan.FromSeconds(2));
            if (CanRestartNow() && !_selfUpdate.Apply(out var applyError) && applyError is not null)
            {
                StatusIsError = true;
                StatusText = $"Launcher restart failed: {applyError}";
            }
        }
    }

    /// <summary>A restart is only safe when nothing is in flight and nothing is running: an install
    /// or source build would lose its work, and the game is a child process of this one.</summary>
    private bool CanRestartNow() =>
        !Busy && !GameIsRunning && !FirstRun.IsOpen && !Settings.IsOpen
        && !SourceBuild.Busy && !SourceBuild.IsOpen;

    private bool GameIsRunning
    {
        get
        {
            if (IsGameRunning)
                return true;
            try { return _gameProcess is { HasExited: false }; }
            catch (InvalidOperationException) { return false; }
        }
    }

    [RelayCommand(CanExecute = nameof(CanOpenSettings))]
    private void OpenSettings() => Settings.Open(Installed?.Version);

    private bool CanOpenSettings() => !Busy && !SourceBuild.Busy;

    [RelayCommand(CanExecute = nameof(CanOpenSettings))]
    private void OpenSourceBuild() => SourceBuild.Open();

    [RelayCommand(CanExecute = nameof(CanOpenInstalledFolder))]
    private void OpenInstalledFolder()
    {
        if (Installed is null)
            return;
        if (Reveal.Open(_installs.GameDirOf(Installed)) is { } error)
        {
            StatusIsError = true;
            StatusText = error;
        }
    }

    private bool CanOpenInstalledFolder() => Installed is not null;

    [RelayCommand(CanExecute = nameof(CanSwitchToRelease))]
    private async Task SwitchToReleaseAsync()
    {
        if (_latest is null)
            return;
        if (GameIsRunning)
        {
            StatusIsError = true;
            StatusText = "Close Vortex Arena first before switching back to a published release.";
            return;
        }
        await DownloadAsync(_latest, apply: true);
    }

    private bool CanSwitchToRelease() => ShowSwitchToRelease && !GameIsRunning;

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private async Task RefreshAsync()
    {
        StatusIsError = false;
        StatusText = "Checking for updates…";
        LatestText = "Checking…";
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var (manifest, detail) = await _feed.FetchLatestAsync(cts.Token);
            _latest = manifest;
            OnPropertyChanged(nameof(ShowSwitchToRelease));
            SwitchToReleaseCommand.NotifyCanExecuteChanged();

            var verdict = UpdateAvailability.Evaluate(
                manifest, detail, Installed, _platformKey, _settings.Channel);

            ShowVerdict(verdict);
            if (verdict.CanInstall)
            {
                if (FirstRun.IsOpen)
                    _pendingVerdict = verdict;
                else
                    await ActOnUpdateAsync(verdict);
            }
        }
        catch (Exception ex)
        {
            LatestText = "Check failed";
            StatusIsError = true;
            StatusText = $"Update check failed: {ex.Message}";
            UpdateAvailable = false;
        }
    }

    private void ShowVerdict(UpdateVerdict verdict)
    {
        var pinnedSource = Installed?.IsSourceBuild == true;
        UpdateAvailable = verdict.CanInstall && !pinnedSource;

        if (verdict.Manifest is { } manifest)
        {
            LatestText = manifest.Version;
            NotesTitle = "Release notes";
            NotesVersionBadge = manifest.Tag;
            NotesText = string.IsNullOrWhiteSpace(manifest.NotesBody)
                ? $"Notes: {manifest.NotesUrl}"
                : manifest.NotesBody!;
        }

        StatusIsError = verdict.Status == UpdateStatus.FeedUnavailable && Installed is null;

        if (pinnedSource && verdict.Status is UpdateStatus.UpdateAvailable or UpdateStatus.UpToDate)
        {
            StatusText = $"Using local source build ({InstalledText}). Published release {verdict.Version} is available.";
            return;
        }

        StatusText = verdict.Status switch
        {
            UpdateStatus.FeedUnavailable => Installed is null
                ? $"Can't reach the release feed ({verdict.Detail})."
                : $"Can't reach the release feed — you can still play {InstalledText}.",

            UpdateStatus.PrereleaseNeedsBetaChannel =>
                $"The newest build, {verdict.Manifest!.Tag}, is a pre-release. "
                + "Switch to the beta channel in Settings to install it.",

            UpdateStatus.NoPackageForPlatform =>
                $"{verdict.Manifest!.Tag} has no downloadable {_platformKey} package.",

            UpdateStatus.NotInstalled => $"Ready to install {verdict.Version}.",
            UpdateStatus.UpdateAvailable => $"Update available: {Installed!.Version} → {verdict.Version}.",
            _ => $"Up to date ({verdict.Version}).",
        };

        if (verdict.Status == UpdateStatus.FeedUnavailable)
            LatestText = "Offline";
    }

    private async Task ActOnUpdateAsync(UpdateVerdict verdict)
    {
        // Protect active source builds from background downloads/overwrites, and never act before
        // the first-run prompt has been answered.
        if (!ShouldActOnBackgroundUpdate(FirstRun.IsOpen, Installed))
            return;

        Announce(verdict);

        if (StagedReady && _staged?.Version == verdict.Version)
            return;

        var mode = GameUpdateModes.Normalize(_settings.GameUpdates);
        if (mode == GameUpdateModes.Notify || Busy)
            return;

        var applyImmediately = Installed is null
            || (mode == GameUpdateModes.Install && !GameIsRunning);

        await DownloadAsync(verdict.Manifest!, applyImmediately);
    }

    private void Announce(UpdateVerdict verdict)
    {
        if (!_announced.ShouldAnnounce(verdict.Version))
            return;

        BannerText = Installed is null
            ? $"Vortex Arena {verdict.Version} is available to install."
            : $"Vortex Arena {verdict.Version} is available — you have {Installed.Version}.";
        BannerVisible = true;
        _notifier.Notify("Vortex Arena update", BannerText);
    }

    [RelayCommand]
    private void DismissBanner() => BannerVisible = false;

    private async Task DownloadAsync(ReleaseManifest manifest, bool apply)
    {
        Busy = true;
        StatusIsError = false;
        Progress = 0;
        ProgressVisible = true;
        _installCts?.Dispose();
        _installCts = new CancellationTokenSource();
        var startedAt = DateTimeOffset.UtcNow;

        try
        {
            var progress = new Progress<(string Phase, double Fraction)>(p =>
            {
                Progress = p.Fraction * 100;
                var elapsed = DateTimeOffset.UtcNow - startedAt;
                var clock = $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}";
                StatusText = p.Fraction > 0
                    ? $"{p.Phase} {manifest.Version} — {p.Fraction:P0} · {clock}"
                    : $"{p.Phase} {manifest.Version} · {clock}";
            });

            var staged = await _installs.StageAsync(manifest, _platformKey,
                preferCore: true, progress, _installCts.Token);

            if (apply)
            {
                ShowInstalled(_installs.Apply(staged));
                ClearStaged();
                UpdateAvailable = false;
                BannerVisible = false;
                StatusIsError = false;
                StatusText = $"Installed {staged.Version} — ready to play.";
            }
            else
            {
                _staged = staged;
                StagedReady = true;
                OnPropertyChanged(nameof(StagedText));
                StatusIsError = false;
                StatusText = GameIsRunning
                    ? $"{staged.Version} is downloaded. It will be applied when you say so — "
                      + "close the game first."
                    : $"{staged.Version} is downloaded and ready to switch to.";
            }
        }
        catch (OperationCanceledException)
        {
            StatusIsError = false;
            StatusText = "Update cancelled (partial download kept — it resumes next time).";
        }
        catch (Exception ex)
        {
            StatusIsError = true;
            StatusText = $"Install failed: {ex.Message}";
        }
        finally
        {
            Busy = false;
            ProgressVisible = false;
            _installCts?.Dispose();
            _installCts = null;
        }
    }

    private void ClearStaged()
    {
        _staged = null;
        StagedReady = false;
        OnPropertyChanged(nameof(StagedText));
    }

    [RelayCommand(CanExecute = nameof(CanUpdate))]
    private async Task UpdateAsync()
    {
        if (StagedReady)
        {
            ApplyStaged();
            return;
        }
        if (_latest is not null)
            await DownloadAsync(_latest, apply: true);
    }

    private bool CanUpdate() => (UpdateAvailable || StagedReady) && !Busy;

    [RelayCommand(CanExecute = nameof(CanPrimaryAction))]
    private async Task PrimaryActionAsync()
    {
        if (StagedReady)
        {
            ApplyStaged();
            return;
        }
        if (UpdateAvailable)
        {
            await UpdateAsync();
            return;
        }
        await RefreshAsync();
    }

    private bool CanPrimaryAction() => !Busy;

    [RelayCommand(CanExecute = nameof(CanApplyStaged))]
    private void ApplyStaged()
    {
        if (_staged is null)
            return;

        if (GameIsRunning)
        {
            StatusIsError = true;
            StatusText = "Close Vortex Arena first — the update replaces the build it is running from.";
            return;
        }

        try
        {
            if (!_installs.IsStaged(_staged))
            {
                var version = _staged.Version;
                ClearStaged();
                StatusIsError = true;
                StatusText = $"The downloaded copy of {version} is gone — press Update to fetch it again.";
                return;
            }

            var applied = _installs.Apply(_staged);
            ShowInstalled(applied);
            ClearStaged();
            UpdateAvailable = false;
            BannerVisible = false;
            StatusIsError = false;
            StatusText = $"Now on {applied.Version} — ready to play.";
        }
        catch (Exception ex)
        {
            StatusIsError = true;
            StatusText = $"Couldn't switch to the new version: {ex.Message}";
        }
    }

    private bool CanApplyStaged() => StagedReady && !Busy && !IsGameRunning;

    [RelayCommand(CanExecute = nameof(CanDownloadLauncherUpdate))]
    private async Task DownloadLauncherUpdateAsync()
    {
        SelfUpdateText = "downloading launcher update…";
        var result = await _selfUpdate.DownloadAsync(_settings, CancellationToken.None);
        SelfUpdateText = result.Message;
        LauncherUpdateReady = result.State == SelfUpdateState.Ready;
        LauncherUpdatePending = result.State == SelfUpdateState.Available;
    }

    private bool CanDownloadLauncherUpdate() => LauncherUpdatePending && !Busy;

    [RelayCommand(CanExecute = nameof(CanRestartForLauncherUpdate))]
    private void RestartForLauncherUpdate()
    {
        if (GameIsRunning)
        {
            StatusIsError = true;
            StatusText = "Close Vortex Arena first — the launcher restart would take it with it.";
            return;
        }
        if (SourceBuild.Busy || SourceBuild.IsOpen)
        {
            StatusIsError = true;
            StatusText = "Finish or close Build from Source before restarting the launcher.";
            return;
        }

        StatusIsError = false;
        StatusText = "Restarting the launcher…";
        if (!_selfUpdate.Apply(out var error))
        {
            StatusIsError = true;
            StatusText = string.IsNullOrWhiteSpace(error)
                ? "Couldn't apply the launcher update. It will be retried on the next start."
                : $"Couldn't apply the launcher update: {error}";
        }
    }

    private bool CanRestartForLauncherUpdate() =>
        LauncherUpdateReady && !Busy && !IsGameRunning && !SourceBuild.Busy && !SourceBuild.IsOpen;

    private bool CanRefresh() => !Busy;

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        try { _installCts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private bool CanCancel() => Busy;

    [RelayCommand(CanExecute = nameof(CanPlay))]
    private void Play()
    {
        if (Installed is null)
            return;
        try
        {
            DisposeGameProcess();

            var proc = _game.Launch(Installed);
            var launchedAt = DateTimeOffset.UtcNow;
            var label = InstalledText;
            var handledExit = 0;

            void HandleExit()
            {
                if (Interlocked.Exchange(ref handledExit, 1) != 0)
                    return;

                var runtime = DateTimeOffset.UtcNow - launchedAt;
                int? exitCode = null;
                try { exitCode = proc.ExitCode; }
                catch { /* process handle already closed */ }

                try { proc.Dispose(); }
                catch { }

                Dispatcher.UIThread.Post(() =>
                {
                    if (ReferenceEquals(_gameProcess, proc))
                        _gameProcess = null;
                    IsGameRunning = false;

                    if (runtime < TimeSpan.FromSeconds(4) && exitCode is not null and not 0)
                    {
                        StatusIsError = true;
                        StatusText = $"Vortex Arena ({label}) exited immediately with code {exitCode}.";
                    }
                    else
                    {
                        StatusIsError = false;
                        StatusText = $"Vortex Arena ({label}) closed — ready to play.";
                    }
                });
            }

            proc.EnableRaisingEvents = true;
            proc.Exited += (_, _) => HandleExit();

            _gameProcess = proc;
            IsGameRunning = true;
            StatusIsError = false;
            StatusText = "Vortex Arena is running";

            if (proc.HasExited)
                HandleExit();
        }
        catch (Exception ex)
        {
            IsGameRunning = false;
            StatusIsError = true;
            StatusText = $"Launch failed: {ex.Message}";
        }
    }

    private bool CanPlay() => Installed is not null && !Busy && !IsGameRunning;

    private void DisposeGameProcess()
    {
        var existing = _gameProcess;
        _gameProcess = null;
        if (existing is null)
            return;
        try { existing.Dispose(); }
        catch { }
    }

    [RelayCommand]
    private void ActivateWindow() => ActivateRequested?.Invoke();

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private Task CheckNowAsync() => RefreshAsync();

    [RelayCommand]
    private void ExitApplication() => ExitRequested?.Invoke();

    /// <summary>Stop background loops and cancel active downloads or source builds cleanly on exit.</summary>
    public void Shutdown()
    {
        _scheduler.Stop();
        try { _installCts?.Cancel(); }
        catch (ObjectDisposedException) { }
        _installCts?.Dispose();
        _installCts = null;
        SourceBuild.CancelIfRunning();
        DisposeGameProcess();
    }
}
