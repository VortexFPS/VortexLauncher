using Avalonia.Platform;
using Launcher.Desktop;
using Xunit;

namespace Launcher.Tests;

/// <summary>What the packaged launcher (Velopack: Setup.exe, AppImage, .app) depends on that a
/// <c>dotnet run</c> build never exercises.</summary>
public class PackagingTests
{
    [Fact]
    public void An_AppImage_registers_the_AppImage_file_not_its_temporary_mount()
    {
        Assert.Equal("/home/p/Apps/VortexLauncher.AppImage", Autostart.ResolveExecutable(
            "/tmp/.mount_VortexAbC123/usr/bin/VortexLauncher", "/home/p/Apps/VortexLauncher.AppImage",
            "/tmp/.mount_VortexAbC123"));
    }

    /// <summary>The runtime's variables leak into every child of an AppImage, e.g. an AppImage
    /// editor's terminal. They must not turn a dev build or a tarball into "the editor".</summary>
    [Fact]
    public void An_AppImage_environment_inherited_from_another_app_is_ignored()
    {
        Assert.Null(Autostart.ResolveExecutable(
            "/usr/share/dotnet/dotnet", "/home/p/Apps/Editor.AppImage", "/tmp/.mount_EditorXyz"));
        Assert.Equal("/home/p/vortex/VortexLauncher", Autostart.ResolveExecutable(
            "/home/p/vortex/VortexLauncher", "/home/p/Apps/Editor.AppImage", "/tmp/.mount_EditorXyz"));
        // A sibling mount whose name merely starts with the same prefix is not "inside" it.
        Assert.Equal("/tmp/.mount_EditorXyz2/usr/bin/Other", Autostart.ResolveExecutable(
            "/tmp/.mount_EditorXyz2/usr/bin/Other", "/home/p/Apps/Editor.AppImage", "/tmp/.mount_EditorXyz"));
    }

    [Fact]
    public void Outside_an_AppImage_the_process_itself_is_registered_and_dotnet_never_is()
    {
        Assert.Equal(@"C:\Users\p\AppData\Local\VortexLauncher\current\VortexLauncher.exe",
            Autostart.ResolveExecutable(@"C:\Users\p\AppData\Local\VortexLauncher\current\VortexLauncher.exe", null, null));
        Assert.Equal("/Applications/Vortex Arena.app/Contents/MacOS/VortexLauncher",
            Autostart.ResolveExecutable("/Applications/Vortex Arena.app/Contents/MacOS/VortexLauncher", "", ""));
        Assert.Null(Autostart.ResolveExecutable("/usr/share/dotnet/dotnet", null, null));
        Assert.Null(Autostart.ResolveExecutable(null, null, null));
        Assert.Null(Autostart.ResolveExecutable(null, "/home/p/Apps/VortexLauncher.AppImage", "/tmp/.mount_X"));
    }

    /// <summary>release.yml hands these to <c>vpk pack --icon</c> and the csproj embeds the .ico; a
    /// missing one fails a release after every platform has built, so fail here instead.</summary>
    [Theory]
    [InlineData("src/Launcher.Desktop/Assets/app-icon.ico")]
    [InlineData("packaging/icons/VortexLauncher.icns")]
    [InlineData("packaging/icons/VortexLauncher.png")]
    [InlineData("src/Launcher.Desktop/Assets/app-icon.png")]
    [InlineData("src/Launcher.Desktop/Assets/tray-icon.png")]
    [InlineData("src/Launcher.WebServer/wwwroot/favicon.png")]
    public void The_packaging_icons_are_committed(string relative)
    {
        var file = new FileInfo(Path.Combine(ArchitectureTests.RepoRoot(), relative));
        Assert.True(file.Exists && file.Length > 0, $"{relative} is missing; run packaging/icons/make-icons.py");
    }

    /// <summary>The XAML compiler does not check asset URIs: a typo in MainWindow.axaml's Icon builds
    /// clean and throws when the window is constructed, i.e. the launcher fails to open. Resolved the
    /// way the XAML resolves them, relative to the document that names them.</summary>
    [Theory]
    [InlineData("/Assets/app-icon.png", "avares://VortexLauncher/Views/MainWindow.axaml")]
    [InlineData("avares://VortexLauncher/Assets/tray-icon.png", null)]
    public void The_icons_the_UI_loads_are_embedded(string uri, string? baseUri)
    {
        var loader = new StandardAssetLoader(typeof(Autostart).Assembly);
        var bases = baseUri is null ? null : new Uri(baseUri);

        Assert.True(loader.Exists(new Uri(uri, UriKind.RelativeOrAbsolute), bases), $"{uri} is not embedded");
        Assert.False(loader.Exists(new Uri("/Assets/nope.png", UriKind.Relative),
            new Uri("avares://VortexLauncher/Views/MainWindow.axaml")));
    }
}
