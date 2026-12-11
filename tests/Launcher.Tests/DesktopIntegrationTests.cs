using Launcher.Desktop;
using Xunit;

namespace Launcher.Tests;

/// <summary>The Linux menu entry and the macOS translocation check: the two things a packaged
/// launcher does on first run that a <c>dotnet run</c> build never reaches.</summary>
public class DesktopIntegrationTests
{
    private const string AppImage = "/home/p/Games/VortexLauncher.AppImage";
    private const string Icon = "/home/p/.local/share/VortexArena/Launcher/vortex-arena.png";

    [Theory]
    [InlineData("/home/p/VortexLauncher.AppImage", "\"/home/p/VortexLauncher.AppImage\"")]
    [InlineData("/home/p/My Games/V.AppImage", "\"/home/p/My Games/V.AppImage\"")]
    // Inside quotes: " ` $ \ take a backslash, then the string layer doubles every backslash.
    [InlineData("/home/p/a$b", "\"/home/p/a\\\\$b\"")]
    [InlineData("/home/p/a\"b", "\"/home/p/a\\\\\"b\"")]
    [InlineData("/home/p/a\\b", "\"/home/p/a\\\\\\\\b\"")]
    // A bare % would be read as a field code.
    [InlineData("/home/p/100%/V", "\"/home/p/100%%/V\"")]
    public void Exec_arguments_are_quoted_per_the_desktop_entry_spec(string path, string expected) =>
        Assert.Equal(expected, DesktopEntry.QuoteExecArg(path));

    [Fact]
    public void First_run_writes_an_entry_pointing_at_the_AppImage_file()
    {
        var (action, content) = LinuxMenuEntry.Plan(alreadyWritten: false, existing: null, AppImage, Icon);

        Assert.Equal(LinuxMenuEntry.MenuEntryAction.Create, action);
        Assert.Contains($"Exec=\"{AppImage}\"\n", content);
        Assert.Contains($"TryExec={AppImage}\n", content);
        Assert.Contains($"Icon={Icon}\n", content);
        Assert.Contains("Categories=Game;", content);
        Assert.Contains("StartupWMClass=VortexLauncher\n", content);
    }

    [Fact]
    public void An_entry_the_player_deleted_stays_deleted()
    {
        var (action, _) = LinuxMenuEntry.Plan(alreadyWritten: true, existing: null, AppImage, Icon);
        Assert.Equal(LinuxMenuEntry.MenuEntryAction.None, action);
    }

    [Fact]
    public void An_unchanged_entry_is_left_alone()
    {
        var existing = LinuxMenuEntry.Render(AppImage, Icon);
        Assert.Equal(LinuxMenuEntry.MenuEntryAction.None,
            LinuxMenuEntry.Plan(alreadyWritten: true, existing, AppImage, Icon).Action);
    }

    [Fact]
    public void A_moved_AppImage_retargets_the_entry_and_keeps_the_players_edits()
    {
        // What a menu editor leaves behind when the player hides the entry.
        var existing = LinuxMenuEntry.Render("/home/p/Downloads/VortexLauncher.AppImage", Icon)
            + "NoDisplay=true\n";

        var (action, content) = LinuxMenuEntry.Plan(alreadyWritten: true, existing, AppImage, Icon);

        Assert.Equal(LinuxMenuEntry.MenuEntryAction.Retarget, action);
        Assert.Contains($"Exec=\"{AppImage}\"\n", content);
        Assert.Contains($"TryExec={AppImage}\n", content);
        Assert.DoesNotContain("Downloads", content);
        Assert.Contains("NoDisplay=true", content);
    }

    [Fact]
    public void Retargeting_keeps_what_the_player_added_to_the_Exec_line()
    {
        const string old = "/home/p/Downloads/My Stuff/VortexLauncher.AppImage";
        var existing = LinuxMenuEntry.Render(old, Icon).Replace(
            $"Exec=\"{old}\"\n", $"Exec=env MANGOHUD=1 \"{old}\" --tray\n");

        var (action, content) = LinuxMenuEntry.Plan(alreadyWritten: true, existing, AppImage, Icon);

        Assert.Equal(LinuxMenuEntry.MenuEntryAction.Retarget, action);
        Assert.Contains($"Exec=env MANGOHUD=1 \"{AppImage}\" --tray\n", content);
        Assert.Contains($"TryExec={AppImage}\n", content);
    }

    [Fact]
    public void An_Exec_line_the_player_rewrote_and_desktop_actions_are_left_alone()
    {
        const string old = "/home/p/Downloads/VortexLauncher.AppImage";
        var existing = LinuxMenuEntry.Render(old, Icon).Replace($"Exec=\"{old}\"\n", "Exec=/opt/wrapper.sh\n")
            + $"\n[Desktop Action Tray]\nName=Tray\nExec=\"{old}\" --tray\n";

        var (_, content) = LinuxMenuEntry.Plan(alreadyWritten: true, existing, AppImage, Icon);

        Assert.Contains("Exec=/opt/wrapper.sh\n", content);
        Assert.Contains($"Exec=\"{old}\" --tray\n", content);
        Assert.Contains($"TryExec={AppImage}\n", content);
    }

    [Fact]
    public void An_entry_that_outlived_its_marker_is_retargeted_not_rewritten()
    {
        var existing = LinuxMenuEntry.Render("/home/p/Downloads/VortexLauncher.AppImage", Icon)
            + "NoDisplay=true\n";

        var (action, content) = LinuxMenuEntry.Plan(alreadyWritten: false, existing, AppImage, Icon);

        Assert.Equal(LinuxMenuEntry.MenuEntryAction.Retarget, action);
        Assert.Contains("NoDisplay=true", content);
        Assert.Contains($"TryExec={AppImage}\n", content);
    }

    [Fact]
    public void Paths_with_escapes_round_trip_through_a_retarget()
    {
        const string odd = "/home/p/a\\b $x 100%/VortexLauncher.AppImage";
        var existing = LinuxMenuEntry.Render(odd, Icon);

        Assert.Equal(LinuxMenuEntry.MenuEntryAction.None,
            LinuxMenuEntry.Plan(alreadyWritten: true, existing, odd, Icon).Action);
        Assert.Equal(LinuxMenuEntry.Render(AppImage, Icon),
            LinuxMenuEntry.Plan(alreadyWritten: true, existing, AppImage, Icon).Content);
    }

    [Fact]
    public void Only_a_process_running_out_of_the_AppImage_mount_claims_it()
    {
        Assert.Equal(AppImage, LinuxMenuEntry.RunningAppImage(
            "/tmp/.mount_VortexAb12/usr/bin/VortexLauncher", AppImage, "/tmp/.mount_VortexAb12"));
        // A tarball launcher started from another AppImage's terminal inherits that app's variables.
        Assert.Null(LinuxMenuEntry.RunningAppImage(
            "/home/p/vortex/VortexLauncher", "/home/p/Apps/Editor.AppImage", "/tmp/.mount_EditorXyz2"));
        Assert.Null(LinuxMenuEntry.RunningAppImage("/home/p/vortex/VortexLauncher", null, null));
    }

    [Theory]
    [InlineData("/private/var/folders/xy/abc123/T/AppTranslocation/0F2E-41A7/d/Vortex Arena.app/Contents/MacOS/VortexLauncher", true)]
    [InlineData("/Applications/Vortex Arena.app/Contents/MacOS/VortexLauncher", false)]
    [InlineData("/Users/p/Downloads/Vortex Arena.app/Contents/MacOS/VortexLauncher", false)]
    [InlineData("/Volumes/External/Apps/Vortex Arena.app/Contents/MacOS/VortexLauncher", false)]
    public void A_translocated_mac_app_is_told_to_move(string processPath, bool blocked)
    {
        var message = InstallLocation.SelfUpdateBlocker(processPath, isMacOs: true);
        Assert.Equal(blocked, message is not null);
        if (blocked)
            Assert.Contains("Applications", message);
    }

    [Fact]
    public void Translocation_is_only_a_macOS_question() =>
        Assert.Null(InstallLocation.SelfUpdateBlocker("/tmp/AppTranslocation/x/VortexLauncher", isMacOs: false));
}
