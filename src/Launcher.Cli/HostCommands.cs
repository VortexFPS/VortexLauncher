using System.CommandLine;
using Launcher.Core;

namespace Launcher.Cli;

/// <summary>`vortex host` — standing a server box up.
///
/// <para>Setting a host up spans three concept layers (a source, a build, an instance) and two services
/// (the runner, the panel). Every individual failure along that path already reports itself well; the
/// problem this verb exists for is that an operator meets them ONE AT A TIME, five minutes apart, each
/// after a step that had to run first. `host init` collapses that into a single answer: everything
/// missing, named together, with the command to install it on THIS machine.</para>
///
/// <para>It writes nothing and starts nothing. The two units are printed for the operator to install,
/// exactly as the verbs that produce them do, because a CLI that writes to /etc/systemd/system on its
/// own authority is a worse tool than one that hands you the file.</para></summary>
public static class HostCommands
{
    public static void Register(RootCommand root, Option<bool> jsonOption, Option<string?> rootOption)
    {
        var command = new Command("host", "stand up a server box: preflight and next steps");
        command.Subcommands.Add(Init(jsonOption, rootOption));
        root.Subcommands.Add(command);
    }

    /// <summary>The package manager on this box, and how it installs a thing.
    ///
    /// <para>Read from /etc/os-release's ID and ID_LIKE rather than probed by looking for binaries: a
    /// box can have both apt and a stray dnf, and the one the distro actually uses is the one that will
    /// not leave a half-managed system behind.</para></summary>
    private static (string Manager, string Install)? DetectPackageManager()
    {
        if (OperatingSystem.IsWindows())
            return ("winget", "winget install");
        if (OperatingSystem.IsMacOS())
            return ("brew", "brew install");

        var os = "/etc/os-release";
        if (!File.Exists(os))
            return null;

        var ids = File.ReadLines(os)
            .Where(l => l.StartsWith("ID=", StringComparison.Ordinal) ||
                        l.StartsWith("ID_LIKE=", StringComparison.Ordinal))
            .SelectMany(l => l[(l.IndexOf('=') + 1)..].Trim('"').Split(' '))
            .ToList();

        foreach (var id in ids)
            switch (id)
            {
                case "debian" or "ubuntu": return ("apt", "sudo apt install -y");
                case "fedora" or "rhel" or "centos": return ("dnf", "sudo dnf install -y");
                case "arch": return ("pacman", "sudo pacman -S --needed");
                case "alpine": return ("apk", "sudo apk add");
                case "opensuse" or "suse": return ("zypper", "sudo zypper install -y");
            }
        return null;
    }

    /// <summary>Package names differ per distro for exactly the tools that matter here, so the hint is
    /// built per manager rather than printed as one generic line. `dotnet` is deliberately absent from
    /// the package-manager hints on Linux: distro .NET packaging is inconsistent enough that pointing at
    /// Microsoft's own installer is the answer that works everywhere.</summary>
    private static string? InstallHint(string tool, (string Manager, string Install)? pm)
    {
        if (tool == "dotnet")
            return OperatingSystem.IsWindows()
                ? "winget install Microsoft.DotNet.SDK.10"
                : "https://dotnet.microsoft.com/download (distro packages for .NET vary; the official installer does not)";

        if (pm is not { } p)
            return null;

        var name = (tool, p.Manager) switch
        {
            ("git", "winget") => "Git.Git",
            ("python", "winget") => "Python.Python.3.12",
            ("bash", "winget") => "Git.Git   (Git for Windows ships the bash this needs)",
            ("python", "apt") => "python3",
            ("python", "apk") => "python3",
            ("python", _) => "python3",
            ("git", _) => "git",
            ("bash", _) => "bash",
            _ => tool,
        };
        return $"{p.Install} {name}";
    }

    private static Command Init(Option<bool> jsonOption, Option<string?> rootOption)
    {
        var command = new Command("init",
            "check every prerequisite at once and print the remaining steps for this box");

        command.SetAction(parse =>
        {
            var output = new Output(parse.GetValue(jsonOption));
            var paths = new LauncherPaths(parse.GetValue(rootOption));
            var tools = SourceProvider.InspectTools();
            var pm = DetectPackageManager();
            var missing = tools.Where(t => !t.Ok).ToList();
            var ready = missing.Count == 0;

            if (output.IsJson)
            {
                output.Ok(new
                {
                    platform = PlatformKey.Current,
                    default_preset = SourceProvider.DefaultPreset(),
                    data_root = paths.Root,
                    package_manager = pm?.Manager,
                    tools = tools.Select(t => new
                    {
                        t.Name,
                        ok = t.Ok,
                        path = t.Path,
                        t.Problem,
                        install = t.Ok ? null : InstallHint(t.Name, pm),
                    }),
                    ready,
                });
                return ready ? ExitCodes.Ok : ExitCodes.NotInstalled;
            }

            output.Line($"host: {PlatformKey.Current}");
            output.Line($"  data root      {paths.Root}");
            output.Line($"  default preset {SourceProvider.DefaultPreset()}");
            output.Line("");

            foreach (var tool in tools)
                output.Line($"  [{(tool.Ok ? "ok" : "  ")}] {tool.Name,-8} {tool.Path ?? "not found"}");

            if (!ready)
            {
                output.Line("");
                output.Line($"{missing.Count} prerequisite(s) missing. Install all of them, then re-run:");
                output.Line("");
                foreach (var tool in missing)
                {
                    var hint = InstallHint(tool.Name, pm);
                    output.Line(hint is null
                        ? $"  {tool.Name}: see the message below"
                        : $"  {tool.Name,-8} {hint}");
                }
                output.Line("");
                output.Line("Full detail:");
                foreach (var tool in missing)
                    output.Line("  - " + tool.Problem!.Replace("\n", "\n    "));
                return ExitCodes.NotInstalled;
            }

            // The Godot editor is NOT in the list above and its absence is not a gap: it is pinned
            // per-checkout by the game repo's tools/godot.lock.json and installed into that checkout's
            // .godot-bin/ by its own `vx setup`, with the archive's sha256 verified. Two checkouts on one
            // box can legitimately want different engines, so there is nothing machine-wide to check and
            // nothing for an operator to install by hand. Saying so here is what stops someone
            // installing a stock Godot at the wrong version and then debugging why the build refuses it.
            output.Line("");
            output.Line("ready. Remaining steps:");
            output.Line("");
            output.Line("  1. point at the game repo");
            output.Line("       vortex source set arena --repo https://github.com/VortexFPS/VortexArena.git --ref main");
            output.Line("       vortex source status arena        # checks prerequisites; source build clones it");
            output.Line("");
            output.Line("  2. build it");
            output.Line("       vortex source build arena");
            output.Line("     Do not install Godot by hand. If none is present this runs the checkout's");
            output.Line("     own `vx setup --profile launcher`, which installs the version and channel the ref");
            output.Line("     pins in tools/godot.lock.json, verifies the sha256, and lands it in that");
            output.Line("     checkout's .godot-bin/ without touching the rest of the machine. A");
            output.Line("     hand-installed editor at the wrong version is refused, late.");
            output.Line("");
            output.Line("     Or skip steps 1-2 entirely and pin a published server build, which needs");
            output.Line("     none of the toolchain above:");
            output.Line("       vortex builds list");
            output.Line("");
            output.Line("  3. create a server instance");
            output.Line("       vortex server create duel --map xoylent --gametype duel --port 26000");
            output.Line("");
            output.Line("  4. install the two services (they are separate on purpose: restarting the");
            output.Line("     panel must not risk the game servers the runner supervises)");
            output.Line("       vortex runner install-service > /etc/systemd/system/vortex-runner.service");
            output.Line("       vortex web    install-service > /etc/systemd/system/vortex-web.service");
            output.Line("       systemctl enable --now vortex-runner vortex-web");
            output.Line("");
            output.Line("  Full walkthrough: docs/DEDICATED-SERVER.md");
            return ExitCodes.Ok;
        });

        return command;
    }
}
