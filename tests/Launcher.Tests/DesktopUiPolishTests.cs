using Launcher.Core;
using Launcher.Desktop.ViewModels;
using Xunit;

namespace Launcher.Tests;

/// <summary>Unit tests for the desktop UI polish, reliability guards, and Build from Source UX.</summary>
public class DesktopUiPolishTests : ScratchTest
{
    [Theory]
    [InlineData(false, false, false, "Check for Updates")]
    [InlineData(false, false, true, "Check for Updates")]
    [InlineData(false, true, false, "Install")]
    [InlineData(false, true, true, "Update Now")]
    [InlineData(true, false, false, "Update Now")]
    [InlineData(true, false, true, "Update Now")]
    [InlineData(true, true, false, "Update Now")]
    [InlineData(true, true, true, "Update Now")]
    public void Primary_action_label_says_Install_when_nothing_is_installed(
        bool stagedReady, bool updateAvailable, bool hasInstalled, string expected)
    {
        Assert.Equal(expected, MainWindowViewModel.LabelFor(stagedReady, updateAvailable, hasInstalled));
    }

    [Fact]
    public void Installed_display_formats_source_builds_and_releases_cleanly()
    {
        var (emptyTitle, emptySub) = MainWindowViewModel.FormatInstalledDisplay(null);
        Assert.Equal("Not installed", emptyTitle);
        Assert.False(string.IsNullOrWhiteSpace(emptySub));

        var source = new InstalledState(
            Version: "a1b2c3d",
            Layout: InstalledState.LayoutComplete,
            PlatformKey: PlatformKey.Linux,
            Root: "linux-client",
            AssetsVersion: null,
            BuildId: "source:linux-client:main@a1b2c3d",
            DirName: "source-linux-client-main-a1b2c3d");

        var (srcTitle, srcSub) = MainWindowViewModel.FormatInstalledDisplay(source);
        Assert.Equal("main@a1b2c3d", srcTitle);
        Assert.Contains("linux-client", srcSub, StringComparison.Ordinal);

        var release = new InstalledState(
            Version: "0.2.0-alpha",
            Layout: InstalledState.LayoutCore,
            PlatformKey: PlatformKey.Linux,
            Root: "linux-client",
            AssetsVersion: "0.2.0-alpha");

        var (relTitle, relSub) = MainWindowViewModel.FormatInstalledDisplay(release);
        Assert.Equal("0.2.0-alpha", relTitle);
        Assert.Contains("Split", relSub, StringComparison.Ordinal);
    }

    [Fact]
    public void Background_updates_defer_during_first_run_and_protect_source_builds()
    {
        var release = new InstalledState("0.1.0", InstalledState.LayoutComplete, PlatformKey.Linux, "linux-client", null);
        var source = new InstalledState("a1b2c3d", InstalledState.LayoutComplete, PlatformKey.Linux, "linux-client", null,
            BuildId: "source:linux-client:main@a1b2c3d");

        // Deferred while FirstRun is open
        Assert.False(MainWindowViewModel.ShouldActOnBackgroundUpdate(firstRunOpen: true, installed: null));
        Assert.False(MainWindowViewModel.ShouldActOnBackgroundUpdate(firstRunOpen: true, installed: release));

        // Protected when a local source build is pinned
        Assert.False(MainWindowViewModel.ShouldActOnBackgroundUpdate(firstRunOpen: false, installed: source));

        // Allowed for normal first install or release update once FirstRun is closed
        Assert.True(MainWindowViewModel.ShouldActOnBackgroundUpdate(firstRunOpen: false, installed: null));
        Assert.True(MainWindowViewModel.ShouldActOnBackgroundUpdate(firstRunOpen: false, installed: release));
    }

    [Fact]
    public void Source_build_defaults_to_current_OS_playable_client_preset()
    {
        var vm = new SourceBuildViewModel(Paths);

        Assert.Equal(SourceProvider.DefaultClientPreset(), vm.SelectedPreset);
        Assert.Equal(vm.SelectedPreset, vm.SelectedPresetOption.Id);
        Assert.True(vm.SelectedPresetOption.IsCurrentOs);
        Assert.False(vm.SelectedPresetOption.IsDedicated);

        // Current-OS playable client must be sorted first in PresetOptions
        Assert.Equal(SourceProvider.DefaultClientPreset(), vm.PresetOptions[0].Id);
        Assert.Contains("playable", vm.PresetOptions[0].Label, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Source_build_open_populates_prereq_pills_and_collapses_advanced_by_default()
    {
        var vm = new SourceBuildViewModel(Paths);
        vm.Open();

        Assert.True(vm.IsOpen);
        Assert.False(vm.ShowAdvanced);
        Assert.False(vm.HasKnownSources);
        Assert.Equal(4, vm.ToolPills.Count);
        Assert.Equal(["git", "dotnet", "python", "bash"], vm.ToolPills.Select(t => t.Name).ToArray());
    }

    [Fact]
    public void Typing_a_saved_source_name_does_not_overwrite_edited_fields()
    {
        new SourceStore(Paths).Save(new SourceSpec
        {
            Name = "fork",
            Repo = "https://example.invalid/old-fork.git",
            Ref = "old-branch",
            Target = "linux-dedicated",
        });

        var vm = new SourceBuildViewModel(Paths);
        vm.Open();

        // User edits form fields first, then types a profile name that happens to match a saved one
        vm.Repo = "https://example.invalid/custom.git";
        vm.Reference = "feature/new";
        vm.SelectedPreset = "linux-client";
        vm.SourceName = "fork";

        Assert.Equal("fork", vm.SourceName);
        Assert.Equal("https://example.invalid/custom.git", vm.Repo);
        Assert.Equal("feature/new", vm.Reference);
        Assert.Equal("linux-client", vm.SelectedPreset);
    }

    [Fact]
    public void Use_build_refuses_dedicated_server_preset_for_desktop_play()
    {
        var vm = new SourceBuildViewModel(Paths);
        var applied = false;
        vm.Applied += () => applied = true;

        var dedicatedRecord = new BuildRecord
        {
            Id = "source:linux-dedicated:main@1234567",
            DirName = "source-linux-dedicated-main-1234567",
            Version = "1234567",
            PlatformKey = PlatformKey.LinuxDedicated,
            Layout = InstalledState.LayoutComplete,
            Root = "linux-dedicated",
            Provider = BuildProviders.Source,
        };
        vm.SetBuiltForTest(dedicatedRecord);

        vm.UseBuildCommand.Execute(null);

        Assert.False(applied);
        Assert.True(vm.Failed);
        Assert.Contains("vortex CLI", vm.StatusDetail, StringComparison.Ordinal);
        Assert.Contains("client preset", vm.StatusDetail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Phase_progress_updates_pipeline_steps_determinate_bar_and_strips_ansi()
    {
        var vm = new SourceBuildViewModel(Paths);
        Assert.Equal(7, vm.PipelineSteps.Count);

        vm.ApplyPhaseProgress(new SourceBuildProgress(3, 7, "Export", "\x1B[32mexporting linux-client\x1B[0m"));

        Assert.Equal(BuildStepState.Completed, vm.PipelineSteps[0].State);
        Assert.Equal(BuildStepState.Completed, vm.PipelineSteps[1].State);
        Assert.Equal(BuildStepState.Completed, vm.PipelineSteps[2].State);
        Assert.Equal(BuildStepState.Active, vm.PipelineSteps[3].State);
        Assert.Equal(BuildStepState.Pending, vm.PipelineSteps[4].State);
        Assert.Equal(BuildStepState.Pending, vm.PipelineSteps[5].State);
        Assert.Equal(BuildStepState.Pending, vm.PipelineSteps[6].State);
        Assert.InRange(vm.BuildProgress, 40, 60);
        Assert.Equal("exporting linux-client", vm.CurrentActivity);
        Assert.Contains("4/7", vm.StatusHeadline, StringComparison.Ordinal);
    }

    [Fact]
    public void Clean_checkout_deletes_local_checkout_and_updates_state()
    {
        var vm = new SourceBuildViewModel(Paths);
        var provider = new SourceProvider(Paths, new BuildStore(Paths));
        var checkout = provider.CheckoutFor("game");
        Directory.CreateDirectory(checkout);
        File.WriteAllText(Path.Combine(checkout, "marker.txt"), "hi");

        vm.Open();
        Assert.True(vm.HasCheckout);
        Assert.True(vm.CleanCheckoutCommand.CanExecute(null));

        vm.CleanCheckoutCommand.Execute(null);

        Assert.False(Directory.Exists(checkout));
        Assert.False(vm.HasCheckout);
        Assert.True(vm.Succeeded);
    }

    [Fact]
    public void First_run_only_enables_autostart_under_background_reach()
    {
        var store = new LauncherSettingsStore(Tmp);
        var vm = new FirstRunViewModel(store, new LauncherSettings());
        vm.Open();

        Assert.True(vm.InAppReach);
        Assert.False(vm.BackgroundReach);
        Assert.False(vm.StartWithSystemEnabled);

        vm.BackgroundReach = true;
        Assert.True(vm.StartWithSystemEnabled);
    }
}
