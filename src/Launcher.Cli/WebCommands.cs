using System.CommandLine;
using Launcher.Core;
using Launcher.Core.Instances;
using Launcher.Protocol;

namespace Launcher.Cli;

/// <summary>`vortex web` — the control-plane panel, as a service.
///
/// <para>The panel is a SEPARATE PROCESS from the runner, and that separation is the design (see
/// planning/launcher-host-agent-plan.md §1): restarting the control plane must not risk the game
/// servers, and the panel can sit on a different box entirely. Two processes therefore need two service
/// definitions, and until this verb existed only the runner had one — an operator who wanted the panel
/// to survive a reboot had to hand-write a unit, guess the executable path, and mint a token separately.
///
/// <para>Nothing here starts or supervises anything. It prints a unit for the operator to install,
/// exactly as <c>runner install-service</c> does, because writing to /etc/systemd/system is root's
/// business and a CLI that quietly acquired that habit would be a worse tool.</para></summary>
public static class WebCommands
{
    public static void Register(RootCommand root, Option<bool> jsonOption, Option<string?> rootOption)
    {
        var command = new Command("web", "the control-plane panel: service definition and token");
        command.Subcommands.Add(InstallService(jsonOption, rootOption));
        root.Subcommands.Add(command);
    }

    /// <summary>Where Launcher.WebServer lives.
    ///
    /// <para>Beside this executable is the right first guess and usually the only one needed: the two
    /// ship from one publish. It is a guess all the same, so a missing binary is reported rather than
    /// baked into a unit that would fail at boot with nothing to say why — the operator finds out from
    /// `systemctl status` three reboots later otherwise.</para></summary>
    private static string? FindWebServer()
    {
        var dir = Path.GetDirectoryName(Environment.ProcessPath);
        if (dir is null)
            return null;

        foreach (var name in new[] { "Launcher.WebServer.exe", "Launcher.WebServer" })
        {
            var candidate = Path.Combine(dir, name);
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private static Command InstallService(Option<bool> jsonOption, Option<string?> rootOption)
    {
        var exec = new Option<string?>("--exec")
        {
            Description = "path to Launcher.WebServer, when it is not beside this executable",
        };
        var tokenFile = RunnerCommands.TokenFileOption();

        var command = new Command("install-service",
            "print the panel's service definition for this platform");
        command.Options.Add(exec);
        command.Options.Add(tokenFile);

        command.SetAction(parse =>
        {
            var output = new Output(parse.GetValue(jsonOption));
            var paths = new LauncherPaths(parse.GetValue(rootOption));
            var file = parse.GetValue(tokenFile);

            var server = parse.GetValue(exec) ?? FindWebServer();
            if (server is null)
                return output.Fail("webserver_not_found",
                    "could not find Launcher.WebServer beside this executable. Pass --exec <path>, or " +
                    "publish the CLI and the web server into the same directory.",
                    ExitCodes.NotFound);
            if (!File.Exists(server))
                return output.Fail("webserver_not_found",
                    $"no file at {server}", ExitCodes.NotFound);

            // Same reasoning as `runner install-service`: setting a box up as a service is the first
            // moment there is an operator watching, so mint the token here rather than on first boot
            // where the output goes to a journal nobody is reading. Only when there is none already, so
            // regenerating a unit file cannot lock someone out of their own panel.
            var token = new RunnerConfigStore(paths).EnsureWebToken();

            // The panel finds the runner's token by path, and the DEFAULT path is per-user
            // (LocalApplicationData). A unit that ran as a different user than the one who set this box
            // up would resolve a different data root, find no runner.json, and reject every request with
            // a 401 that looks like a bad password. So the unit pins the user, and names the config path
            // outright whenever --data-root moved it off the default.
            //
            // WebServer__RunnerConfigPath, not an invented variable: options bind from the "WebServer"
            // configuration section, and ASP.NET Core's environment provider maps that section to this
            // spelling. There is no VORTEX_DATA_ROOT and nothing reads one.
            var explicitRoot = parse.GetValue(rootOption);
            var configLine = explicitRoot is null
                ? ""
                : $"\nEnvironment=WebServer__RunnerConfigPath={RunnerLayout.RunnerConfigPath(paths.Root)}";

            // No KillMode=process here, unlike the runner's unit, and the difference is the point: the
            // runner must outlive its own restart because it supervises game servers that must not stop.
            // This process supervises nothing. Stopping it stops a web server and no game.
            var unit = $"""
                [Unit]
                Description=Vortex Arena control-plane panel
                After=network-online.target
                Wants=network-online.target

                [Service]
                Type=simple
                User={Environment.UserName}
                ExecStart={server}{configLine}
                Restart=always
                RestartSec=5

                # The panel binds loopback by default and holds a bearer token for every runner it
                # manages. It reads and writes the launcher's data root and nothing else.
                NoNewPrivileges=yes
                PrivateTmp=yes
                ProtectSystem=strict
                ReadWritePaths={paths.Root}
                ProtectHome=yes
                ProtectKernelTunables=yes
                ProtectKernelModules=yes
                ProtectControlGroups=yes
                RestrictNamespaces=yes
                LockPersonality=yes

                [Install]
                WantedBy=multi-user.target
                """;

            var windows = $"""
                sc.exe create VortexWeb binPath= "{server}" start= auto
                sc.exe description VortexWeb "Vortex Arena control-plane panel"
                """;

            if (output.IsJson)
                return output.Ok(new
                {
                    systemd = unit,
                    windows,
                    web_token = file is null ? token : null,
                    token_file = file is null || token is null ? null : Path.GetFullPath(file),
                    exec = server,
                    url = $"http://127.0.0.1:{ManagementProtocol.DefaultWebServerPort}",
                });

            output.Line(unit);

            // The unit is the only thing on stdout, so `vortex web install-service > vortex-web.service`
            // writes a unit file and not a unit file with a live credential in it. Everything below goes
            // to stderr, and --token-file takes the token off the terminal entirely.
            output.Progress("");
            output.Progress($"panel will listen on http://127.0.0.1:{ManagementProtocol.DefaultWebServerPort} " +
                            "(loopback only until a certificate or a declared reverse proxy says otherwise)");
            if (token is not null)
                output.Progress(Environment.NewLine + RunnerCommands.DeliverToken(token, file));
            else
                output.Progress("a control-plane token already exists; `vortex runner new-token` replaces it");

            return ExitCodes.Ok;
        });

        return command;
    }
}
