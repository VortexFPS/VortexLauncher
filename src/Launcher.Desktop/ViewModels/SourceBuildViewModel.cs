using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Launcher.Core;

namespace Launcher.Desktop.ViewModels;

/// <summary>Friendly representation of a build preset in the desktop target picker.</summary>
public sealed record PresetOption(string Id, string Label, bool IsCurrentOs, bool IsDedicated)
{
    public override string ToString() => Label;
}

/// <summary>One prerequisite status pill shown at the top of the Build from Source sheet.</summary>
public sealed record ToolPill(string Name, bool Ok, string Tooltip)
{
    public string DisplayText => Ok ? $"{Name} ✓" : $"{Name} ✕";
}

public enum BuildStepState
{
    Pending,
    Active,
    Completed,
    Failed,
}

/// <summary>One step in the 7-stage visual source build pipeline.</summary>
public partial class BuildStepItem : ObservableObject
{
    public int Index { get; }
    public int Number => Index + 1;
    public string Name { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPending))]
    [NotifyPropertyChangedFor(nameof(IsActive))]
    [NotifyPropertyChangedFor(nameof(IsCompleted))]
    [NotifyPropertyChangedFor(nameof(IsFailed))]
    [NotifyPropertyChangedFor(nameof(Glyph))]
    private BuildStepState _state = BuildStepState.Pending;

    public bool IsPending => State == BuildStepState.Pending;
    public bool IsActive => State == BuildStepState.Active;
    public bool IsCompleted => State == BuildStepState.Completed;
    public bool IsFailed => State == BuildStepState.Failed;

    public string Glyph => State switch
    {
        BuildStepState.Completed => "✓",
        BuildStepState.Active => "●",
        BuildStepState.Failed => "✕",
        _ => Number.ToString(),
    };

    public BuildStepItem(int index, string name)
    {
        Index = index;
        Name = name;
    }
}

/// <summary>Building the game from a git checkout, from the launcher window.
///
/// This is the same <see cref="SourceProvider"/> the CLI's `vortex source build` drives, over the same
/// <see cref="SourceStore"/>, so a source configured here is the one the CLI sees and the reverse.
///
/// <para><b>A build never becomes the installed game on its own.</b> It lands in the build store and
/// stops there, and "Use this build" is a second, deliberate press. Dedicated server builds are
/// refused for PLAY pinning with a clear explanation, because they run headless via the CLI.</para></summary>
public partial class SourceBuildViewModel : ObservableObject
{
    /// <summary>InstallService takes an IDownloader for release installs, but SourceBuildViewModel
    /// only ever calls Pin() (local disk only). Avoiding an unused HttpClient keeps startup/memory lean.</summary>
    private sealed class NoopDownloader : IDownloader
    {
        public Task DownloadAsync(string url, string destPath, long expectedSize, string? expectedSha256,
            IProgress<double>? progress, CancellationToken ct) =>
            throw new NotSupportedException("SourceBuildViewModel never downloads release archives.");
    }

    private static readonly NoopDownloader UnusedDownloader = new();
    private const int MaxLogLines = 500;
    private const long LogPublishIntervalMs = 120;
    private const string DefaultRepo = $"{LauncherConfig.RepoUrl}.git";

    private static readonly string[] StepNames =
        ["Source", "Engine", "Build", "Export", "Verify", "Maps", "Package"];

    private readonly Queue<string> _lines = new();
    private readonly DispatcherTimer _ticker;

    private SourceStore _sources;
    private SourceProvider _provider;
    private InstallService _installs;
    private BuildStore _builds;

    private CancellationTokenSource? _cts;
    private BuildRecord? _built;
    private DateTimeOffset _startedAt;
    private long _lastPublishedAt;
    private int _highestPhaseStep = -1;
    private bool _lastOperationWasCheck;
    private bool _syncingPreset;

    [ObservableProperty] private bool _isOpen;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(BuildCommand))]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand))]
    [NotifyCanExecuteChangedFor(nameof(CleanCheckoutCommand))]
    [NotifyPropertyChangedFor(nameof(ActiveBuildSummary))]
    [NotifyPropertyChangedFor(nameof(HasCheckout))]
    private string _sourceName = "game";

    /// <summary>The saved profile picker's selection, separate from <see cref="SourceName"/> so typing
    /// a new profile name does not get cleared by ComboBox selection sync.</summary>
    [ObservableProperty] private string? _pickedSource;

    [ObservableProperty] private string _repo = DefaultRepo;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveBuildSummary))]
    private string _reference = "main";

    [ObservableProperty] private string _godotPath = "";

    /// <summary>On by default: a build with no maps starts and finds nothing to load.</summary>
    [ObservableProperty] private bool _fetchMaps = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveBuildSummary))]
    [NotifyPropertyChangedFor(nameof(PresetNotice))]
    private string _selectedPreset = SourceProvider.DefaultClientPreset();

    [ObservableProperty] private PresetOption _selectedPresetOption;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AdvancedToggleLabel))]
    private bool _showAdvanced;

    public string AdvancedToggleLabel => ShowAdvanced ? "Advanced options ▴" : "Advanced options ▾";

    // ---- status & progress -------------------------------------------------------------------------

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    private string _statusHeadline = "";

    [ObservableProperty] private string _statusDetail = "";
    [ObservableProperty] private string _currentActivity = "";
    [ObservableProperty] private string _elapsed = "";

    [ObservableProperty] private bool _succeeded;
    [ObservableProperty] private bool _failed;

    [ObservableProperty] private bool _pipelineVisible;
    [ObservableProperty] private double _buildProgress;
    [ObservableProperty] private bool _isProgressIndeterminate;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(BuildCommand))]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    [NotifyCanExecuteChangedFor(nameof(CloseCommand))]
    [NotifyCanExecuteChangedFor(nameof(UseBuildCommand))]
    [NotifyCanExecuteChangedFor(nameof(RetryCommand))]
    [NotifyCanExecuteChangedFor(nameof(CleanCheckoutCommand))]
    [NotifyCanExecuteChangedFor(nameof(BrowseGodotCommand))]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    [NotifyPropertyChangedFor(nameof(ShowRetry))]
    private bool _busy;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UseBuildCommand))]
    private bool _builtReady;

    [ObservableProperty] private string _logText = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CopyLogCommand))]
    private bool _hasLog;

    [ObservableProperty] private string _copyLogLabel = "Copy log";

    public bool HasStatus => Busy || !string.IsNullOrEmpty(StatusHeadline);
    public bool ShowRetry => Failed && !Busy;
    public bool HasKnownSources => KnownSources.Count > 0;

    public bool HasCheckout
    {
        get
        {
            if (string.IsNullOrWhiteSpace(SourceName))
                return false;
            try
            {
                return Directory.Exists(_provider.CheckoutFor(SourceName));
            }
            catch (ArgumentException)
            {
                return false;
            }
        }
    }

    public string ActiveBuildSummary
    {
        get
        {
            var refLabel = string.IsNullOrWhiteSpace(Reference) ? "main" : Reference.Trim();
            var targetLabel = SelectedPresetOption?.Label ?? SelectedPreset;
            var verb = _lastOperationWasCheck ? "Checking" : "Building";
            return $"{verb} {refLabel} · {targetLabel} · {SourceName}";
        }
    }

    public string PresetNotice
    {
        get
        {
            var opt = SelectedPresetOption;
            if (opt is null)
                return "";
            if (!opt.IsCurrentOs)
                return "Cross-OS exports are blocked (ADR-0014) — build this preset on its target operating system.";
            if (opt.IsDedicated)
                return "Dedicated server build: runs headless via the vortex CLI and won't launch from the desktop PLAY button.";
            return "";
        }
    }

    public IReadOnlyList<string> Presets { get; } = SourceProvider.KnownPresets;
    public IReadOnlyList<PresetOption> PresetOptions { get; }
    public IReadOnlyList<BuildStepItem> PipelineSteps { get; }
    public ObservableCollection<ToolPill> ToolPills { get; } = [];
    public ObservableCollection<string> KnownSources { get; } = [];

    /// <summary>Set by the view: only it can reach the TopLevel that owns the clipboard.</summary>
    public Func<string, Task>? CopyToClipboard { get; set; }

    /// <summary>Set by the view: lets the user browse for a custom Godot editor binary.</summary>
    public Func<string?, Task<string?>>? PickGodotFileAsync { get; set; }

    /// <summary>Set by the window: whether the game this launcher started is still running.</summary>
    public Func<bool>? IsGameRunning { get; set; }

    /// <summary>Raised after "Use this build" has repointed current.json.</summary>
    public event Action? Applied;

    public SourceBuildViewModel(LauncherPaths paths)
    {
        PresetOptions = BuildPresetOptions();
        _selectedPresetOption = FindPresetOption(_selectedPreset);
        PipelineSteps = StepNames.Select((name, i) => new BuildStepItem(i, name)).ToList();

        KnownSources.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasKnownSources));

        Bind(paths);

        _ticker = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _ticker.Tick += (_, _) => Elapsed = Format(DateTimeOffset.UtcNow - _startedAt);
    }

    private static IReadOnlyList<PresetOption> BuildPresetOptions()
    {
        return SourceProvider.KnownPresets
            .Select(id =>
            {
                var key = SourceProvider.PlatformKeyForPreset(id);
                var isDedicated = key is not null && PlatformKey.Dedicated.Contains(key);
                var isCurrentOs = SourceProvider.IsPresetForCurrentOs(id);
                return new PresetOption(id, FriendlyPresetLabel(id), isCurrentOs, isDedicated);
            })
            .OrderByDescending(p => p.IsCurrentOs)
            .ThenBy(p => p.IsDedicated)
            .ThenBy(p => p.Label, StringComparer.Ordinal)
            .ToList();
    }

    public static string FriendlyPresetLabel(string preset) => preset switch
    {
        "linux-client" => "Linux — Client (playable)",
        "windows-client" => "Windows — Client (playable)",
        "macos-client" => "macOS — Client (playable)",
        "linux-dedicated" => "Linux — Dedicated Server",
        "windows-dedicated" => "Windows — Dedicated Server",
        _ => preset,
    };

    private PresetOption FindPresetOption(string presetId) =>
        PresetOptions.FirstOrDefault(p => string.Equals(p.Id, presetId, StringComparison.Ordinal))
        ?? PresetOptions.First();

    partial void OnSelectedPresetChanged(string value)
    {
        if (_syncingPreset)
            return;
        _syncingPreset = true;
        try
        {
            SelectedPresetOption = FindPresetOption(value);
        }
        finally
        {
            _syncingPreset = false;
        }
    }

    partial void OnSelectedPresetOptionChanged(PresetOption value)
    {
        if (_syncingPreset || value is null)
            return;
        _syncingPreset = true;
        try
        {
            SelectedPreset = value.Id;
        }
        finally
        {
            _syncingPreset = false;
        }
        OnPropertyChanged(nameof(ActiveBuildSummary));
        OnPropertyChanged(nameof(PresetNotice));
    }

    /// <summary>(Re)bind to an install root.</summary>
    [System.Diagnostics.CodeAnalysis.MemberNotNull(nameof(_sources), nameof(_provider),
        nameof(_installs), nameof(_builds))]
    public void Bind(LauncherPaths paths)
    {
        _sources = new SourceStore(paths);
        _builds = new BuildStore(paths);
        _provider = new SourceProvider(paths, _builds);
        _installs = new InstallService(paths, UnusedDownloader, _builds);
        OnPropertyChanged(nameof(HasCheckout));
    }

    public void Open()
    {
        RefreshToolPills();
        RefreshKnownSources();
        LoadSpec(SourceName);

        // Keep Advanced collapsed by default for a clean 1-click experience, unless the user
        // already has customized repo/name/Godot path configured.
        ShowAdvanced = !string.Equals(SourceName, "game", StringComparison.Ordinal)
            || !string.Equals(Repo.Trim(), DefaultRepo, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(GodotPath);

        OnPropertyChanged(nameof(HasCheckout));
        CleanCheckoutCommand.NotifyCanExecuteChanged();
        IsOpen = true;
    }

    private void RefreshToolPills()
    {
        ToolPills.Clear();
        foreach (var tool in SourceProvider.InspectTools())
        {
            var tip = tool.Ok
                ? $"{tool.Name}: {tool.Path}"
                : tool.Problem ?? $"{tool.Name} was not found on PATH.";
            ToolPills.Add(new ToolPill(tool.Name, tool.Ok, tip));
        }
    }

    private void RefreshKnownSources()
    {
        KnownSources.Clear();
        foreach (var spec in _sources.List())
            KnownSources.Add(spec.Name);
        OnPropertyChanged(nameof(HasKnownSources));
    }

    private void LoadSpec(string name)
    {
        if (_sources.Get(name) is not { } spec)
            return;

        Repo = spec.Repo;
        Reference = spec.Ref;
        SelectedPreset = spec.Target ?? SourceProvider.DefaultClientPreset();
        GodotPath = spec.GodotPath ?? "";
    }

    /// <summary>Only explicit selection from the saved-sources dropdown loads stored fields.
    /// Typing into <see cref="SourceName"/> deliberately does NOT overwrite Repo/Ref/Preset on
    /// every keystroke.</summary>
    partial void OnPickedSourceChanged(string? value)
    {
        if (value is { Length: > 0 })
        {
            SourceName = value;
            LoadSpec(value);
        }
    }

    [RelayCommand]
    private void ToggleAdvanced() => ShowAdvanced = !ShowAdvanced;

    [RelayCommand(CanExecute = nameof(CanEditForm))]
    private async Task BrowseGodotAsync()
    {
        if (PickGodotFileAsync is null)
            return;
        if (await PickGodotFileAsync(GodotPath) is { Length: > 0 } picked)
            GodotPath = picked;
    }

    private bool CanEditForm() => !Busy;

    [RelayCommand(CanExecute = nameof(CanCleanCheckout))]
    private void CleanCheckout()
    {
        try
        {
            _provider.DeleteCheckout(SourceName);
            OnPropertyChanged(nameof(HasCheckout));
            CleanCheckoutCommand.NotifyCanExecuteChanged();
            Succeeded = true;
            Failed = false;
            PipelineVisible = false;
            StatusHeadline = "Checkout cleaned";
            StatusDetail = $"Deleted local checkout for '{SourceName}'. The next build will clone fresh.";
        }
        catch (Exception ex)
        {
            Fail($"Couldn't delete checkout: {ex.Message}");
        }
    }

    private bool CanCleanCheckout() => !Busy && HasCheckout;

    private SourceSpec? CurrentSpec()
    {
        try
        {
            SourceStore.ValidateName(SourceName);
        }
        catch (ArgumentException ex)
        {
            Fail(ex.Message);
            return null;
        }

        if (string.IsNullOrWhiteSpace(Repo))
        {
            Fail("A repository URL is needed before anything can be cloned.");
            return null;
        }

        var existing = _sources.Get(SourceName);
        return new SourceSpec
        {
            Name = SourceName,
            Repo = Repo.Trim(),
            Ref = string.IsNullOrWhiteSpace(Reference) ? "main" : Reference.Trim(),
            Target = SelectedPreset,
            GodotPath = string.IsNullOrWhiteSpace(GodotPath) ? null : GodotPath.Trim(),
            LastBuildId = existing?.LastBuildId,
            LastBuiltSha = existing?.LastBuiltSha,
            LastBuiltAt = existing?.LastBuiltAt,
        };
    }

    // ---- the log & pipeline progress ---------------------------------------------------------------

    private void Append(string rawLine)
    {
        var line = SourceProvider.StripAnsi(rawLine);
        _lines.Enqueue(line);
        while (_lines.Count > MaxLogLines)
            _lines.Dequeue();

        var trimmed = line.Trim();
        if (trimmed.Length > 0)
            CurrentActivity = trimmed;

        if (PipelineVisible && Busy)
            TryInferPhaseFromLog(trimmed);

        var now = Environment.TickCount64;
        if (now - _lastPublishedAt < LogPublishIntervalMs)
            return;

        _lastPublishedAt = now;
        PublishLog();
    }

    internal void ApplyPhaseProgress(SourceBuildProgress progress)
    {
        if (progress.StepCount <= 0)
            return;

        var stepIndex = Math.Clamp(progress.StepIndex, 0, PipelineSteps.Count - 1);
        if (stepIndex > _highestPhaseStep)
            _highestPhaseStep = stepIndex;

        for (var i = 0; i < PipelineSteps.Count; i++)
        {
            PipelineSteps[i].State = i < stepIndex
                ? BuildStepState.Completed
                : i == stepIndex
                    ? BuildStepState.Active
                    : BuildStepState.Pending;
        }

        var total = Math.Max(1, progress.StepCount);
        BuildProgress = Math.Clamp(((stepIndex + 0.15) / total) * 100.0, 5.0, 96.0);
        IsProgressIndeterminate = false;
        StatusHeadline = $"{progress.Phase} ({stepIndex + 1}/{total})";

        var cleanDetail = SourceProvider.StripAnsi(progress.Detail).Trim();
        if (cleanDetail.Length > 0)
            CurrentActivity = cleanDetail;
    }

    private void TryInferPhaseFromLog(string line)
    {
        if (string.IsNullOrEmpty(line))
            return;

        int? inferred = null;
        if (line.StartsWith("cloning ", StringComparison.OrdinalIgnoreCase)
            || line.Equals("fetching", StringComparison.OrdinalIgnoreCase))
            inferred = 0;
        else if (line.StartsWith("no Godot ", StringComparison.OrdinalIgnoreCase)
                 || line.StartsWith("godot ", StringComparison.OrdinalIgnoreCase)
                 || line.Equals("importing resources", StringComparison.OrdinalIgnoreCase)
                 || line.StartsWith("fetching the pinned ", StringComparison.OrdinalIgnoreCase)
                 || (line.StartsWith("verifying ", StringComparison.OrdinalIgnoreCase)
                     && line.Contains("configured to use", StringComparison.OrdinalIgnoreCase)))
            inferred = 1;
        else if (line.Equals("dotnet build", StringComparison.OrdinalIgnoreCase))
            inferred = 2;
        else if (line.StartsWith("exporting ", StringComparison.OrdinalIgnoreCase))
            inferred = 3;
        else if (line.StartsWith("verifying the exported binary", StringComparison.OrdinalIgnoreCase))
            inferred = 4;
        else if (line.Equals("fetching compiled maps", StringComparison.OrdinalIgnoreCase))
            inferred = 5;
        else if (line.Equals("packaging", StringComparison.OrdinalIgnoreCase)
                 || line.StartsWith("staged ", StringComparison.OrdinalIgnoreCase))
            inferred = 6;

        if (inferred is { } step && step > _highestPhaseStep)
        {
            ApplyPhaseProgress(new SourceBuildProgress(step, StepNames.Length, StepNames[step], line));
        }
    }

    private void ResetPipeline(bool show)
    {
        _highestPhaseStep = -1;
        PipelineVisible = show;
        BuildProgress = 0;
        foreach (var step in PipelineSteps)
            step.State = BuildStepState.Pending;
    }

    private void CompletePipeline(bool ok)
    {
        if (!PipelineVisible)
            return;

        if (ok)
        {
            foreach (var step in PipelineSteps)
                step.State = BuildStepState.Completed;
            BuildProgress = 100;
        }
        else
        {
            var active = PipelineSteps.FirstOrDefault(s => s.State == BuildStepState.Active)
                         ?? (_highestPhaseStep >= 0 && _highestPhaseStep < PipelineSteps.Count
                             ? PipelineSteps[_highestPhaseStep]
                             : PipelineSteps[0]);
            active.State = BuildStepState.Failed;
        }
    }

    private void PublishLog()
    {
        LogText = string.Join(Environment.NewLine, _lines);
        HasLog = _lines.Count > 0;
    }

    private void ResetLog()
    {
        _lines.Clear();
        _lastPublishedAt = 0;
        PublishLog();
    }

    [RelayCommand(CanExecute = nameof(CanCopyLog))]
    private async Task CopyLogAsync()
    {
        if (CopyToClipboard is not { } copy)
            return;
        await copy(LogText);
        CopyLogLabel = "Copied ✓";
        await Task.Delay(TimeSpan.FromSeconds(2));
        CopyLogLabel = "Copy log";
    }

    private bool CanCopyLog() => HasLog;

    // ---- status ------------------------------------------------------------------------------------

    private void Start(string headline, bool isBuild)
    {
        _lastOperationWasCheck = !isBuild;
        Busy = true;
        Succeeded = false;
        Failed = false;
        StatusHeadline = headline;
        StatusDetail = "";
        CurrentActivity = "";
        ResetPipeline(show: isBuild);
        IsProgressIndeterminate = !isBuild;
        if (isBuild)
            ApplyPhaseProgress(new SourceBuildProgress(0, StepNames.Length, StepNames[0], "Preparing source checkout…"));
        _startedAt = DateTimeOffset.UtcNow;
        Elapsed = Format(TimeSpan.Zero);
        OnPropertyChanged(nameof(ActiveBuildSummary));
        _ticker.Start();
    }

    private void Finish(bool ok, string headline, string detail)
    {
        _ticker.Stop();
        PublishLog();
        CompletePipeline(ok);
        IsProgressIndeterminate = false;
        Busy = false;
        Succeeded = ok;
        Failed = !ok;
        StatusHeadline = headline;
        StatusDetail = SourceProvider.StripAnsi(detail);
        CurrentActivity = "";
        Elapsed = Format(DateTimeOffset.UtcNow - _startedAt);
        OnPropertyChanged(nameof(HasCheckout));
        CleanCheckoutCommand.NotifyCanExecuteChanged();
    }

    private void Fail(string detail)
    {
        PipelineVisible = false;
        StatusHeadline = "Can't start";
        StatusDetail = SourceProvider.StripAnsi(detail);
        Failed = true;
        Succeeded = false;
    }

    private static string Format(TimeSpan elapsed) =>
        elapsed < TimeSpan.Zero ? "" : $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}";

    // ---- commands ----------------------------------------------------------------------------------

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task CheckAsync()
    {
        if (CurrentSpec() is not { } spec)
            return;

        ResetLog();
        Start("Checking prerequisites…", isBuild: false);

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        try
        {
            var log = new Progress<string>(Append);
            var report = await _provider.InspectAsync(spec, log, ct: token);
            token.ThrowIfCancellationRequested();

            Append($"checkout   {report.Checkout}");
            Append($"target     {report.Preset} ({report.PlatformKey ?? "unmapped"})");
            Append($"engine     {report.EngineVersion ?? "?"} pinned by {report.EngineTag ?? "(no tag)"}");

            foreach (var tool in report.Tools)
                Append($"{tool.Name,-10} {(tool.Ok ? tool.Path : "unusable — see below")}");

            if (report.VxDoctor is { } doctor)
            {
                if (doctor.UnsupportedSchema is { } schema)
                    Append($"vx doctor  speaks schema {schema}, this launcher reads {Vx.SupportedSchema}");
                else
                    foreach (var check in doctor.Checks.Where(c => c.Status != "ok"))
                        Append($"vx {(check.Required ? "!" : "-")} {check.Name}: {check.Detail}");
            }

            foreach (var problem in report.Problems)
                Append(problem);

            RefreshToolPills();

            Finish(report.Ready,
                report.Ready ? "Ready to build" : "Not ready",
                report.Ready
                    ? "Everything this build needs is present."
                    : $"{report.Problems.Count} item(s) to fix — listed at the end of the log.");
        }
        catch (OperationCanceledException)
        {
            Finish(false, "Cancelled", "Preflight check was cancelled.");
        }
        catch (Exception ex)
        {
            Finish(false, "Check failed", ex.Message);
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
        }
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task BuildAsync()
    {
        if (CurrentSpec() is not { } spec)
            return;

        _sources.Save(spec);
        RefreshKnownSources();

        ResetLog();
        Start("Building", isBuild: true);
        BuiltReady = false;
        _built = null;

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        try
        {
            var log = new Progress<string>(Append);
            var phase = new Progress<SourceBuildProgress>(ApplyPhaseProgress);

            var result = await Task.Run(
                () => _provider.BuildAsync(spec, FetchMaps, log, phase, token), token);

            if (!result.Ok)
            {
                Finish(false, "Build failed", result.Error ?? "The build failed.");
                return;
            }

            _sources.Save(spec with
            {
                LastBuildId = result.BuildId,
                LastBuiltSha = result.Sha,
                LastBuiltAt = DateTimeOffset.UtcNow,
            });

            _built = result.BuildId is null ? null : _builds.Get(result.BuildId);
            BuiltReady = _built is not null;

            Finish(true, "Build ready!",
                BuiltReady
                    ? $"{result.BuildId} is ready in the build store. Press Use this build to play it."
                    : $"Built {result.BuildId}, but it could not be read back from the build store.");
        }
        catch (OperationCanceledException)
        {
            Finish(false, "Cancelled", "The build was stopped. Its checkout and downloaded files are kept so the next build resumes quickly.");
        }
        catch (Exception ex)
        {
            Finish(false, "Build failed", ex.Message);
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRetry))]
    private Task RetryAsync() => _lastOperationWasCheck ? CheckAsync() : BuildAsync();

    private bool CanRetry() => !Busy && CanStart();

    private bool CanStart() => !Busy && !string.IsNullOrWhiteSpace(SourceName);

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        StatusHeadline = "Cancelling…";
        try { _cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private bool CanCancel() => Busy;

    /// <summary>Called on app shutdown so child git/dotnet/godot processes are cancelled instead of
    /// surviving as orphans after the window closes.</summary>
    public void CancelIfRunning()
    {
        try { _cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Point the launcher at the build that was just compiled. Refuses dedicated-server
    /// builds (cannot launch via PLAY) and refuses while the game is running.</summary>
    [RelayCommand(CanExecute = nameof(CanUseBuild))]
    private void UseBuild()
    {
        if (_built is null)
            return;

        if (PlatformKey.Dedicated.Contains(_built.PlatformKey))
        {
            StatusHeadline = "Dedicated server build";
            StatusDetail = "Dedicated server builds run headless via the vortex CLI and cannot be launched from the desktop PLAY button. Pick a client preset to play.";
            Succeeded = false;
            Failed = true;
            return;
        }

        if (IsGameRunning?.Invoke() == true)
        {
            StatusDetail = "Close Vortex Arena first — switching replaces the build it is running from.";
            return;
        }

        try
        {
            var state = _installs.Pin(_built);
            StatusHeadline = "Build active";
            StatusDetail = $"Now playing {state.Version} ({_built.Id}).";
            Succeeded = true;
            Failed = false;
            BuiltReady = false;
            Applied?.Invoke();
        }
        catch (Exception ex)
        {
            Finish(false, "Couldn't switch to it", ex.Message);
        }
    }

    private bool CanUseBuild() => BuiltReady && !Busy;

    /// <summary>Test seam so unit tests can verify <see cref="UseBuildCommand"/> guards without
    /// running a 20-minute Godot export.</summary>
    internal void SetBuiltForTest(BuildRecord record)
    {
        _built = record;
        BuiltReady = true;
    }

    [RelayCommand(CanExecute = nameof(CanClose))]
    private void Close() => IsOpen = false;

    private bool CanClose() => !Busy;
}
