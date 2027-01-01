using Avalonia;
using Velopack;
using Launcher.Core;
using Launcher.Core.Signing;

namespace Launcher.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // MUST run first (Velopack docs): handles install/uninstall/update hooks when the
        // launcher is a packaged Velopack app; a no-op for plain dev builds.
        VelopackApp.Build().Run();

        if (args.Contains("--smoke"))
            return SmokeMode.RunAsync().GetAwaiter().GetResult();

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        return 0;
    }

    // Also used by the Avalonia designer/previewer.
    public static AppBuilder BuildAvaloniaApp() => AppBuilder
        .Configure<App>()
        .UsePlatformDetect()
        .WithInterFont()
        .LogToTrace();
}

/// <summary>Headless sanity pass (`--smoke`): resolve paths + installed state, hit the release
/// feed for the configured channel, report signature verification and what an install would do —
/// no UI, no downloads, exit 0 when offline or up to date, non-zero on signature failure.</summary>
internal static class SmokeMode
{
    public static async Task<int> RunAsync()
    {
        Console.WriteLine($"Vortex Arena Launcher smoke — {LauncherConfig.UserAgent}");

        var settings = new LauncherSettingsStore().Load();
        var paths = new LauncherPaths(settings.InstallRoot);
        var platformKey = PlatformKey.Current;
        Console.WriteLine($"platform key : {platformKey}");
        Console.WriteLine($"channel      : {settings.Channel}");
        Console.WriteLine($"data root    : {paths.Root}");
        Console.WriteLine($"self-update  : {InstallLocation.Current ?? "can update from here"}");

        using var http = LauncherHttp.Create(TimeSpan.FromSeconds(15));
        var installs = new InstallService(paths, new DownloadService(http));

        var installed = installs.LoadCurrent();
        Console.WriteLine(installed is null
            ? "installed    : (nothing)"
            : $"installed    : {installed.Version} ({installed.Layout}) → {installs.GameDirOf(installed)}");

        var feed = ChannelFeeds.FeedFor(http, settings.Channel);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        ReleaseManifest? manifest;
        string detail;
        try
        {
            (manifest, detail) = await feed.FetchLatestAsync(cts.Token);
        }
        catch (ManifestSignatureException ex)
        {
            Console.Error.WriteLine($"signature    : REJECTED — {ex.Message}");
            return 1;
        }

        if (manifest is null)
        {
            Console.WriteLine($"feed         : unreachable/empty ({detail}) — Play would still work offline");
            return 0;
        }

        Console.WriteLine($"feed         : {manifest.Tag} ({manifest.Version})"
            + (manifest.Prerelease ? " [prerelease]" : "") + $" {detail}");
        Console.WriteLine($"signature    : {manifest.SignatureStatus ?? "(unknown)"}");
        Console.WriteLine($"assets pack  : {manifest.Assets?.Name ?? "(none in this release)"}");
        var plat = manifest.PlatformFor(platformKey);
        Console.WriteLine(plat is null
            ? $"platform     : no {platformKey} package on this release"
            : $"platform     : core={(plat.Core is null ? "-" : $"{plat.Core.Name} ({plat.Core.Size / (1 << 20)} MB)")} "
              + $"complete={(plat.Bundle is null ? "-" : $"{plat.Bundle.Name} ({plat.Bundle.Size / (1 << 20)} MB)")}");
        return 0;
    }
}
