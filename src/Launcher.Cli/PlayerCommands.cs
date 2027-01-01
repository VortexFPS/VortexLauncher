using System.CommandLine;
using Launcher.Core;
using Launcher.Core.Signing;

namespace Launcher.Cli;

/// <summary>install, update, launch: the same three things the Desktop launcher does, over the same
/// Core calls, so the CLI doubles as the integration-test surface for that path.</summary>
public static class PlayerCommands
{
    public static void Register(RootCommand root, Option<bool> jsonOption, Option<string?> rootOption)
    {
        root.Subcommands.Add(Install(jsonOption, rootOption));
        root.Subcommands.Add(Update(jsonOption, rootOption));
        root.Subcommands.Add(Launch(jsonOption, rootOption));
    }

    /// <summary>The feed call install and update share, with the one failure that must not reach
    /// System.CommandLine's default handler peeled off.
    ///
    /// A refused signature is a verdict, not a crash. Left to propagate it prints a stack trace,
    /// which under --json lands on stdout and breaks the promise that stdout is one parseable
    /// document, and which buries a message written to tell a player what happened. Both callers go
    /// through here rather than each catching it, because the one that forgets is the one that
    /// reports a tampered manifest as an unhandled exception.</summary>
    private static async Task<(ReleaseManifest? Manifest, string Detail, string? SignatureError)>
        FetchLatestAsync(HttpClient http, CancellationToken ct, string? channel = null)
    {
        try
        {
            // With a channel, the same feed order the desktop launcher uses for it (beta asks the API
            // first, since the manifest redirect cannot see a prerelease); without one, the default.
            var feed = channel is null ? LauncherHttp.DefaultFeed(http) : ChannelFeeds.FeedFor(http, channel);
            var (manifest, detail) = await feed.FetchLatestAsync(ct);
            return (manifest, detail, null);
        }
        catch (ManifestSignatureException ex)
        {
            return (null, "", ex.Message);
        }
    }

    /// <summary>The install failures a player or a script can act on, as an exit code and a message
    /// rather than a stack trace. Anything else still propagates: it is a bug, and the trace is the
    /// useful part. Which is which is decided by <see cref="InstallFailure.Classify"/>, in Core where
    /// the tests can reach it.
    ///
    /// Only spent download retries exit Unavailable: that code means "transient, try later", and a
    /// 404, a locked final move or a bad archive is none of those.</summary>
    private static async Task<(InstalledState? State, int Failure)> TryInstallAsync(
        Output output, Func<Task<InstalledState>> install)
    {
        try
        {
            return (await install(), ExitCodes.Ok);
        }
        catch (Exception ex) when (InstallFailure.Classify(ex) is { } kind)
        {
            return (null, kind switch
            {
                InstallFailureKind.DiskFull => output.Fail("disk_full", ex.Message, ExitCodes.Error),
                InstallFailureKind.InProgress => output.Fail("install_in_progress", ex.Message, ExitCodes.Conflict),
                InstallFailureKind.DownloadFailed => output.Fail("download_failed", ex.Message, ExitCodes.Unavailable),
                InstallFailureKind.PackageUnavailable => output.Fail("package_unavailable", ex.Message, ExitCodes.Error),
                _ => output.Fail("install_failed", ex.Message, ExitCodes.Error),
            });
        }
    }

    internal static bool TryParseChannel(string raw, out string normalized)
    {
        if (string.Equals(raw, ReleaseChannels.Stable, StringComparison.OrdinalIgnoreCase))
        {
            normalized = ReleaseChannels.Stable;
            return true;
        }
        if (string.Equals(raw, ReleaseChannels.Beta, StringComparison.OrdinalIgnoreCase))
        {
            normalized = ReleaseChannels.Beta;
            return true;
        }
        normalized = "";
        return false;
    }

    private static Command Install(Option<bool> jsonOption, Option<string?> rootOption)
    {
        var channel = new Option<string>("--channel")
        {
            Description = "stable or beta. beta is the only channel that sees prereleases",
            DefaultValueFactory = _ => "stable",
        };
        // --fat is the old name, kept as an alias rather than dropped: it is in whatever install
        // scripts already exist, and a flag that vanishes turns those into "unrecognised option"
        // exits. Undocumented in the description so new scripts pick up --complete.
        var complete = new Option<bool>("--complete", "--fat")
        {
            Description = "install the single-archive build instead of the split game/data payload",
        };

        var command = new Command("install", "download and install the game");
        command.Options.Add(channel);
        command.Options.Add(complete);

        command.SetAction(async (parse, ct) =>
        {
            var output = new Output(parse.GetValue(jsonOption));
            var rawChannel = parse.GetValue(channel) ?? ReleaseChannels.Stable;
            if (!TryParseChannel(rawChannel, out var ch))
                return output.Fail("invalid_channel",
                    $"unknown channel '{rawChannel}' — expected 'stable' or 'beta'",
                    ExitCodes.Usage);

            var paths = new LauncherPaths(parse.GetValue(rootOption));
            using var http = LauncherHttp.Create();
            var installs = new InstallService(paths, new DownloadService(http));

            var (manifest, detail, signatureError) = await FetchLatestAsync(http, ct, ch);
            if (signatureError is not null)
                return output.Fail("signature_failed", signatureError, ExitCodes.VerificationFailed);
            if (manifest is null)
                return output.Fail("feed_unavailable",
                    $"no release found ({detail})", ExitCodes.Unavailable);

            if (!ReleaseChannels.IsBeta(ch) && manifest.Prerelease)
                return output.Fail("no_stable_release",
                    $"newest release {manifest.Tag} is a prerelease; use --channel beta",
                    ExitCodes.NotFound);

            var platformKey = PlatformKey.Current;
            if (!manifest.IsInstallableOn(platformKey))
                return output.Fail("package_unavailable",
                    $"release {manifest.Tag} has no downloadable {platformKey} package",
                    ExitCodes.Error);

            output.Progress($"installing {manifest.Version} ({platformKey})");

            var progress = new Progress<(string Phase, double Fraction)>(p =>
                output.Progress($"{p.Phase} {p.Fraction:P0}"));

            var (state, failure) = await TryInstallAsync(output, () => installs.InstallAsync(
                manifest, platformKey, preferCore: !parse.GetValue(complete), progress, ct));
            if (state is null)
                return failure;

            return output.Ok(
                new { version = state.Version, layout = state.Layout, dir = installs.GameDirOf(state) },
                $"installed {state.Version} ({state.Layout}) into {installs.GameDirOf(state)}");
        });

        return command;
    }

    private static Command Update(Option<bool> jsonOption, Option<string?> rootOption)
    {
        var check = new Option<bool>("--check")
        {
            Description = "report whether an update exists and exit without installing",
        };

        // Optional, unlike install's: without it update keeps its old feed order, so existing scripts
        // see no change. With it, the same feed the desktop launcher uses for that channel — which is
        // what makes `update --check` agree with a beta install instead of comparing it to stable.
        var channel = new Option<string?>("--channel")
        {
            Description = "stable or beta; omit for the default feed order",
        };

        var command = new Command("update", "update the installed game in place");
        command.Options.Add(check);
        command.Options.Add(channel);

        command.SetAction(async (parse, ct) =>
        {
            var output = new Output(parse.GetValue(jsonOption));
            var rawChannel = parse.GetValue(channel);
            string? ch = null;
            if (rawChannel is not null)
            {
                if (!TryParseChannel(rawChannel, out var parsed))
                    return output.Fail("invalid_channel",
                        $"unknown channel '{rawChannel}' — expected 'stable' or 'beta'",
                        ExitCodes.Usage);
                ch = parsed;
            }

            var paths = new LauncherPaths(parse.GetValue(rootOption));
            using var http = LauncherHttp.Create();
            var installs = new InstallService(paths, new DownloadService(http));
            var installed = installs.LoadCurrent();

            var (manifest, detail, signatureError) = await FetchLatestAsync(http, ct, ch);
            if (signatureError is not null)
                return output.Fail("signature_failed", signatureError, ExitCodes.VerificationFailed);
            if (manifest is null)
                return output.Fail("feed_unavailable",
                    $"could not reach the release feed ({detail})", ExitCodes.Unavailable);

            var platformKey = PlatformKey.Current;
            var checkOnly = parse.GetValue(check);

            if (ch is not null)
            {
                var verdict = UpdateAvailability.Evaluate(manifest, detail, installed, platformKey, ch);
                switch (verdict.Status)
                {
                    case UpdateStatus.PrereleaseNeedsBetaChannel:
                        if (checkOnly)
                            return output.Ok(
                                new
                                {
                                    installed = installed?.Version,
                                    latest = manifest.Version,
                                    update_available = false,
                                    reason = "prerelease_needs_beta_channel",
                                },
                                $"newest release {manifest.Tag} is a prerelease; use --channel beta");
                        return output.Fail("no_stable_release",
                            $"newest release {manifest.Tag} is a prerelease; use --channel beta",
                            ExitCodes.NotFound);

                    case UpdateStatus.NoPackageForPlatform:
                        if (checkOnly)
                            return output.Ok(
                                new
                                {
                                    installed = installed?.Version,
                                    latest = manifest.Version,
                                    update_available = false,
                                    reason = "no_package_for_platform",
                                },
                                $"release {manifest.Tag} has no downloadable {platformKey} package");
                        return output.Fail("package_unavailable",
                            $"release {manifest.Tag} has no downloadable {platformKey} package",
                            ExitCodes.Error);

                    case UpdateStatus.UpToDate:
                        return output.Ok(
                            new { installed = installed!.Version, latest = manifest.Version, update_available = false },
                            installed.IsSourceBuild
                                ? $"pinned to source build {installed.Id} (latest release: {manifest.Version})"
                                : $"up to date ({manifest.Version})");
                }
            }
            else
            {
                if (!manifest.IsInstallableOn(platformKey))
                {
                    if (checkOnly)
                        return output.Ok(
                            new
                            {
                                installed = installed?.Version,
                                latest = manifest.Version,
                                update_available = false,
                                reason = "no_package_for_platform",
                            },
                            $"release {manifest.Tag} has no downloadable {platformKey} package");
                    return output.Fail("package_unavailable",
                        $"release {manifest.Tag} has no downloadable {platformKey} package",
                        ExitCodes.Error);
                }

                if (installed?.IsSourceBuild == true)
                    return output.Ok(
                        new { installed = installed.Version, latest = manifest.Version, update_available = false },
                        $"pinned to source build {installed.Id} (latest release: {manifest.Version})");
            }

            var available = installed is null || installed.Version != manifest.Version;

            if (checkOnly)
                return output.Ok(
                    new { installed = installed?.Version, latest = manifest.Version, update_available = available },
                    available
                        ? $"update available: {installed?.Version ?? "(nothing installed)"} -> {manifest.Version}"
                        : $"up to date ({manifest.Version})");

            if (!available)
                return output.Ok(
                    new { installed = installed!.Version, update_available = false },
                    $"up to date ({installed.Version})");

            var progress = new Progress<(string Phase, double Fraction)>(p =>
                output.Progress($"{p.Phase} {p.Fraction:P0}"));

            // Stay on whatever layout is already installed. InstalledState normalizes the old "fat"
            // spelling on read, so a marker written before the rename compares correctly here.
            var (state, failure) = await TryInstallAsync(output, () => installs.InstallAsync(
                manifest, platformKey,
                preferCore: installed?.Layout != InstalledState.LayoutComplete, progress, ct));
            if (state is null)
                return failure;

            return output.Ok(
                new { version = state.Version, layout = state.Layout },
                $"updated to {state.Version}");
        });

        return command;
    }

    private static Command Launch(Option<bool> jsonOption, Option<string?> rootOption)
    {
        var connect = new Option<string?>("--connect")
        {
            Description = "join a server on start, host[:port]",
        };
        var gameArgs = new Argument<string[]>("game-args")
        {
            Description = "arguments passed through to the game, after --",
            Arity = ArgumentArity.ZeroOrMore,
        };

        var command = new Command("launch", "run the installed game");
        command.Options.Add(connect);
        command.Arguments.Add(gameArgs);

        command.SetAction(parse =>
        {
            var output = new Output(parse.GetValue(jsonOption));
            var paths = new LauncherPaths(parse.GetValue(rootOption));
            using var http = LauncherHttp.Create();
            var installs = new InstallService(paths, new DownloadService(http));

            var installed = installs.LoadCurrent();
            if (installed is null)
                return output.Fail("not_installed",
                    "nothing installed; run `vortex install` first", ExitCodes.NotInstalled);

            var extra = new List<string>();
            if (parse.GetValue(connect) is { Length: > 0 } target)
            {
                extra.Add("+connect");
                extra.Add(target);
            }
            extra.AddRange(parse.GetValue(gameArgs) ?? []);

            try
            {
                var process = new GameLauncher(installs).Launch(installed, extra);
                return output.Ok(
                    new { version = installed.Version, pid = process.Id },
                    $"launched {installed.Version} (pid {process.Id})");
            }
            catch (FileNotFoundException ex)
            {
                return output.Fail("binary_missing", ex.Message, ExitCodes.Error);
            }
        });

        return command;
    }
}
