using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Launcher.Core;

/// <summary>Structured phase progress emitted during <see cref="SourceProvider.BuildAsync"/> so desktop
/// UIs can render a deterministic step pipeline without guessing from raw stdout.</summary>
public sealed record SourceBuildProgress(int StepIndex, int StepCount, string Phase, string Detail);

/// <summary>Failure codes a source build can report. They are part of the CLI's contract: `vortex
/// source build --json` puts one in the envelope, and the exit code is derived from it, so a script
/// can tell "install Godot" from "this ref does not build".</summary>
public static class SourceFailure
{
    public const string GitMissing = "git_missing";
    public const string DotnetMissing = "dotnet_missing";
    public const string PythonMissing = "python_missing";
    public const string BashMissing = "bash_missing";
    public const string EditorMissing = "editor_missing";
    public const string EditorUnusable = "editor_unusable";

    /// <summary>The editor is not the engine the checkout pins. Always names both versions.</summary>
    public const string EngineSkew = "engine_skew";

    public const string CheckoutIncomplete = "checkout_incomplete";
    public const string LockfileUnreadable = "lockfile_unreadable";

    /// <summary>No such export preset, or one this box cannot build.</summary>
    public const string PresetUnknown = "preset_unknown";
    public const string CrossPlatform = "cross_platform";

    public const string GitFailed = "git_failed";
    public const string TemplateFetchFailed = "template_fetch_failed";
    public const string ExportFailed = "export_failed";
    public const string PackageFailed = "package_failed";

    /// <summary>tools/verify-engine-template.py refused the build. Either the preset is not configured
    /// to use the pinned template, or the exported binary does not carry it.</summary>
    public const string VerificationFailed = "verification_failed";

    public const string StepFailed = "step_failed";
}

public sealed class SourceBuildException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>Builds the game from a git checkout and stages the result in the same build store that
/// downloaded releases land in, so pin, update and rollback behave identically for a compiled build
/// and a downloaded one.
///
/// The pipeline is deliberately the release workflow's pipeline, step for step:
///
///   fetch -> read the engine pin -> resolve and version-check the editor -> import ->
///   fetch the pinned TEMPLATE -> verify the preset points at it -> dotnet build -> export ->
///   verify the exported binary -> fetch maps -> package -> stage
///
/// Two of those steps are the whole reason this class is not shorter. The launcher fetches the
/// template through the checkout's own tools/data/fetch-engine-template.py and verifies the result
/// through its own tools/verify-engine-template.py, rather than reimplementing either. A second
/// downloader reading the same lockfile is how a project ends up patched in CI and stock locally, and
/// the verify step is the only assertion that speaks to what actually shipped: measured in the game
/// repo, an empty custom_template/release makes Godot export a complete, launchable binary from the
/// STOCK engine without failing. CI closed that trap; a source build that skipped these two would
/// reopen it on every operator's box.
///
/// Every step streams as a job an operator can watch, because this takes long enough that a silent
/// pipeline is indistinguishable from a hung one.</summary>
public sealed class SourceProvider
{
    /// <summary>Minimum free disk space required before cloning a fresh checkout (2 GB).</summary>
    public const long MinCloneFreeBytes = 2_000_000_000L;

    /// <summary>Minimum free disk space required before rebuilding an existing checkout (1 GB).</summary>
    public const long MinRebuildFreeBytes = 1_000_000_000L;

    /// <summary>Extra headroom required when staging an exported build into versions/ (256 MB).</summary>
    public const long StageHeadroomBytes = 256_000_000L;

    private static readonly TimeSpan ImportTimeout = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan ExportOverallTimeout = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan ExportSettleTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan ExportQuiesceDuration = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan[] GitFetchBackoffs = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)];

    private static readonly Regex SavepackDoneRegex = new(@"DONE.*savepack", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly LauncherPaths _paths;
    private readonly BuildStore _builds;
    private readonly Func<string, long?> _freeSpace;

    public SourceProvider(LauncherPaths paths, BuildStore builds)
        : this(paths, builds, null)
    {
    }

    internal SourceProvider(LauncherPaths paths, BuildStore builds, Func<string, long?>? freeSpace)
    {
        _paths = paths;
        _builds = builds;
        _freeSpace = freeSpace ?? DiskSpace.AvailableBytes;
    }

    public string WorkDir => _paths.SourceDir;

    /// <summary>Checkouts are keyed on the SOURCE NAME, not the repo's basename. Two sources pointing
    /// at different forks of VortexArena would otherwise share one working tree and thrash it back and
    /// forth on every build, which reads as a mysteriously slow clone.</summary>
    public string CheckoutFor(string name) =>
        Path.Combine(WorkDir, "checkouts", SourceStore.ValidateName(name));

    /// <summary>Per-checkout lock file path held for the duration of <see cref="BuildAsync"/>.</summary>
    internal string CheckoutLockPath(string name) =>
        Path.Combine(_paths.SourceDir, "checkouts", $"{SourceStore.ValidateName(name)}.lock");

    /// <summary>Delete a checkout and everything under it.
    ///
    /// Read-only attributes are cleared on both files and directories first because git marks loose
    /// objects under .git/objects read-only, and Windows refuses to delete read-only entries.</summary>
    public void DeleteCheckout(string name)
    {
        var dir = CheckoutFor(name);
        IoRetry.DeleteTreeAsync(dir, CancellationToken.None).GetAwaiter().GetResult();
    }

    public sealed record Result
    {
        public required bool Ok { get; init; }
        public string? BuildId { get; init; }
        public string? Code { get; init; }
        public string? Error { get; init; }
        public string? Sha { get; init; }
        public string? Preset { get; init; }
        public string? PlatformKey { get; init; }
        public string? EngineVersion { get; init; }
        public string? EngineTag { get; init; }
        public string? EditorPath { get; init; }
        public string? EditorVersion { get; init; }
        public string? Dir { get; init; }
    }

    /// <summary>One prerequisite, as `source status` reports it.</summary>
    public sealed record ToolReport(string Name, bool Ok, string? Path, string? Problem);

    public sealed record Preflight
    {
        public required string Name { get; init; }
        public required string Repo { get; init; }
        public required string Ref { get; init; }
        public required string Checkout { get; init; }
        public bool CheckedOut { get; init; }
        public string? Sha { get; init; }
        public required string Preset { get; init; }
        public string? PlatformKey { get; init; }
        public string? EngineVersion { get; init; }
        public string? EngineTag { get; init; }
        public string? TemplateFile { get; init; }
        public bool TemplatePresent { get; init; }
        public required IReadOnlyList<ToolReport> Tools { get; init; }
        public required IReadOnlyList<string> Problems { get; init; }

        /// <summary>Informational notes about steps Build handles automatically (cloning on first run,
        /// installing pinned Godot via ./vx setup, fetching pinned export templates) so UIs can show
        /// what will happen without making a healthy fresh box look broken.</summary>
        public IReadOnlyList<string> Notes { get; init; } = [];

        public bool Ready => Problems.Count == 0;

        /// <summary>What `vx doctor --json` said about this checkout, when the ref carries vx and it
        /// answered. Reported beside <see cref="Problems"/> and deliberately not merged into it — see
        /// <see cref="Inspect"/> for why a vx finding must not decide <see cref="Ready"/>.</summary>
        public VxDoctorReport? VxDoctor { get; init; }

        public string? LastBuildId { get; init; }
        public DateTimeOffset? LastBuiltAt { get; init; }
    }

    /// <summary>The preset a desktop player build targets when none is chosen: always the playable
    /// client for the current OS (unlike <see cref="DefaultPreset"/>, which defaults Linux CLI/server
    /// hosts to <c>linux-dedicated</c>).</summary>
    public static string DefaultClientPreset() =>
        OperatingSystem.IsWindows() ? "windows-client"
        : OperatingSystem.IsMacOS() ? "macos-client"
        : "linux-client";

    /// <summary>Whether <paramref name="preset"/> targets the current operating system.</summary>
    public static bool IsPresetForCurrentOs(string preset) =>
        OperatingSystem.IsWindows() ? preset.StartsWith("windows-", StringComparison.OrdinalIgnoreCase)
        : OperatingSystem.IsMacOS() ? preset.StartsWith("macos-", StringComparison.OrdinalIgnoreCase)
        : preset.StartsWith("linux-", StringComparison.OrdinalIgnoreCase);

    private static readonly Regex AnsiEscapeRegex = new(
        @"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\))",
        RegexOptions.Compiled);

    /// <summary>Strips ANSI CSI/OSC escape sequences (e.g. color codes from package.sh / Godot)
    /// so UI logs and error matchers see clean plain text.</summary>
    public static string StripAnsi(string text) =>
        string.IsNullOrEmpty(text) ? text : AnsiEscapeRegex.Replace(text, "");

    /// <summary>The preset a build targets when the operator names none.
    ///
    /// Linux defaults to the dedicated server rather than the client: the CLI is what a host operator
    /// installs on a headless box, and that box wants a server. `--target linux-client` is one flag
    /// away for the other case.</summary>
    public static string DefaultPreset() =>
        OperatingSystem.IsWindows() ? "windows-client"
        : OperatingSystem.IsMacOS() ? "macos-client"
        : RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? "linux-dedicated-arm64"
            : "linux-dedicated";

    /// <summary>Export preset to manifest platform key, inverted from the table the release feed
    /// already uses so a preset cannot come to mean two different things in one process.</summary>
    public static string? PlatformKeyForPreset(string preset)
    {
        foreach (var (key, root) in PlatformKey.ZipSuffixMap.Values)
            if (string.Equals(root, preset, StringComparison.Ordinal))
                return key;
        return null;
    }

    /// <summary>Every preset a build can target, out of the same table <see cref="PlatformKeyForPreset"/>
    /// inverts. Derived rather than listed so a picker cannot offer one that <see cref="Stage"/> would
    /// then refuse for having no manifest platform key — the operator would have spent a whole export
    /// finding that out.</summary>
    public static IReadOnlyList<string> KnownPresets =>
        PlatformKey.ZipSuffixMap.Values.Select(v => v.Root).ToList();

    public Task<Result> BuildAsync(SourceSpec spec, bool fetchMaps, IProgress<string>? log,
        CancellationToken ct = default) =>
        BuildAsync(spec, fetchMaps, log, phaseProgress: null, ct);

    public async Task<Result> BuildAsync(SourceSpec spec, bool fetchMaps, IProgress<string>? log,
        IProgress<SourceBuildProgress>? phaseProgress, CancellationToken ct = default)
    {
        try
        {
            var checkout = CheckoutFor(spec.Name);
            using var checkoutLock = AcquireCheckoutLock(spec.Name);

            var git = BuildTools.RequireOnPath("git", SourceFailure.GitMissing,
                "Install git from https://git-scm.com/downloads.");
            var dotnet = BuildTools.RequireOnPath("dotnet", SourceFailure.DotnetMissing,
                "Install the .NET SDK from https://dotnet.microsoft.com/download.");

            var requiredSpace = Directory.Exists(Path.Combine(checkout, ".git"))
                ? MinRebuildFreeBytes
                : MinCloneFreeBytes;
            EnsureDiskSpace(_paths.Root, requiredSpace, $"build '{spec.Name}'");

            // Step 0: Source
            phaseProgress?.Report(new SourceBuildProgress(0, 7, "Source",
                Directory.Exists(Path.Combine(checkout, ".git"))
                    ? $"Fetching {spec.Ref}"
                    : $"Cloning {spec.Repo}"));
            var sha = await FetchAsync(git, spec, checkout, log, ct);

            var pin = EnginePin.Read(checkout);
            var preset = spec.Target ?? DefaultPreset();
            var template = ResolveTemplate(pin, preset, checkout);
            var platformKey = PlatformKeyForPreset(preset)!;

            var python = BuildTools.ResolvePython();
            var bash = BuildTools.ResolveBash();

            // Fail fast if this host's .NET SDK cannot satisfy the checkout's global.json, before
            // spending time warming ./vx or downloading templates.
            var dotnetVersion = BuildTools.VerifyDotnetForCheckout(dotnet, checkout);
            log?.Report($".NET SDK {dotnetVersion} (verified for checkout)");

            await RepairNuGetSourcesAsync(checkout, dotnet, log, ct);

            // Looked for after the NuGet repair for an ordering reason rather than a stylistic one: the
            // first vx call below builds vx's own task runner with `dotnet build` on a cold checkout, and
            // a dev-local package source that is not on this box fails that restore exactly the way it
            // fails the game's. Repair first, then vx works on the same boxes the rest of this does.
            var vx = Vx.Find(checkout);

            // Warmed before it is relied on. The shim compiles vx's task runner on a cold checkout, and
            // that compile has its own ways to fail — a restore that cannot reach nuget.org, or its
            // output still held by a lingering MSBuild worker (CS2012). Finding that out in the middle
            // of the template fetch would fail a build that had a perfectly good alternative sitting
            // right there; finding it out here costs one no-op call and turns it into a fallback.
            if (vx is not null && !await vx.WarmAsync(TimeSpan.FromMinutes(5), log, ct))
            {
                log?.Report("./vx is present but could not start — using the tools/ scripts for this build");
                vx = null;
            }

            var dotnetEnv = BuildTools.DotnetBuildEnvironment();
            var vxEnv = vx is null ? null : Vx.BuildEnvironment;

            log?.Report(vx is null
                ? "content fetches use the tools/ scripts directly"
                : $"content fetches go through {Relative(checkout, vx.ShimPath)}");

            // Step 1: Engine
            phaseProgress?.Report(new SourceBuildProgress(1, 7, "Engine",
                $"Resolving Godot {pin.Version} editor"));

            GodotEditor editor;
            try
            {
                editor = GodotEditor.Resolve(spec.GodotPath, checkout);
            }
            catch (SourceBuildException missing) when (missing.Code == SourceFailure.EditorMissing
                                                       && vx is not null)
            {
                phaseProgress?.Report(new SourceBuildProgress(1, 7, "Engine",
                    $"Installing pinned Godot {pin.Version} via ./vx setup"));
                log?.Report($"no Godot {pin.Version} found — running ./vx setup to install the pinned editor");

                var setup = vx.Command("setup", "--profile", "launcher", "--yes");
                await RunAsync(setup.Exe, setup.Args, checkout, log, ct,
                    failureCode: SourceFailure.EditorMissing, environment: vxEnv);

                editor = GodotEditor.Resolve(spec.GodotPath, checkout);
            }

            editor.RequireMatches(pin, GameCheckout.EngineLockPath(checkout));
            log?.Report($"godot {editor.RawVersion} at {editor.Path}");

            // Godot writes its import cache on first open. Non-fatal on purpose: a headless import
            // reports missing-dependency warnings as a non-zero exit on a tree that exports fine, and
            // the release workflow makes the same call for the same reason. Bounded by ImportTimeout so
            // a hung import cannot block the build indefinitely.
            phaseProgress?.Report(new SourceBuildProgress(1, 7, "Engine", "Importing project resources"));
            log?.Report("importing resources");
            await RunAsync(editor.Path, ["--headless", "--path", checkout, "--import"],
                checkout, log, ct, allowFailure: true, timeout: ImportTimeout);

            phaseProgress?.Report(new SourceBuildProgress(1, 7, "Engine",
                $"Fetching pinned {template.Platform} export template"));
            log?.Report($"fetching the pinned {template.Platform} export template " +
                        $"({pin.TemplateTag ?? "untagged"})");

            (string Exe, IReadOnlyList<string> Args) fetchTemplate = vx is not null
                ? vx.Command("engine", "--only", template.Platform)
                : (python, new[]
                {
                    Script(checkout, GameCheckout.FetchTemplateScript(checkout),
                        "tools/data/fetch-engine-template.py"),
                    "--only", template.Platform,
                });

            await RunAsync(fetchTemplate.Exe, fetchTemplate.Args,
                checkout, log, ct, failureCode: SourceFailure.TemplateFetchFailed, environment: vxEnv);

            // Before the export, not after: this catches an emptied custom_template/release in
            // seconds, and that is G10's actual cause. Godot does not fail on an empty field, it
            // silently falls back to the stock template.
            phaseProgress?.Report(new SourceBuildProgress(1, 7, "Engine",
                $"Verifying {preset} export preset"));
            log?.Report($"verifying {preset} is configured to use the pinned template");
            await RunAsync(python,
                [Script(checkout, GameCheckout.VerifyTemplateScript(checkout),
                        "tools/verify-engine-template.py"),
                    "--preset-config", preset],
                checkout, log, ct, failureCode: SourceFailure.VerificationFailed);

            // Step 2: Build
            phaseProgress?.Report(new SourceBuildProgress(2, 7, "Build", "Compiling C# project (Release)"));
            log?.Report("dotnet build");
            var project = GameCheckout.GameProject(checkout);
            string[] buildArgs = project is null
                ? ["build", "-c", "Release"]
                : ["build", Relative(checkout, project), "-c", "Release"];
            await RunAsync(dotnet, buildArgs, checkout, log, ct, environment: dotnetEnv);

            // Step 3: Export
            var exportPath = ExportPathFor(checkout, preset);
            var distDir = GameCheckout.DistDir(checkout, preset);
            Directory.CreateDirectory(Path.GetDirectoryName(exportPath)!);
            await CleanStaleExportOutputAsync(distDir, exportPath, ct);

            phaseProgress?.Report(new SourceBuildProgress(3, 7, "Export", $"Exporting {preset}"));
            log?.Report($"exporting {preset}");
            await RunExportAsync(editor.Path, checkout, preset, exportPath, distDir,
                dotnetEnv, log, ct);

            // Step 4: Verify
            phaseProgress?.Report(new SourceBuildProgress(4, 7, "Verify",
                "Verifying exported binary matches pinned template"));
            log?.Report("verifying the exported binary carries the pinned engine");
            await RunAsync(python,
                [Script(checkout, GameCheckout.VerifyTemplateScript(checkout),
                        "tools/verify-engine-template.py"), "--patches",
                    "--binary", Relative(checkout, exportPath), "--preset", preset],
                checkout, log, ct, failureCode: SourceFailure.VerificationFailed);

            // Step 5: Maps
            if (fetchMaps)
            {
                phaseProgress?.Report(new SourceBuildProgress(5, 7, "Maps", "Fetching compiled map packs"));
                log?.Report("fetching compiled maps");
                (string Exe, IReadOnlyList<string> Args) fetchMapPacks = vx is not null
                    ? vx.Command("maps")
                    : (python, new[]
                    {
                        Script(checkout, GameCheckout.FetchMapsScript(checkout),
                            "tools/data/fetch-maps.py"),
                    });

                await RunAsync(fetchMapPacks.Exe, fetchMapPacks.Args, checkout, log, ct,
                    environment: vxEnv);
            }
            else
            {
                phaseProgress?.Report(new SourceBuildProgress(5, 7, "Maps", "Skipped map fetch"));
            }

            // Step 6: Package
            phaseProgress?.Report(new SourceBuildProgress(6, 7, "Package", "Packaging distribution"));
            log?.Report("packaging");
            await RunPackageAsync(bash, checkout, preset, sha, log, ct);

            RequirePackaged(checkout, preset, exportPath);

            var buildId = BuildIdFor(spec.Ref, preset, sha);
            phaseProgress?.Report(new SourceBuildProgress(6, 7, "Package", $"Staging {buildId}"));
            var dir = await StageAsync(checkout, preset, buildId, sha, platformKey, ct);
            log?.Report($"staged {buildId}");

            return new Result
            {
                Ok = true,
                BuildId = buildId,
                Sha = sha,
                Preset = preset,
                PlatformKey = platformKey,
                EngineVersion = pin.Version,
                EngineTag = pin.TemplateTag,
                EditorPath = editor.Path,
                EditorVersion = editor.RawVersion,
                Dir = dir,
            };
        }
        catch (SourceBuildException ex)
        {
            return new Result { Ok = false, Code = ex.Code, Error = ex.Message };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or InstallInProgressException or InsufficientDiskSpaceException)
        {
            return new Result { Ok = false, Code = SourceFailure.StepFailed, Error = ex.Message };
        }
    }

    /// <summary>Answer "would a build work here, and against which engine", without building.
    ///
    /// Collects every problem rather than stopping at the first, because the answer an operator wants
    /// is the whole list of things to install, not one of them per five-minute round trip.</summary>
    /// <param name="log">Receives progress from the vx doctor pass, whose first run on a cold checkout
    /// spends tens of seconds building vx's task runner.</param>
    /// <param name="vxDoctorTimeout">How long the vx doctor pass may take. <see cref="TimeSpan.Zero"/>
    /// skips it. Callers with a deadline of their own have to be able to say so: the runner API answers
    /// inside a 30-second command envelope, and the default here is generous because a cold checkout
    /// builds vx's task runner before doctor says anything.</param>
    /// <summary>The prerequisites that belong to the BOX rather than to any one source: git, the .NET
    /// SDK, python and bash. Every one is resolved the same way <see cref="Inspect"/> resolves it, and
    /// each failure carries the same message naming what to install.
    ///
    /// <para>Split out so "can this machine build anything at all?" is answerable before a source
    /// exists. It was previously reachable only through <see cref="Inspect"/>, which needs a configured
    /// repo and ref, so the first thing a new operator wanted to know was the one thing they had to
    /// finish the setup to find out.</para>
    ///
    /// <para>The Godot editor is deliberately NOT here. It is a property of a checkout, not of the box:
    /// the version is pinned per-ref in the game repo's tools/godot.lock.json and installed into that
    /// checkout's .godot-bin/ by its own `vx setup`. Two checkouts on one machine can legitimately want
    /// different engines, so there is no box-level answer to give.</para></summary>
    public static IReadOnlyList<ToolReport> InspectTools()
    {
        var tools = new List<ToolReport>();
        foreach (var (name, resolve) in new (string, Func<string>)[]
                 {
                     ("git", () => BuildTools.RequireOnPath("git", SourceFailure.GitMissing,
                         "Install git from https://git-scm.com/downloads.")),
                     ("dotnet", () => BuildTools.RequireOnPath("dotnet", SourceFailure.DotnetMissing,
                         "Install the .NET SDK from https://dotnet.microsoft.com/download.")),
                     ("python", BuildTools.ResolvePython),
                     ("bash", BuildTools.ResolveBash),
                 })
        {
            try
            {
                tools.Add(new ToolReport(name, true, resolve(), null));
            }
            catch (SourceBuildException ex)
            {
                tools.Add(new ToolReport(name, false, null, ex.Message));
            }
        }
        return tools;
    }

    public Task<Preflight> InspectAsync(SourceSpec spec, IProgress<string>? log = null,
        TimeSpan? vxDoctorTimeout = null, CancellationToken ct = default) =>
        InspectCoreAsync(spec, log, vxDoctorTimeout, ct);

    public Preflight Inspect(SourceSpec spec, IProgress<string>? log = null,
        TimeSpan? vxDoctorTimeout = null) =>
        InspectCoreAsync(spec, log, vxDoctorTimeout, CancellationToken.None).GetAwaiter().GetResult();

    private async Task<Preflight> InspectCoreAsync(SourceSpec spec, IProgress<string>? log,
        TimeSpan? vxDoctorTimeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var checkout = CheckoutFor(spec.Name);
        // Mutable: the checkout-dependent checks below (dotnet global.json, editor) update/append here.
        var tools = InspectTools().ToList();
        var problems = tools.Where(t => !t.Ok).Select(t => t.Problem!).ToList();
        var notes = new List<string>();

        var preset = spec.Target ?? DefaultPreset();
        var checkedOut = Directory.Exists(Path.Combine(checkout, ".git"));

        if (!checkedOut)
        {
            // Everything below is read out of the checkout, so with none there the honest answer is
            // "unknown", not "fine". Reporting a clean bill here would be the same mistake
            // verify-engine-template.py refuses to make.
            notes.Add($"Build will clone {spec.Repo} into {checkout} automatically.");
            problems.Add($"no checkout at {checkout} yet — `vortex source build {spec.Name}` clones it " +
                         "automatically, and the engine pin and global.json SDK are verified once it exists");
            return new Preflight
            {
                Name = spec.Name, Repo = spec.Repo, Ref = spec.Ref, Checkout = checkout,
                CheckedOut = false, Preset = preset, PlatformKey = PlatformKeyForPreset(preset),
                Tools = tools, Problems = problems, Notes = notes,
                LastBuildId = spec.LastBuildId, LastBuiltAt = spec.LastBuiltAt,
            };
        }

        ct.ThrowIfCancellationRequested();

        var sha = ReadHeadSha(BuildTools.FindOnPath("git") ?? "git", checkout);

        if (sha is null)
            // There is a .git here and git still cannot name HEAD, which is what an interrupted clone
            // leaves behind. BuildAsync self-recovers this by deleting and cloning fresh, and Inspect
            // flags it honestly.
            problems.Add($"{checkout} has a .git directory but git cannot read HEAD there, so the " +
                         $"clone is incomplete. `vortex source build {spec.Name}` will delete and " +
                         $"re-clone it automatically, or run `vortex source remove {spec.Name} --purge`.");

        // Verify that the host's .NET SDK satisfies this checkout's global.json.
        var dotnetIndex = tools.FindIndex(t => t.Name == "dotnet");
        if (dotnetIndex >= 0 && tools[dotnetIndex].Ok && tools[dotnetIndex].Path is { } dotnetPath)
        {
            try
            {
                var sdkVer = BuildTools.VerifyDotnetForCheckout(dotnetPath, checkout);
                tools[dotnetIndex] = new ToolReport("dotnet", true, $"{dotnetPath} ({sdkVer})", null);
            }
            catch (SourceBuildException ex)
            {
                tools[dotnetIndex] = new ToolReport("dotnet", false, null, ex.Message);
                problems.Add(ex.Message);
            }
        }

        ct.ThrowIfCancellationRequested();

        EnginePin? pin = null;
        TemplatePin? template = null;
        try
        {
            pin = EnginePin.Read(checkout);
            template = ResolveTemplate(pin, preset, checkout);
        }
        catch (SourceBuildException ex)
        {
            problems.Add(ex.Message);
        }

        var vx = Vx.Find(checkout);

        if (pin is not null)
        {
            try
            {
                var editor = GodotEditor.Resolve(spec.GodotPath, checkout);
                editor.RequireMatches(pin, GameCheckout.EngineLockPath(checkout));
                tools.Add(new ToolReport("godot", true, $"{editor.Path} ({editor.RawVersion})", null));
            }
            catch (SourceBuildException ex) when (ex.Code == SourceFailure.EditorMissing && vx is not null)
            {
                // Auto-handled by BuildAsync via `./vx setup --profile launcher --yes`: report clearly
                // without marking a healthy fresh box as broken.
                tools.Add(new ToolReport("godot", true,
                    $"auto-install ({pin.Version} via ./vx setup)", null));
                notes.Add($"Godot {pin.Version} is not installed yet — Build will auto-install the " +
                          "pinned editor into .godot-bin/ via ./vx setup.");
            }
            catch (SourceBuildException ex)
            {
                tools.Add(new ToolReport("godot", false, null, ex.Message));
                problems.Add(ex.Message);
            }
        }

        // Present is not the same as verified: the build re-checks the sha256 through
        // fetch-engine-template.py, which is the tool that owns that answer. Size is the cheap tell.
        var templatePath = template is null
            ? null
            : Path.Combine(GameCheckout.TemplateDir(checkout), template.FileName);
        var templatePresent = templatePath is not null && File.Exists(templatePath) &&
                              (template!.Bytes == 0 || new FileInfo(templatePath).Length == template.Bytes);
        if (template is not null && !templatePresent)
            notes.Add($"Export template {template.FileName} is not cached yet — Build will fetch it automatically.");

        ct.ThrowIfCancellationRequested();

        var budget = vxDoctorTimeout ?? TimeSpan.FromMinutes(2);
        var vxDoctor = budget <= TimeSpan.Zero || vx is null
            ? null
            : await vx.DoctorAsync(budget, log, ct).ConfigureAwait(false);

        return new Preflight
        {
            Name = spec.Name,
            Repo = spec.Repo,
            Ref = spec.Ref,
            Checkout = checkout,
            CheckedOut = true,
            Sha = sha,
            Preset = preset,
            PlatformKey = PlatformKeyForPreset(preset),
            EngineVersion = pin?.Version,
            EngineTag = pin?.TemplateTag,
            TemplateFile = template?.FileName,
            TemplatePresent = templatePresent,
            Tools = tools,
            Problems = problems,
            Notes = notes,
            VxDoctor = vxDoctor,
            LastBuildId = spec.LastBuildId,
            LastBuiltAt = spec.LastBuiltAt,
        };
    }

    /// <summary>The build store's id for a source build.
    ///
    /// The plan writes this as `source:{ref}@{sha}`; the preset is in it because four presets now
    /// exist and two of them build on the same OS. Without it, building linux-client and then
    /// linux-dedicated from one ref would have the second silently replace the first under an id that
    /// no longer describes it.</summary>
    public static string BuildIdFor(string reference, string preset, string sha) =>
        $"source:{preset}:{reference}@{sha[..Math.Min(7, sha.Length)]}";

    internal static string CurrentTemplatePlatform(bool isWindows, bool isMacOs, Architecture arch)
    {
        if (isWindows) return "windows";
        if (isMacOs) return "macos";
        return arch switch
        {
            Architecture.Arm64 => "linux-arm64",
            Architecture.X64 => "linux",
            _ => $"linux-{arch.ToString().ToLowerInvariant()}",
        };
    }

    internal static bool IsTemplatePlatformCompatible(string templatePlatform,
        bool isWindows, bool isMacOs, Architecture arch)
    {
        if (isMacOs)
            return string.Equals(templatePlatform, "macos", StringComparison.Ordinal)
                   && arch is Architecture.X64 or Architecture.Arm64;

        return string.Equals(templatePlatform, CurrentTemplatePlatform(isWindows, isMacOs, arch),
            StringComparison.Ordinal);
    }

    private static TemplatePin ResolveTemplate(EnginePin pin, string preset, string checkout)
    {
        var template = pin.TemplateForPreset(preset);

        if (template is null)
        {
            var known = ExportPresets.Read(checkout).Keys.OrderBy(k => k, StringComparer.Ordinal);
            throw new SourceBuildException(SourceFailure.PresetUnknown,
                $"{GameCheckout.EngineLockPath(checkout)} pins no engine template for preset " +
                $"'{preset}'. Pinned presets: {string.Join(", ", pin.KnownPresets)}. " +
                $"export_presets.cfg defines: {string.Join(", ", known)}. A preset with no pinned " +
                "template would export against whatever stock template this box happens to have, so " +
                "the launcher refuses rather than guessing.");
        }

        // ADR-0014: cross-OS / cross-arch Godot exports are unreliable, and one that silently produces
        // a broken binary is worse than one that refuses. The lockfile already names the platform
        // (windows, linux, linux-arm64, macos), so check both OS and CPU architecture.
        var arch = RuntimeInformation.ProcessArchitecture;
        var here = CurrentTemplatePlatform(OperatingSystem.IsWindows(), OperatingSystem.IsMacOS(), arch);

        if (!IsTemplatePlatformCompatible(template.Platform,
                OperatingSystem.IsWindows(), OperatingSystem.IsMacOS(), arch))
            throw new SourceBuildException(SourceFailure.CrossPlatform,
                $"preset '{preset}' builds for {template.Platform} and this box is {here}. A runner " +
                "builds only for its own platform (ADR-0014): cross-OS Godot exports are unreliable " +
                "and fail by producing a broken binary rather than by refusing. Build this preset on " +
                $"a {template.Platform} box.");

        if (PlatformKeyForPreset(preset) is null)
            throw new SourceBuildException(SourceFailure.PresetUnknown,
                $"preset '{preset}' has no manifest platform key in PlatformKey.ZipSuffixMap, so a " +
                "build from it could not be staged where an instance would find it. Add it there " +
                "alongside the release-artifact naming it already describes.");

        return template;
    }

    /// <summary>Assert the export directory is a layout a player could run, rather than a bare binary.
    ///
    /// The content directory is derived from the artifact's own shape rather than from the preset
    /// name: a .app is a bundle and its data goes inside it, anything else gets data beside it. Keying
    /// on "macos-client" would be a second copy of package.sh's rule, and the copy is what goes stale.
    /// A staged build missing its content starts and then finds no maps, which reads as a broken game
    /// rather than an incomplete build.</summary>
    private static void RequirePackaged(string checkout, string preset, string exportPath)
    {
        var bundle = exportPath.EndsWith(".app", StringComparison.OrdinalIgnoreCase);
        var content = bundle
            ? Path.Combine(exportPath, "Contents", "Resources", "data")
            : Path.Combine(GameCheckout.DistDir(checkout, preset), "data");

        if (!File.Exists(exportPath) && !Directory.Exists(exportPath))
            throw new SourceBuildException(SourceFailure.PackageFailed,
                $"packaging removed or never produced {exportPath}");

        if (!Directory.Exists(content) || !Directory.EnumerateFileSystemEntries(content).Any())
            throw new SourceBuildException(SourceFailure.PackageFailed,
                $"tools/package.sh left no game content at {content}, so this build would start and " +
                "find nothing to load. Its output is above; the usual cause is an empty data/ in the " +
                "checkout, which `python tools/data/fetch-maps.py` fills for maps and which is " +
                "otherwise committed.");
    }

    private static string ExportPathFor(string checkout, string preset)
    {
        var presets = ExportPresets.Read(checkout);
        if (!presets.TryGetValue(preset, out var configured) || configured.Length == 0)
            throw new SourceBuildException(SourceFailure.PresetUnknown,
                $"export_presets.cfg has no preset '{preset}' with an export_path. Defined: " +
                $"{string.Join(", ", presets.Keys.OrderBy(k => k, StringComparer.Ordinal))}");

        var relative = configured.StartsWith("res://", StringComparison.Ordinal)
            ? configured["res://".Length..]
            : configured;

        return Path.GetFullPath(Path.Combine(checkout, relative.Replace('/', Path.DirectorySeparatorChar)));
    }

    /// <summary>HEAD's commit, or null if git could not name one.</summary>
    private static string? ReadHeadSha(string git, string checkout)
    {
        var (exitCode, stdout, _) = BuildTools.CaptureResult(git, ["-C", checkout, "rev-parse", "HEAD"]);
        var output = stdout.Trim();
        return exitCode == 0 && output.Length >= 7 && output.All(Uri.IsHexDigit) ? output : null;
    }

    private static bool IsFullCommitSha(string reference) =>
        reference.Length == 40 && reference.All(Uri.IsHexDigit);

    internal async Task<string> FetchAsync(string git, SourceSpec spec, string checkout,
        IProgress<string>? log, CancellationToken ct, TimeSpan[]? retryBackoffs = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(checkout)!);

        // Self-recover a partial, empty, or corrupt checkout before trying to fetch into it.
        if (Directory.Exists(checkout)
            && (!Directory.Exists(Path.Combine(checkout, ".git")) || ReadHeadSha(git, checkout) is null))
        {
            log?.Report($"checkout at {checkout} is incomplete or corrupt — deleting and cloning fresh");
            await IoRetry.DeleteTreeAsync(checkout, ct);
        }

        var backoffs = retryBackoffs ?? GitFetchBackoffs;

        if (!Directory.Exists(Path.Combine(checkout, ".git")))
        {
            log?.Report($"cloning {spec.Repo}");
            // Blobless: the history is needed to check out a ref, the historical file contents are
            // not, and this repo's assets make a full clone many gigabytes.
            await RunAsync(git, ["clone", "--filter=blob:none", spec.Repo, checkout],
                Path.GetDirectoryName(checkout)!, log, ct, failureCode: SourceFailure.GitFailed);
        }
        else
        {
            // Keep origin URL in sync if the operator repointed this source to a fork or mirror.
            var (remoteExit, remoteOut, _) = BuildTools.CaptureResult(
                git, ["-C", checkout, "remote", "get-url", "origin"]);
            var currentOrigin = remoteOut.Trim();
            if (remoteExit != 0)
            {
                log?.Report($"adding origin remote {spec.Repo}");
                await RunAsync(git, ["remote", "add", "origin", spec.Repo],
                    checkout, log, ct, failureCode: SourceFailure.GitFailed);
            }
            else if (!string.Equals(currentOrigin, spec.Repo, StringComparison.Ordinal))
            {
                log?.Report($"updating origin URL to {spec.Repo}");
                await RunAsync(git, ["remote", "set-url", "origin", spec.Repo],
                    checkout, log, ct, failureCode: SourceFailure.GitFailed);
            }

            log?.Report("fetching");
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await RunAsync(git, ["fetch", "--prune", "--tags", "--force", "origin"],
                        checkout, log, ct, failureCode: SourceFailure.GitFailed);
                    break;
                }
                catch (SourceBuildException) when (!ct.IsCancellationRequested && attempt < backoffs.Length)
                {
                    var wait = backoffs[attempt];
                    log?.Report($"git fetch failed (attempt {attempt + 1}/{backoffs.Length + 1}); retrying in {(int)wait.TotalSeconds}s…");
                    await Task.Delay(wait, ct);
                }
            }
        }

        // If spec.Ref looks like a 40-char commit SHA not yet resolved locally, ask origin for it directly.
        if (IsFullCommitSha(spec.Ref))
        {
            var (hasSha, _, _) = BuildTools.CaptureResult(
                git, ["-C", checkout, "rev-parse", "--verify", "--quiet", $"{spec.Ref}^{{commit}}"]);
            if (hasSha != 0)
            {
                log?.Report($"fetching commit {spec.Ref[..7]} from origin");
                await RunAsync(git, ["fetch", "origin", spec.Ref], checkout, log, ct,
                    allowFailure: true, failureCode: SourceFailure.GitFailed);
            }
        }

        // Handle force-pushed / diverged branches cleanly: if origin has a remote-tracking branch
        // matching spec.Ref, reset the local branch directly to refs/remotes/origin/<ref> instead of
        // relying on `git pull --ff-only` (which silently failed on force-pushes).
        var remoteRef = $"refs/remotes/origin/{spec.Ref}";
        var (remoteBranchExit, _, _) = BuildTools.CaptureResult(
            git, ["-C", checkout, "rev-parse", "--verify", "--quiet", remoteRef]);
        if (remoteBranchExit == 0)
        {
            await RunAsync(git, ["checkout", "--force", "-B", spec.Ref, remoteRef],
                checkout, log, ct, failureCode: SourceFailure.GitFailed);
        }
        else
        {
            // --force also discards the nuget.config edit RepairNuGetSourcesAsync may have made last
            // build, which is what keeps that edit from accumulating or drifting.
            await RunAsync(git, ["checkout", "--force", spec.Ref],
                checkout, log, ct, failureCode: SourceFailure.GitFailed);
        }

        // Clean stale override.cfg left by dev runs without touching .godot-bin/,
        // tools/engine-templates/, data/maps/, or .godot/.
        var overrideCfg = Path.Combine(checkout, "override.cfg");
        if (File.Exists(overrideCfg))
        {
            try
            {
                File.Delete(overrideCfg);
                log?.Report("removed stale override.cfg");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        var sha = ReadHeadSha(git, checkout)
                  ?? throw new SourceBuildException(SourceFailure.GitFailed,
                      $"could not read HEAD in {checkout} after checking out '{spec.Ref}'");

        log?.Report($"at {sha[..7]}");
        return sha;
    }

    private FileStream AcquireCheckoutLock(string name)
    {
        var lockPath = CheckoutLockPath(name);
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        try
        {
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None, bufferSize: 1, FileOptions.None);
        }
        catch (IOException) when (InstallLock.HeldByAnother(lockPath))
        {
            throw new SourceBuildException(SourceFailure.StepFailed,
                $"another source build for '{name}' is already running (lock held at {lockPath}) — " +
                "wait for it to finish, then try again.");
        }
    }

    private void EnsureDiskSpace(string path, long requiredBytes, string operation)
    {
        if (_freeSpace(path) is not { } free || free >= requiredBytes)
            return;
        throw new SourceBuildException(SourceFailure.StepFailed,
            $"Not enough disk space to {operation}: need at least {DiskSpace.Format(requiredBytes)} free " +
            $"in {path}, and {DiskSpace.Format(free)} is available.");
    }

    /// <summary>Remove stale export artifacts before running Godot so a failed export can never
    /// masquerade as success using a leftover binary or stale .NET assembly folder.</summary>
    internal static async Task CleanStaleExportOutputAsync(string distDir, string exportPath, CancellationToken ct)
    {
        if (File.Exists(exportPath))
            await IoRetry.RunAsync(() => { if (File.Exists(exportPath)) File.Delete(exportPath); }, ct);
        else if (Directory.Exists(exportPath))
            await IoRetry.DeleteTreeAsync(exportPath, ct);

        if (!exportPath.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
        {
            var siblingPck = Path.ChangeExtension(exportPath, ".pck");
            if (File.Exists(siblingPck))
                await IoRetry.RunAsync(() => { if (File.Exists(siblingPck)) File.Delete(siblingPck); }, ct);
        }

        if (!Directory.Exists(distDir))
            return;

        foreach (var tmp in Directory.EnumerateFiles(distDir, "*.tmp", SearchOption.AllDirectories).ToList())
            await IoRetry.RunAsync(() => { if (File.Exists(tmp)) File.Delete(tmp); }, ct);

        foreach (var dataDir in Directory.EnumerateDirectories(distDir, "data_*", SearchOption.TopDirectoryOnly).ToList())
            await IoRetry.DeleteTreeAsync(dataDir, ct);
    }

    internal static string? DetectDotnetExportError(string line)
    {
        const string marker = "ERROR: Export .NET Project:";
        var plain = StripAnsi(line);
        var idx = plain.IndexOf(marker, StringComparison.Ordinal);
        return idx < 0 ? null : plain[(idx + marker.Length)..].Trim();
    }

    internal static bool IsCrashMarkerLine(string line)
    {
        var plain = StripAnsi(line);
        return plain.Contains("handle_crash:", StringComparison.Ordinal)
               || plain.Contains("Program crashed with signal", StringComparison.Ordinal);
    }

    internal static bool IsSavepackDoneLine(string line) =>
        SavepackDoneRegex.IsMatch(StripAnsi(line));

    internal static bool IsSavepackStartLine(string line)
    {
        var plain = StripAnsi(line);
        return plain.Contains("savepack", StringComparison.OrdinalIgnoreCase)
               && !plain.Contains("DONE", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Verify an exported binary ends with Godot's 4-byte ASCII embedded-PCK trailer
    /// (<c>GDPC</c>), or has a sibling <c>.pck</c>, and that no leftover <c>*.tmp</c> files remain.</summary>
    internal static void VerifyExportArtifact(string distDir, string exportPath, string preset)
    {
        if (Directory.Exists(distDir))
        {
            var leftoverTmps = Directory.EnumerateFiles(distDir, "*.tmp", SearchOption.AllDirectories)
                .Select(Path.GetFileName)
                .Where(n => n is not null)
                .Cast<string>()
                .ToArray();
            if (leftoverTmps.Length > 0)
                throw new SourceBuildException(SourceFailure.ExportFailed,
                    $"export of '{preset}' left temporary file(s) in {distDir} " +
                    $"({string.Join(", ", leftoverTmps)}), indicating Godot aborted before finishing.");
        }

        if (!File.Exists(exportPath) && !Directory.Exists(exportPath))
            throw new SourceBuildException(SourceFailure.ExportFailed,
                $"the export produced nothing at {exportPath}. Godot's headless export exits " +
                "non-zero on warnings, so the real failure is above this line in the streamed log.");

        if (!exportPath.EndsWith(".app", StringComparison.OrdinalIgnoreCase) && File.Exists(exportPath))
        {
            var siblingPck = Path.ChangeExtension(exportPath, ".pck");
            if (!File.Exists(siblingPck) && !HasEmbeddedPckTrailer(exportPath))
                throw new SourceBuildException(SourceFailure.ExportFailed,
                    $"the export of '{preset}' wrote {exportPath}, but it is truncated or missing its " +
                    "embedded game pack (missing GDPC trailer and no sibling .pck file).");
        }
    }

    internal static bool HasEmbeddedPckTrailer(string filePath)
    {
        try
        {
            using var fs = File.OpenRead(filePath);
            if (fs.Length < 12)
                return false;
            fs.Seek(-4, SeekOrigin.End);
            Span<byte> magic = stackalloc byte[4];
            fs.ReadExactly(magic);
            return magic[0] == (byte)'G' && magic[1] == (byte)'D'
                   && magic[2] == (byte)'P' && magic[3] == (byte)'C';
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Run Godot <c>--headless --export-release</c> with hang, crash, .NET-error, and PCK
    /// protection modeled after VortexArena's <c>ExecUntilDone</c> and <c>ValidateExportRun</c>.</summary>
    internal static async Task RunExportAsync(
        string editorExe, string checkout, string preset, string exportPath, string distDir,
        IReadOnlyDictionary<string, string>? environment, IProgress<string>? log, CancellationToken ct,
        TimeSpan? overallTimeout = null, TimeSpan? settleTimeout = null, TimeSpan? quiesceDuration = null)
    {
        await RunExportProcessAsync(
            editorExe,
            ["--headless", "--path", checkout, "--export-release", preset, exportPath],
            checkout, preset, exportPath, distDir, environment, log, ct,
            overallTimeout ?? ExportOverallTimeout,
            settleTimeout ?? ExportSettleTimeout,
            quiesceDuration ?? ExportQuiesceDuration);
    }

    internal static async Task RunExportProcessAsync(
        string exe, IReadOnlyList<string> args, string workingDir, string preset,
        string exportPath, string distDir, IReadOnlyDictionary<string, string>? environment,
        IProgress<string>? log, CancellationToken ct,
        TimeSpan overallTimeout, TimeSpan settleTimeout, TimeSpan quiesceDuration)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        if (environment is not null)
            foreach (var (name, value) in environment)
                psi.Environment[name] = value;
        SanitizeBrokenGitConfigEnv(psi.Environment);

        Process process;
        try
        {
            process = Process.Start(psi)
                      ?? throw new SourceBuildException(SourceFailure.ExportFailed, $"could not start {exe}");
        }
        catch (Win32Exception ex)
        {
            throw new SourceBuildException(SourceFailure.ExportFailed, $"could not run {exe}: {ex.Message}");
        }

        var doneTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stateLock = new object();
        string? dotnetError = null;
        string? crashLine = null;
        var sawSavepackStart = false;
        var sawSavepackDone = false;

        void OnLine(string? line)
        {
            if (line is null)
                return;
            log?.Report(line);

            var plain = StripAnsi(line);
            lock (stateLock)
            {
                dotnetError ??= DetectDotnetExportError(plain);
                if (crashLine is null && IsCrashMarkerLine(plain))
                    crashLine = plain.Trim();
                if (IsSavepackStartLine(plain))
                    sawSavepackStart = true;
                if (IsSavepackDoneLine(plain))
                {
                    sawSavepackDone = true;
                    doneTcs.TrySetResult();
                }
            }
        }

        var timedOut = false;
        var settleTimedOut = false;

        using (process)
        {
            process.OutputDataReceived += (_, e) => OnLine(e.Data);
            process.ErrorDataReceived += (_, e) => OnLine(e.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var overallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            overallCts.CancelAfter(overallTimeout);

            var exitTask = process.WaitForExitAsync(overallCts.Token);
            try
            {
                var winner = await Task.WhenAny(exitTask, doneTcs.Task);
                if (winner == exitTask)
                {
                    await exitTask; // propagate cancellation/timeout if cancelled
                }
                else
                {
                    // Saw `[ DONE ] savepack`. Godot 4.6.3 can hang on a lingering thread while still
                    // flushing the binary or copying .NET assemblies into data_*. Wait for the output
                    // directory to quiesce (stable size/mtime and no *.tmp files) before killing.
                    var settled = await WaitForExportQuiescenceAsync(
                        process, distDir, settleTimeout, quiesceDuration, ct);
                    if (!process.HasExited)
                    {
                        if (!settled)
                            settleTimedOut = true;
                        else
                            log?.Report("export output settled after savepack — stopping lingering Godot process");
                        BuildTools.TryKillProcessTree(process);
                        try { process.WaitForExit(5_000); } catch (InvalidOperationException) { }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                BuildTools.TryKillProcessTree(process);
                if (ct.IsCancellationRequested)
                    throw;
                timedOut = true;
                try { process.WaitForExit(5_000); } catch (InvalidOperationException) { }
            }

            if (process.HasExited)
            {
                try { process.WaitForExit(5_000); } catch (InvalidOperationException) { }
            }
        }

        string? capturedDotnetError;
        string? capturedCrashLine;
        bool capturedStart, capturedDone;
        lock (stateLock)
        {
            capturedDotnetError = dotnetError;
            capturedCrashLine = crashLine;
            capturedStart = sawSavepackStart;
            capturedDone = sawSavepackDone;
        }

        if (timedOut)
            throw new SourceBuildException(SourceFailure.ExportFailed,
                $"Godot export of '{preset}' timed out after {(int)overallTimeout.TotalMinutes} minute(s) " +
                "before reaching [ DONE ] savepack.");

        if (capturedDotnetError is not null)
            throw new SourceBuildException(SourceFailure.ExportFailed,
                $"Godot .NET export failed for '{preset}': {capturedDotnetError}");

        if (capturedCrashLine is not null)
            throw new SourceBuildException(SourceFailure.ExportFailed,
                $"Godot crashed while exporting '{preset}': {capturedCrashLine}");

        if (capturedStart && !capturedDone)
            throw new SourceBuildException(SourceFailure.ExportFailed,
                $"Godot started savepack for '{preset}' but stopped before reaching [ DONE ] savepack.");

        if (settleTimedOut)
            throw new SourceBuildException(SourceFailure.ExportFailed,
                $"export output in {distDir} did not settle within {(int)settleTimeout.TotalSeconds}s " +
                "after savepack (temporary files or .NET assembly copies were still in progress).");

        VerifyExportArtifact(distDir, exportPath, preset);
    }

    private static async Task<bool> WaitForExportQuiescenceAsync(
        Process process, string distDir, TimeSpan settleTimeout, TimeSpan quiesceDuration, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var pollMs = Math.Clamp((int)(quiesceDuration.TotalMilliseconds / 6), 50, 500);
        var lastSnapshot = SnapshotDistDir(distDir);
        var stableMs = 0L;

        while (sw.Elapsed < settleTimeout && !process.HasExited)
        {
            await Task.Delay(pollMs, ct);
            if (process.HasExited)
                return true;

            var current = SnapshotDistDir(distDir);
            if (!current.HasTmpFiles && current.FileCount > 0
                && current.NewestWriteTicks == lastSnapshot.NewestWriteTicks
                && current.TotalBytes == lastSnapshot.TotalBytes
                && current.FileCount == lastSnapshot.FileCount)
            {
                stableMs += pollMs;
                if (stableMs >= (long)quiesceDuration.TotalMilliseconds)
                    return true;
            }
            else
            {
                stableMs = 0;
                lastSnapshot = current;
            }
        }

        return process.HasExited;
    }

    private readonly record struct DistDirSnapshot(long NewestWriteTicks, long TotalBytes, int FileCount, bool HasTmpFiles);

    private static DistDirSnapshot SnapshotDistDir(string distDir)
    {
        if (!Directory.Exists(distDir))
            return default;

        long newest = 0;
        long totalBytes = 0;
        var count = 0;
        var hasTmp = false;
        try
        {
            foreach (var file in Directory.EnumerateFiles(distDir, "*", SearchOption.AllDirectories))
            {
                count++;
                if (file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    hasTmp = true;
                var info = new FileInfo(file);
                totalBytes += info.Length;
                var ticks = info.LastWriteTimeUtc.Ticks;
                if (ticks > newest)
                    newest = ticks;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Mid-copy race: treat as changing so the next poll re-checks.
            return new DistDirSnapshot(DateTime.UtcNow.Ticks, -1, -1, true);
        }

        return new DistDirSnapshot(newest, totalBytes, count, hasTmp);
    }

    /// <summary>Run <c>tools/package.sh --no-zip</c> and validate its exit code strictly: exit 0 is
    /// success, exit 1 is tolerated ONLY when output contained <c>"Done. Distributions in "</c>
    /// (pre-fix game refs where the script's last statement was <c>$do_zip &amp;&amp; info ...</c>); any
    /// other non-zero exit fails with <see cref="SourceFailure.PackageFailed"/>.</summary>
    internal static async Task RunPackageAsync(string bash, string checkout, string preset, string sha,
        IProgress<string>? log, CancellationToken ct)
    {
        var script = Script(checkout, GameCheckout.PackageScript(checkout), "tools/package.sh");
        await RunPackageCommandAsync(bash, [script, "--no-zip", "--version", sha[..7], preset],
            checkout, log, ct);
    }

    internal static async Task RunPackageCommandAsync(string exe, IReadOnlyList<string> args,
        string workingDir, IProgress<string>? log, CancellationToken ct)
    {
        var sawDoneMarker = false;
        var (exitCode, tail) = await RunWithCaptureAsync(
            exe, args, workingDir, log, ct,
            failureCode: SourceFailure.PackageFailed,
            onLine: line =>
            {
                if (StripAnsi(line).Contains("Done. Distributions in ", StringComparison.Ordinal))
                    sawDoneMarker = true;
            });

        if (exitCode == 0 || (exitCode == 1 && sawDoneMarker))
            return;

        throw new SourceBuildException(SourceFailure.PackageFailed,
            $"{Path.GetFileName(exe)} {string.Join(' ', args)} exited with {exitCode}" +
            (tail.Length == 0 ? "" : ":\n  " + string.Join("\n  ", tail)));
    }

    /// <summary>Drop package sources that point at a directory this box does not have.
    ///
    /// The game's nuget.config adds the Godot editor's bundled nupkgs folder as a local source, which
    /// is an absolute path to one dev machine. NuGet hard-fails on a missing local source, so without
    /// this every source build fails at restore on every box that is not that machine - including all
    /// of Linux, which is where the dedicated-server preset is built. The release workflow solves it
    /// the same way, by name; this generalises to any dev-local source because the failure is the
    /// same whatever the key is called.
    ///
    /// The edit is transient: the next build's `git checkout --force` restores the file.</summary>
    private static async Task RepairNuGetSourcesAsync(string checkout, string dotnet,
        IProgress<string>? log, CancellationToken ct)
    {
        var config = GameCheckout.NuGetConfigPath(checkout);
        if (!File.Exists(config))
            return;

        XDocument document;
        try
        {
            document = XDocument.Load(config);
        }
        catch (XmlException)
        {
            return; // a malformed nuget.config is the restore's failure to report, not this method's
        }

        foreach (var source in document.Descendants("packageSources").Elements("add").ToList())
        {
            var key = source.Attribute("key")?.Value;
            var value = source.Attribute("value")?.Value;
            if (key is null || value is null || value.Contains("://", StringComparison.Ordinal))
                continue;

            var directory = Path.IsPathFullyQualified(value) ? value : Path.Combine(checkout, value);
            if (Directory.Exists(directory))
                continue;

            log?.Report($"dropping NuGet source '{key}' ({value}): not present on this box");
            await RunAsync(dotnet, ["nuget", "remove", "source", key, "--configfile", config],
                checkout, log, ct, allowFailure: true);
        }
    }

    internal async Task<string> StageAsync(string checkout, string preset, string buildId, string sha,
        string platformKey, CancellationToken ct)
    {
        var dirName = BuildRecord.SafeDirName(buildId);
        var destination = Path.Combine(_paths.VersionsDir, dirName);
        var exported = GameCheckout.DistDir(checkout, preset);

        if (!Directory.Exists(exported))
            throw new SourceBuildException(SourceFailure.PackageFailed,
                $"nothing to stage at {exported}");

        var needed = DirectorySize(exported) + StageHeadroomBytes;
        EnsureDiskSpace(_paths.VersionsDir, needed, $"stage '{buildId}'");

        _paths.EnsureCreated();
        var stagingDir = Path.Combine(_paths.StagingDir, "source-stage-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(stagingDir);
            CopyTree(exported, Path.Combine(stagingDir, preset), ct);

            using var installLock = InstallLock.Acquire(_paths);
            Directory.CreateDirectory(_paths.VersionsDir);
            await IoRetry.ReplaceDirectoryAsync(stagingDir, destination, ct);

            _builds.Register(new BuildRecord
            {
                Id = buildId,
                DirName = dirName,
                Version = sha[..7],
                PlatformKey = platformKey,
                // package.sh lays the content in beside the binary, so a source build is always the
                // single-directory "complete" layout, never the shared-asset-store one.
                Layout = InstalledState.LayoutComplete,
                Root = preset,
                Provider = BuildProviders.Source,
                InstalledAt = DateTimeOffset.UtcNow,
            });

            return destination;
        }
        finally
        {
            if (Directory.Exists(stagingDir))
            {
                try { await IoRetry.DeleteTreeAsync(stagingDir, CancellationToken.None); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static long DirectorySize(string dir)
    {
        if (!Directory.Exists(dir))
            return 0;

        long total = 0;
        var stack = new Stack<string>();
        stack.Push(dir);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            foreach (var entry in new DirectoryInfo(current).EnumerateFileSystemInfos())
            {
                if (entry.LinkTarget is not null)
                    continue;
                if (entry is DirectoryInfo subDir)
                    stack.Push(subDir.FullName);
                else if (entry is FileInfo file)
                    total += file.Length;
            }
        }
        return total;
    }

    /// <summary>Copy a tree, preserving symlinks as symlinks and honouring cancellation.
    ///
    /// The same failure ArchiveExtractor exists for: a macOS .app's Frameworks directory is symlinks,
    /// and dereferencing them produces a bundle that looks complete and will not launch. It also keeps
    /// the copy from following a link out of the tree.</summary>
    private static void CopyTree(string from, string to, CancellationToken ct)
    {
        Directory.CreateDirectory(to);

        foreach (var entry in new DirectoryInfo(from).EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            var destination = Path.Combine(to, entry.Name);

            if (entry.LinkTarget is { } target)
            {
                try
                {
                    if (entry is DirectoryInfo)
                        Directory.CreateSymbolicLink(destination, target);
                    else
                        File.CreateSymbolicLink(destination, target);
                    continue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Windows needs a privilege for this and Godot's Windows export has no symlinks
                    // in it, so falling through to a plain copy is right there and wrong on macOS,
                    // where the link is the point. Let the macOS case fail loudly instead.
                    if (!OperatingSystem.IsWindows())
                        throw;
                }
            }

            if (entry is DirectoryInfo directory)
                CopyTree(directory.FullName, destination, ct);
            else
                File.Copy(entry.FullName, destination, overwrite: true);
        }
    }

    /// <summary>A game-repo script's path, checked for existence first.
    ///
    /// Without the check, a checkout too old to carry the script fails as "python: can't open file",
    /// which reads as a broken launcher. With it, the message names the file and says the ref predates
    /// the tooling, which is the actual situation.</summary>
    private static string Script(string checkout, string path, string description) =>
        Relative(checkout, GameCheckout.Require(path, description));

    /// <summary>Arguments are passed to the game's own scripts relative to the checkout, because the
    /// checkout is the working directory and a relative path keeps their messages readable.
    ///
    /// Forward slashes on every platform. Python and the Windows API both take either, but one of
    /// these arguments is a script path handed to bash, where a backslash is an escape character
    /// waiting for the wrong filename to make it matter.</summary>
    private static string Relative(string checkout, string path) =>
        Path.GetRelativePath(checkout, path).Replace('\\', '/');

    private static async Task RunAsync(string exe, IReadOnlyList<string> args, string workingDir,
        IProgress<string>? log, CancellationToken ct, bool allowFailure = false,
        string failureCode = SourceFailure.StepFailed,
        IReadOnlyDictionary<string, string>? environment = null,
        TimeSpan? timeout = null)
    {
        var (exitCode, lines) = await RunWithCaptureAsync(
            exe, args, workingDir, log, ct, failureCode, environment, timeout);

        if (exitCode == 0 || allowFailure)
            return;

        throw new SourceBuildException(failureCode,
            $"{Path.GetFileName(exe)} {string.Join(' ', args)} exited with {exitCode}" +
            (lines.Length == 0 ? "" : ":\n  " + string.Join("\n  ", lines)));
    }

    private static async Task<(int ExitCode, string[] Tail)> RunWithCaptureAsync(
        string exe, IReadOnlyList<string> args, string workingDir,
        IProgress<string>? log, CancellationToken ct,
        string failureCode = SourceFailure.StepFailed,
        IReadOnlyDictionary<string, string>? environment = null,
        TimeSpan? timeout = null,
        Action<string>? onLine = null)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        if (environment is not null)
            foreach (var (name, value) in environment)
                psi.Environment[name] = value;
        SanitizeBrokenGitConfigEnv(psi.Environment);

        Process process;
        try
        {
            process = Process.Start(psi)
                      ?? throw new SourceBuildException(failureCode, $"could not start {exe}");
        }
        catch (Win32Exception ex)
        {
            throw new SourceBuildException(failureCode, $"could not run {exe}: {ex.Message}");
        }

        // The last few lines, so a failure message carries the reason. The whole stream reaches the
        // operator through `log`, but under --json the envelope is what a script reads, and an
        // envelope saying only "exited with 1" sends them back to scroll a build log.
        var tail = new Queue<string>();

        void Record(string? line)
        {
            if (line is null)
                return;
            log?.Report(line);
            onLine?.Invoke(line);
            lock (tail)
            {
                tail.Enqueue(line);
                if (tail.Count > 12)
                    tail.Dequeue();
            }
        }

        using (process)
        {
            process.OutputDataReceived += (_, e) => Record(e.Data);
            process.ErrorDataReceived += (_, e) => Record(e.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var linkedCts = timeout is { } t
                ? CancellationTokenSource.CreateLinkedTokenSource(ct)
                : null;
            if (linkedCts is not null && timeout is { } limit)
                linkedCts.CancelAfter(limit);

            var waitToken = linkedCts?.Token ?? ct;
            try
            {
                await process.WaitForExitAsync(waitToken);
            }
            catch (OperationCanceledException)
            {
                // A cancelled or timed-out build must not leave a Godot export or clone running.
                BuildTools.TryKillProcessTree(process);
                if (ct.IsCancellationRequested)
                    throw;

                log?.Report($"{Path.GetFileName(exe)} timed out after {(int)timeout!.Value.TotalMinutes}m — terminated");
                return (-1, [$"{Path.GetFileName(exe)} timed out after {(int)timeout!.Value.TotalMinutes} minute(s)"]);
            }

            // Parameterless WaitForExit drains remaining redirected-output events.
            process.WaitForExit();

            string[] lines;
            lock (tail)
                lines = tail.ToArray();

            return (process.ExitCode, lines);
        }
    }

    /// <summary>Guards child <c>git</c> invocations against a Windows environment-forwarding bug:
    /// Win32 / Rust process launchers (including Velopack's updater restart) strip environment
    /// variables whose value is empty, which leaves <c>GIT_CONFIG_COUNT=N</c> and
    /// <c>GIT_CONFIG_KEY_i</c> set without the matching <c>GIT_CONFIG_VALUE_i</c>. Git then aborts
    /// unconditionally with <c>error: missing config value GIT_CONFIG_VALUE_i</c>. When the
    /// <c>GIT_CONFIG_*</c> set is intact we leave it untouched; only when it is already malformed do
    /// we strip the broken entries so git can run.</summary>
    internal static void SanitizeBrokenGitConfigEnv(IDictionary<string, string?> env)
    {
        if (!env.TryGetValue("GIT_CONFIG_COUNT", out var rawCount) || string.IsNullOrWhiteSpace(rawCount))
            return;

        var malformed = !int.TryParse(rawCount, out var count) || count < 0;
        if (!malformed)
        {
            for (var i = 0; i < count; i++)
            {
                if (!env.TryGetValue($"GIT_CONFIG_KEY_{i}", out var key) || key is null
                    || !env.TryGetValue($"GIT_CONFIG_VALUE_{i}", out var val) || val is null)
                {
                    malformed = true;
                    break;
                }
            }
        }

        if (!malformed)
            return;

        var toRemove = env.Keys
            .Where(k => k.Equals("GIT_CONFIG_COUNT", StringComparison.OrdinalIgnoreCase)
                     || k.StartsWith("GIT_CONFIG_KEY_", StringComparison.OrdinalIgnoreCase)
                     || k.StartsWith("GIT_CONFIG_VALUE_", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        foreach (var k in toRemove)
            env.Remove(k);
    }
}
