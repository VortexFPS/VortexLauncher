using System.Diagnostics;
using System.Runtime.InteropServices;
using Launcher.Core;
using Xunit;

namespace Launcher.Tests;

/// <summary>Unit and integration tests for source-build hardening: Godot export hang/crash/.NET/PCK
/// protection, global.json SDK verification, git fetch/force-push/corrupt-checkout resilience,
/// per-checkout locking, disk space checks, atomic staging, package.sh exit handling, toolchain probes,
/// and architecture-aware template resolution.</summary>
public sealed class SourceHardeningTests : ScratchTest
{
    // ── Export detection & PCK validation ─────────────────────────────────────

    [Theory]
    [InlineData("ERROR: Export .NET Project: Failed to build project.", "Failed to build project.")]
    [InlineData("\x1b[1;31mERROR: Export .NET Project:\x1b[0m MSBuild exited with 1", "MSBuild exited with 1")]
    [InlineData("ERROR: some unrelated warning", null)]
    [InlineData("normal output", null)]
    public void Dotnet_export_error_is_detected_through_ansi(string line, string? expected) =>
        Assert.Equal(expected, SourceProvider.DetectDotnetExportError(line));

    [Theory]
    [InlineData("handle_crash: Program crashed with signal 11", true)]
    [InlineData("\x1b[31mProgram crashed with signal 6\x1b[0m", true)]
    [InlineData("everything is fine", false)]
    public void Crash_markers_are_detected_through_ansi(string line, bool expected) =>
        Assert.Equal(expected, SourceProvider.IsCrashMarkerLine(line));

    [Theory]
    [InlineData("[ DONE ] savepack", true)]
    [InlineData("\x1b[32m[ DONE ]\x1b[0m savepack", true)]
    [InlineData("savepack: packing files...", false)]
    public void Savepack_done_and_start_lines_are_distinguished(string line, bool isDone)
    {
        Assert.Equal(isDone, SourceProvider.IsSavepackDoneLine(line));
        Assert.Equal(!isDone, SourceProvider.IsSavepackStartLine(line));
    }

    [Fact]
    public async Task CleanStaleExportOutput_removes_stale_binary_tmps_data_dirs_and_pck()
    {
        var dist = Path.Combine(Tmp, "dist", "linux-client");
        Directory.CreateDirectory(dist);
        var bin = Path.Combine(dist, "VortexArena.x86_64");
        var pck = Path.Combine(dist, "VortexArena.pck");
        var tmp = Path.Combine(dist, "VortexArena.x86_64.tmp");
        var dataDir = Path.Combine(dist, "data_VortexArena_linuxbsd_x86_64");
        Directory.CreateDirectory(dataDir);
        File.WriteAllText(bin, "stale");
        File.WriteAllText(pck, "stale pck");
        File.WriteAllText(tmp, "partial");
        File.WriteAllText(Path.Combine(dataDir, "System.dll"), "stale dll");
        // Unrelated file (e.g. README) outside data_* stays untouched
        var readme = Path.Combine(dist, "keep.txt");
        File.WriteAllText(readme, "keep");

        await SourceProvider.CleanStaleExportOutputAsync(dist, bin, CancellationToken.None);

        Assert.False(File.Exists(bin));
        Assert.False(File.Exists(pck));
        Assert.False(File.Exists(tmp));
        Assert.False(Directory.Exists(dataDir));
        Assert.True(File.Exists(readme));
    }

    [Fact]
    public void VerifyExportArtifact_enforces_gdpc_trailer_and_no_leftover_tmps()
    {
        var dist = Path.Combine(Tmp, "dist", "linux-client");
        Directory.CreateDirectory(dist);
        var bin = Path.Combine(dist, "VortexArena.x86_64");

        // Truncated binary with no GDPC trailer and no sibling .pck -> rejected
        File.WriteAllBytes(bin, new byte[64]);
        var truncated = Assert.Throws<SourceBuildException>(
            () => SourceProvider.VerifyExportArtifact(dist, bin, "linux-client"));
        Assert.Equal(SourceFailure.ExportFailed, truncated.Code);
        Assert.Contains("GDPC", truncated.Message);

        // Valid embedded PCK trailer ("GDPC" in final 4 bytes) -> accepted
        var validBytes = new byte[64];
        validBytes[^4] = (byte)'G';
        validBytes[^3] = (byte)'D';
        validBytes[^2] = (byte)'P';
        validBytes[^1] = (byte)'C';
        File.WriteAllBytes(bin, validBytes);
        SourceProvider.VerifyExportArtifact(dist, bin, "linux-client");

        // Leftover *.tmp beside a valid binary -> rejected
        var tmpFile = Path.Combine(dist, "VortexArena.tmp");
        File.WriteAllText(tmpFile, "leftover");
        var withTmp = Assert.Throws<SourceBuildException>(
            () => SourceProvider.VerifyExportArtifact(dist, bin, "linux-client"));
        Assert.Equal(SourceFailure.ExportFailed, withTmp.Code);
        Assert.Contains(".tmp", withTmp.Message);
        File.Delete(tmpFile);

        // Sibling .pck satisfies non-embedded exports even without GDPC trailer in exe
        File.WriteAllBytes(bin, new byte[64]);
        File.WriteAllBytes(Path.ChangeExtension(bin, ".pck"), "GDPC"u8.ToArray());
        SourceProvider.VerifyExportArtifact(dist, bin, "linux-client");

        // macOS .app bundle directory passes without GDPC trailer check on the dir itself
        var appDir = Path.Combine(Tmp, "dist", "macos-client", "VortexArena.app");
        Directory.CreateDirectory(appDir);
        SourceProvider.VerifyExportArtifact(Path.GetDirectoryName(appDir)!, appDir, "macos-client");
    }

    [Fact]
    public async Task Export_process_that_hangs_after_savepack_is_quiesced_and_terminated()
    {
        if (OperatingSystem.IsWindows())
            return;

        var dist = Path.Combine(Tmp, "dist", "linux-client");
        Directory.CreateDirectory(dist);
        var exportPath = Path.Combine(dist, "VortexArena.x86_64");

        // Fake Godot: prints ANSI-colored [ DONE ] savepack, writes a valid GDPC binary, then hangs.
        var script = Path.Combine(Tmp, "fake-godot-hang.sh");
        File.WriteAllText(script, $$"""
            #!/bin/sh
            printf 'savepack: starting\n'
            printf '0123456789abGDPC' > "{{exportPath}}"
            printf '\033[32m[ DONE ]\033[0m savepack\n'
            sleep 60
            """);

        var sw = Stopwatch.StartNew();
        await SourceProvider.RunExportProcessAsync(
            "/bin/sh", [script], Tmp, "linux-client", exportPath, dist,
            environment: null, log: null, CancellationToken.None,
            overallTimeout: TimeSpan.FromSeconds(30),
            settleTimeout: TimeSpan.FromSeconds(10),
            quiesceDuration: TimeSpan.FromMilliseconds(300));
        sw.Stop();

        Assert.True(File.Exists(exportPath));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10),
            $"Expected fast quiesce+kill instead of waiting for sleep 60 (took {sw.Elapsed})");
    }

    [Fact]
    public async Task Export_process_with_dotnet_error_fails_even_if_binary_was_written()
    {
        if (OperatingSystem.IsWindows())
            return;

        var dist = Path.Combine(Tmp, "dist", "linux-client");
        Directory.CreateDirectory(dist);
        var exportPath = Path.Combine(dist, "VortexArena.x86_64");

        var script = Path.Combine(Tmp, "fake-godot-dotnet-err.sh");
        File.WriteAllText(script, $$"""
            #!/bin/sh
            printf '0123456789abGDPC' > "{{exportPath}}"
            printf '\033[31mERROR: Export .NET Project: Failed to build project.\033[0m\n'
            printf '[ DONE ] savepack\n'
            exit 0
            """);

        var ex = await Assert.ThrowsAsync<SourceBuildException>(() => SourceProvider.RunExportProcessAsync(
            "/bin/sh", [script], Tmp, "linux-client", exportPath, dist,
            environment: null, log: null, CancellationToken.None,
            overallTimeout: TimeSpan.FromSeconds(10),
            settleTimeout: TimeSpan.FromSeconds(5),
            quiesceDuration: TimeSpan.FromMilliseconds(200)));

        Assert.Equal(SourceFailure.ExportFailed, ex.Code);
        Assert.Contains("Failed to build project", ex.Message);
    }

    [Fact]
    public async Task Export_process_with_crash_marker_fails_with_export_failed()
    {
        if (OperatingSystem.IsWindows())
            return;

        var dist = Path.Combine(Tmp, "dist", "linux-client");
        Directory.CreateDirectory(dist);
        var exportPath = Path.Combine(dist, "VortexArena.x86_64");

        var script = Path.Combine(Tmp, "fake-godot-crash.sh");
        File.WriteAllText(script, $$"""
            #!/bin/sh
            printf '0123456789abGDPC' > "{{exportPath}}"
            printf 'handle_crash: Program crashed with signal 11\n'
            exit 0
            """);

        var ex = await Assert.ThrowsAsync<SourceBuildException>(() => SourceProvider.RunExportProcessAsync(
            "/bin/sh", [script], Tmp, "linux-client", exportPath, dist,
            environment: null, log: null, CancellationToken.None,
            overallTimeout: TimeSpan.FromSeconds(10),
            settleTimeout: TimeSpan.FromSeconds(5),
            quiesceDuration: TimeSpan.FromMilliseconds(200)));

        Assert.Equal(SourceFailure.ExportFailed, ex.Code);
        Assert.Contains("crashed", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ── package.sh exit-code handling ─────────────────────────────────────────

    [Fact]
    public async Task Package_command_tolerates_exit_1_only_with_done_marker()
    {
        if (OperatingSystem.IsWindows())
            return;

        Directory.CreateDirectory(Tmp);

        // Exit 0 -> succeeds
        await SourceProvider.RunPackageCommandAsync("/bin/sh", ["-c", "echo ok; exit 0"], Tmp, null, default);

        // Exit 1 WITH Done marker -> succeeds (pre-fix game ref quirk)
        await SourceProvider.RunPackageCommandAsync("/bin/sh",
            ["-c", "echo 'Done. Distributions in dist/'; exit 1"], Tmp, null, default);

        // Exit 1 WITHOUT Done marker -> fails with PackageFailed
        var ex1 = await Assert.ThrowsAsync<SourceBuildException>(() =>
            SourceProvider.RunPackageCommandAsync("/bin/sh",
                ["-c", "echo 'codesign failed'; exit 1"], Tmp, null, default));
        Assert.Equal(SourceFailure.PackageFailed, ex1.Code);

        // Exit 2 EVEN WITH Done marker -> fails with PackageFailed
        var ex2 = await Assert.ThrowsAsync<SourceBuildException>(() =>
            SourceProvider.RunPackageCommandAsync("/bin/sh",
                ["-c", "echo 'Done. Distributions in dist/'; exit 2"], Tmp, null, default));
        Assert.Equal(SourceFailure.PackageFailed, ex2.Code);
    }

    // ── global.json .NET SDK verification & env hygiene ───────────────────────

    [Fact]
    public void VerifyDotnetForCheckout_rejects_unsatisfied_global_json_sdk()
    {
        var dotnet = BuildTools.FindOnPath("dotnet");
        if (dotnet is null)
            return;

        // Directory with no global.json succeeds
        Directory.CreateDirectory(Tmp);
        var ver = BuildTools.VerifyDotnetForCheckout(dotnet, Tmp);
        Assert.False(string.IsNullOrWhiteSpace(ver));

        // Directory whose global.json pins an unavailable future SDK fails fast with DotnetMissing
        var badCheckout = Path.Combine(Tmp, "needs-dotnet-99");
        Directory.CreateDirectory(badCheckout);
        File.WriteAllText(Path.Combine(badCheckout, "global.json"),
            """{"sdk":{"version":"99.0.100","rollForward":"disable"}}""");

        var ex = Assert.Throws<SourceBuildException>(
            () => BuildTools.VerifyDotnetForCheckout(dotnet, badCheckout));
        Assert.Equal(SourceFailure.DotnetMissing, ex.Code);
        Assert.Contains("99.0.100", ex.Message);
    }

    [Fact]
    public void DotnetBuildEnvironment_sets_node_reuse_and_roll_forward()
    {
        var env = BuildTools.DotnetBuildEnvironment();
        Assert.Equal("1", env["MSBUILDDISABLENODEREUSE"]);
        // When DOTNET_ROLL_FORWARD is already set in the host environment (e.g. test runner),
        // DotnetBuildEnvironment leaves it alone; when unset, it sets LatestMajor.
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_ROLL_FORWARD")))
            Assert.Equal("LatestMajor", env["DOTNET_ROLL_FORWARD"]);
        else
            Assert.False(env.ContainsKey("DOTNET_ROLL_FORWARD"));
    }

    // ── Toolchain probes & pipe deadlock fix ──────────────────────────────────

    [Theory]
    [InlineData("Python 3.9.0", true)]
    [InlineData("Python 3.12.4", true)]
    [InlineData("Python 4.0.0", true)]
    [InlineData("Python 3.8.19", false)]
    [InlineData("Python 2.7.18", false)]
    [InlineData("", false)]
    public void Python_version_check_requires_3_9_or_newer(string banner, bool supported) =>
        Assert.Equal(supported, BuildTools.IsSupportedPythonVersion(banner));

    [Fact]
    public void BuildTools_CaptureResult_handles_large_concurrent_stdout_and_stderr_and_timeouts()
    {
        if (OperatingSystem.IsWindows())
            return;

        // Write > 128 KB to both stdout and stderr simultaneously — would deadlock sequential ReadToEnd.
        var (code, stdout, stderr) = BuildTools.CaptureResult("/bin/sh",
            ["-c", "i=0; while [ $i -lt 2000 ]; do echo OUT_LINE_PADDING_0123456789_0123456789_0123456789; echo ERR_LINE_PADDING_0123456789_0123456789_0123456789 >&2; i=$((i+1)); done"],
            timeoutMs: 10_000);

        Assert.Equal(0, code);
        Assert.Contains("OUT_LINE_PADDING", stdout);
        Assert.Contains("ERR_LINE_PADDING", stderr);

        // Hung command is killed promptly on timeout
        var sw = Stopwatch.StartNew();
        var (timeoutCode, _, timeoutErr) = BuildTools.CaptureResult("/bin/sh", ["-c", "sleep 30"], timeoutMs: 300);
        sw.Stop();
        Assert.Equal(-1, timeoutCode);
        Assert.Equal("timed out", timeoutErr);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void GodotEditor_checks_GodotSharp_for_repo_local_installs()
    {
        var binDir = Path.Combine(Tmp, ".godot-bin");
        Directory.CreateDirectory(binDir);
        var exe = Path.Combine(binDir, "godot");
        File.WriteAllText(exe, "");

        Assert.False(GodotEditor.HasRepoLocalGodotSharp(exe));
        Directory.CreateDirectory(Path.Combine(binDir, "GodotSharp"));
        Assert.True(GodotEditor.HasRepoLocalGodotSharp(exe));

        // macOS bundle layout: Contents/MacOS/Godot -> Contents/Resources/GodotSharp
        var macExe = Path.Combine(Tmp, "Godot.app", "Contents", "MacOS", "Godot");
        Directory.CreateDirectory(Path.GetDirectoryName(macExe)!);
        File.WriteAllText(macExe, "");
        Assert.False(GodotEditor.HasRepoLocalGodotSharp(macExe));
        Directory.CreateDirectory(Path.Combine(Tmp, "Godot.app", "Contents", "Resources", "GodotSharp"));
        Assert.True(GodotEditor.HasRepoLocalGodotSharp(macExe));
    }

    // ── Architecture-aware PlatformKey & template matching ────────────────────

    [Fact]
    public void LinuxDedicatedArm64_is_registered_in_PlatformKey()
    {
        Assert.Contains(PlatformKey.LinuxDedicatedArm64, PlatformKey.Dedicated);
        Assert.True(PlatformKey.ZipSuffixMap.TryGetValue(PlatformKey.LinuxDedicatedArm64, out var entry));
        Assert.Equal("linux-dedicated-arm64", entry.Root);
        Assert.Equal("vortexarena-dedicated.arm64",
            PlatformKey.ExecutableRelativePath(PlatformKey.LinuxDedicatedArm64, "VortexArena"));
        Assert.True(PlatformKey.TryParseZipName(
            "VortexArena-0.3.0-linux-dedicated-arm64.zip", "0.3.0",
            out var key, out var root, out var isCore));
        Assert.Equal(PlatformKey.LinuxDedicatedArm64, key);
        Assert.Equal("linux-dedicated-arm64", root);
        Assert.False(isCore);
    }

    [Theory]
    [InlineData("linux", false, false, Architecture.X64, true)]
    [InlineData("linux", false, false, Architecture.Arm64, false)]
    [InlineData("linux-arm64", false, false, Architecture.Arm64, true)]
    [InlineData("linux-arm64", false, false, Architecture.X64, false)]
    [InlineData("macos", false, true, Architecture.Arm64, true)]
    [InlineData("macos", false, true, Architecture.X64, true)]
    [InlineData("windows", true, false, Architecture.X64, true)]
    [InlineData("windows", false, false, Architecture.X64, false)]
    public void Template_platform_compatibility_respects_os_and_arch(
        string templatePlatform, bool isWin, bool isMac, Architecture arch, bool expected) =>
        Assert.Equal(expected, SourceProvider.IsTemplatePlatformCompatible(templatePlatform, isWin, isMac, arch));

    // ── Git fetch/clone resilience against real local git repos ───────────────

    [Fact]
    public async Task Git_fetch_recovers_corrupt_checkout_syncs_origin_handles_force_push_and_cleans_override()
    {
        var git = BuildTools.FindOnPath("git");
        if (git is null)
            return;

        Directory.CreateDirectory(Tmp);

        // Create a local bare repo with an initial commit on main
        var bare1 = Path.Combine(Tmp, "bare1.git");
        var seed = Path.Combine(Tmp, "seed");
        RunGit(git, Tmp, "init", "--bare", bare1);
        RunGit(git, Tmp, "init", seed);
        RunGit(git, seed, "config", "user.email", "test@example.invalid");
        RunGit(git, seed, "config", "user.name", "Test");
        RunGit(git, seed, "checkout", "-b", "main");
        File.WriteAllText(Path.Combine(seed, "a.txt"), "v1");
        RunGit(git, seed, "add", ".");
        RunGit(git, seed, "commit", "-m", "v1");
        RunGit(git, seed, "remote", "add", "origin", bare1);
        RunGit(git, seed, "push", "-u", "origin", "main");

        var provider = new SourceProvider(Paths, new BuildStore(Paths));
        var checkout = provider.CheckoutFor("arena");

        // 1. Corrupt/incomplete checkout (empty .git, unreadable HEAD) -> self-recovers and clones fresh
        Directory.CreateDirectory(Path.Combine(checkout, ".git"));
        var spec = new SourceSpec { Name = "arena", Repo = bare1, Ref = "main" };
        var sha1 = await provider.FetchAsync(git, spec, checkout, null, default, retryBackoffs: [TimeSpan.Zero]);
        Assert.Equal(40, sha1.Length);
        Assert.Equal("v1", File.ReadAllText(Path.Combine(checkout, "a.txt")));

        // Plant override.cfg and preserved dirs (.godot-bin, data/maps)
        File.WriteAllText(Path.Combine(checkout, "override.cfg"), "stale=1");
        Directory.CreateDirectory(Path.Combine(checkout, ".godot-bin"));
        File.WriteAllText(Path.Combine(checkout, ".godot-bin", "marker"), "keep");
        Directory.CreateDirectory(Path.Combine(checkout, "data", "maps"));
        File.WriteAllText(Path.Combine(checkout, "data", "maps", "m.pk3"), "keep");

        // 2. Force-push a rewritten history onto bare1/main (diverged branch!)
        File.WriteAllText(Path.Combine(seed, "a.txt"), "v2-force-pushed");
        RunGit(git, seed, "add", ".");
        RunGit(git, seed, "commit", "--amend", "-m", "v2-amended");
        RunGit(git, seed, "push", "--force", "origin", "main");

        var sha2 = await provider.FetchAsync(git, spec, checkout, null, default, retryBackoffs: [TimeSpan.Zero]);
        Assert.NotEqual(sha1, sha2);
        Assert.Equal("v2-force-pushed", File.ReadAllText(Path.Combine(checkout, "a.txt")));
        Assert.False(File.Exists(Path.Combine(checkout, "override.cfg")));
        Assert.True(File.Exists(Path.Combine(checkout, ".godot-bin", "marker")));
        Assert.True(File.Exists(Path.Combine(checkout, "data", "maps", "m.pk3")));

        // 3. Repoint spec.Repo to a second bare repo with different commit -> origin URL is synced!
        var bare2 = Path.Combine(Tmp, "bare2.git");
        RunGit(git, Tmp, "clone", "--bare", bare1, bare2);
        File.WriteAllText(Path.Combine(seed, "a.txt"), "v3-fork");
        RunGit(git, seed, "add", ".");
        RunGit(git, seed, "commit", "-m", "v3-fork");
        RunGit(git, seed, "remote", "set-url", "origin", bare2);
        RunGit(git, seed, "push", "origin", "main");

        var specFork = spec with { Repo = bare2 };
        var sha3 = await provider.FetchAsync(git, specFork, checkout, null, default, retryBackoffs: [TimeSpan.Zero]);
        Assert.NotEqual(sha2, sha3);
        Assert.Equal("v3-fork", File.ReadAllText(Path.Combine(checkout, "a.txt")));
        var (_, originUrl, _) = BuildTools.CaptureResult(git, ["-C", checkout, "remote", "get-url", "origin"]);
        Assert.Equal(bare2, originUrl.Trim());
    }

    private static void RunGit(string git, string workDir, params string[] args)
    {
        var (code, stdout, stderr) = BuildTools.CaptureResult(git, args, workingDir: workDir);
        Assert.True(code == 0, $"git {string.Join(' ', args)} failed ({code}): {stdout} {stderr}");
    }

    // ── Checkout lock, disk space, atomic staging & read-only DeleteCheckout ──

    [Fact]
    public async Task Concurrent_build_for_same_source_is_refused_by_checkout_lock()
    {
        var provider = new SourceProvider(Paths, new BuildStore(Paths));
        var lockPath = provider.CheckoutLockPath("arena");
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);

        using var held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var spec = new SourceSpec { Name = "arena", Repo = "https://example.invalid/arena.git" };
        var result = await provider.BuildAsync(spec, fetchMaps: false, log: null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("already running", result.Error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BuildAsync_and_StageAsync_refuse_when_disk_space_is_insufficient()
    {
        var builds = new BuildStore(Paths);
        var lowDisk = new SourceProvider(Paths, builds, freeSpace: _ => 50_000_000L);
        var spec = new SourceSpec { Name = "arena", Repo = "https://example.invalid/arena.git" };

        var result = await lowDisk.BuildAsync(spec, fetchMaps: false, log: null, CancellationToken.None);
        Assert.False(result.Ok);
        Assert.Contains("disk space", result.Error!, StringComparison.OrdinalIgnoreCase);

        // StageAsync also enforces disk space before copying
        var checkout = lowDisk.CheckoutFor("arena");
        var dist = GameCheckout.DistDir(checkout, "linux-client");
        Directory.CreateDirectory(dist);
        File.WriteAllText(Path.Combine(dist, "VortexArena.x86_64"), "bin");

        var ex = await Assert.ThrowsAsync<SourceBuildException>(() =>
            lowDisk.StageAsync(checkout, "linux-client", "source:linux-client:main@1234567",
                "1234567890abcdef", PlatformKey.Linux, CancellationToken.None));
        Assert.Contains("disk space", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StageAsync_atomically_replaces_existing_build_and_cleans_staging_on_cancel()
    {
        var builds = new BuildStore(Paths);
        var provider = new SourceProvider(Paths, builds, freeSpace: _ => 10_000_000_000L);
        var checkout = provider.CheckoutFor("arena");
        var dist = GameCheckout.DistDir(checkout, "linux-client");
        Directory.CreateDirectory(dist);
        File.WriteAllText(Path.Combine(dist, "VortexArena.x86_64"), "v1");

        const string buildId = "source:linux-client:main@abcdef1";
        var dest1 = await provider.StageAsync(checkout, "linux-client", buildId,
            "abcdef1234567890", PlatformKey.Linux, CancellationToken.None);
        Assert.Equal("v1", File.ReadAllText(Path.Combine(dest1, "linux-client", "VortexArena.x86_64")));
        Assert.NotNull(builds.Get(buildId));

        // Second stage replaces cleanly via atomic .old swap
        File.WriteAllText(Path.Combine(dist, "VortexArena.x86_64"), "v2");
        var dest2 = await provider.StageAsync(checkout, "linux-client", buildId,
            "abcdef1234567890", PlatformKey.Linux, CancellationToken.None);
        Assert.Equal("v2", File.ReadAllText(Path.Combine(dest2, "linux-client", "VortexArena.x86_64")));
        Assert.Empty(Directory.GetDirectories(Paths.VersionsDir, "*.old-*"));

        // Cancelled StageAsync cleans up its staging directory
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            provider.StageAsync(checkout, "linux-client", buildId,
                "abcdef1234567890", PlatformKey.Linux, cts.Token));
        Assert.Empty(Directory.GetDirectories(Paths.StagingDir, "source-stage-*"));
    }

    [Fact]
    public void DeleteCheckout_clears_readonly_attributes_on_files_and_directories()
    {
        var provider = new SourceProvider(Paths, new BuildStore(Paths));
        var checkout = provider.CheckoutFor("arena");
        var sub = Path.Combine(checkout, ".git", "objects", "ab");
        Directory.CreateDirectory(sub);
        var file = Path.Combine(sub, "123456");
        File.WriteAllText(file, "obj");
        File.SetAttributes(file, FileAttributes.ReadOnly);

        provider.DeleteCheckout("arena");
        Assert.False(Directory.Exists(checkout));
    }

    // ── Vx WarmAsync / InspectAsync cancellation & friendly Preflight ─────────

    [Fact]
    public async Task Vx_WarmAsync_forwards_stdout_on_failure_and_honours_cancellation()
    {
        if (OperatingSystem.IsWindows())
            return;

        Directory.CreateDirectory(Tmp);
        var shim = Path.Combine(Tmp, "vx");
        File.WriteAllText(shim, "#!/bin/sh\necho 'restore failed: offline'\nexit 1\n");

        var lines = new List<string>();
        var vx = Vx.Find(Tmp)!;
        var ok = await vx.WarmAsync(TimeSpan.FromSeconds(10), new SyncProgress<string>(lines.Add), CancellationToken.None);

        Assert.False(ok);
        Assert.Contains(lines, l => l.Contains("restore failed: offline", StringComparison.Ordinal));

        // Cancellation kills a slow shim promptly
        File.WriteAllText(shim, "#!/bin/sh\nsleep 30\n");
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => vx.WarmAsync(TimeSpan.FromSeconds(30), null, cts.Token));
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Inspect_notes_auto_clone_for_uncloned_source_and_honours_cancellation()
    {
        var provider = new SourceProvider(Paths, new BuildStore(Paths));
        var spec = new SourceSpec { Name = "fresh", Repo = "https://example.invalid/arena.git" };

        var report = await provider.InspectAsync(spec, vxDoctorTimeout: TimeSpan.Zero, ct: CancellationToken.None);
        Assert.False(report.CheckedOut);
        Assert.False(report.Ready);
        Assert.NotEmpty(report.Notes);
        Assert.Contains(report.Notes, n => n.Contains("clone", StringComparison.OrdinalIgnoreCase));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.InspectAsync(spec, vxDoctorTimeout: TimeSpan.Zero, ct: cts.Token));
    }

    [Fact]
    public async Task Inspect_flags_global_json_dotnet_mismatch_on_checked_out_repo()
    {
        var git = BuildTools.FindOnPath("git");
        var dotnet = BuildTools.FindOnPath("dotnet");
        if (git is null || dotnet is null)
            return;

        var provider = new SourceProvider(Paths, new BuildStore(Paths));
        var checkout = provider.CheckoutFor("sdkcheck");
        Directory.CreateDirectory(checkout);
        RunGit(git, checkout, "init");
        RunGit(git, checkout, "config", "user.email", "test@example.invalid");
        RunGit(git, checkout, "config", "user.name", "Test");
        File.WriteAllText(Path.Combine(checkout, "global.json"),
            """{"sdk":{"version":"99.0.100","rollForward":"disable"}}""");
        RunGit(git, checkout, "add", ".");
        RunGit(git, checkout, "commit", "-m", "init");

        var spec = new SourceSpec { Name = "sdkcheck", Repo = "https://example.invalid/arena.git" };
        var report = await provider.InspectAsync(spec, vxDoctorTimeout: TimeSpan.Zero, ct: CancellationToken.None);

        Assert.True(report.CheckedOut);
        Assert.False(report.Ready);
        Assert.Contains(report.Tools, t => t.Name == "dotnet" && !t.Ok);
        Assert.Contains(report.Problems, p => p.Contains("99.0.100", StringComparison.Ordinal));
    }

    [Fact]
    public void SanitizeBrokenGitConfigEnv_strips_malformed_git_config_but_keeps_intact_entries()
    {
        // Intact GIT_CONFIG_COUNT with all keys and values present -> left untouched
        var intact = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["GIT_CONFIG_COUNT"] = "2",
            ["GIT_CONFIG_KEY_0"] = "credential.helper",
            ["GIT_CONFIG_VALUE_0"] = "",
            ["GIT_CONFIG_KEY_1"] = "http.sslVerify",
            ["GIT_CONFIG_VALUE_1"] = "true",
            ["PATH"] = "/usr/bin",
        };
        SourceProvider.SanitizeBrokenGitConfigEnv(intact);
        Assert.Equal("2", intact["GIT_CONFIG_COUNT"]);
        Assert.Equal("true", intact["GIT_CONFIG_VALUE_1"]);

        // Corrupted by Windows/Velopack dropping empty GIT_CONFIG_VALUE_0 -> stripped cleanly
        var broken = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["GIT_CONFIG_COUNT"] = "2",
            ["GIT_CONFIG_KEY_0"] = "credential.helper",
            ["GIT_CONFIG_KEY_1"] = "http.sslVerify",
            ["GIT_CONFIG_VALUE_1"] = "true",
            ["PATH"] = "/usr/bin",
        };
        SourceProvider.SanitizeBrokenGitConfigEnv(broken);
        Assert.False(broken.ContainsKey("GIT_CONFIG_COUNT"));
        Assert.False(broken.ContainsKey("GIT_CONFIG_KEY_0"));
        Assert.False(broken.ContainsKey("GIT_CONFIG_VALUE_1"));
        Assert.Equal("/usr/bin", broken["PATH"]);
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }
}
