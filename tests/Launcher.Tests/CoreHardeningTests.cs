using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Launcher.Core;
using Launcher.Core.Signing;
using Xunit;

namespace Launcher.Tests;

/// <summary>Hardening tests for InstallService, DownloadService, ManagedArchiveExtractor,
/// InstallRelocation, BuildStore adoption, UpdateAvailability/UpdateScheduler, GitHubApiFeed
/// mid-publish assets, and CLI channel validation.</summary>
public sealed class CoreHardeningTests : ScratchTest
{
    // ── InstallService: LoadCurrent binary check, atomic replace, GC protect ──

    [Fact]
    public void LoadCurrent_rejects_populated_dir_with_missing_executable_and_HasExecutable_checks_candidates()
    {
        var installs = new InstallService(Paths, new FailingDownloader());
        var gameDir = Path.Combine(Paths.VersionsDir, "0.5.0", "linux-client");
        Directory.CreateDirectory(gameDir);
        Directory.CreateDirectory(Paths.GameDir);

        // Populated with non-binary files only -> LoadCurrent refuses corrupt install
        File.WriteAllText(Path.Combine(gameDir, "readme.txt"), "not a binary");
        File.WriteAllText(Paths.CurrentJsonPath,
            """{"version":"0.5.0","layout":"complete","platformKey":"linux-x86_64","root":"linux-client"}""");

        Assert.Null(installs.LoadCurrent());

        // Adding the expected executable makes LoadCurrent and HasExecutable succeed
        File.WriteAllText(Path.Combine(gameDir, "VortexArena.x86_64"), "elf");
        var state = installs.LoadCurrent();
        Assert.NotNull(state);
        Assert.True(installs.HasExecutable(state!));
    }

    [Fact]
    public async Task IoRetry_ReplaceDirectoryAsync_restores_previous_dir_if_swap_fails()
    {
        var existing = Path.Combine(Tmp, "live");
        Directory.CreateDirectory(existing);
        File.WriteAllText(Path.Combine(existing, "keep.txt"), "original");

        // Missing sourceDir forces the replacement Directory.Move to fail after backup rename
        var missingSource = Path.Combine(Tmp, "does-not-exist");

        await Assert.ThrowsAsync<DirectoryNotFoundException>(
            () => IoRetry.ReplaceDirectoryAsync(missingSource, existing, CancellationToken.None));

        Assert.True(Directory.Exists(existing));
        Assert.Equal("original", File.ReadAllText(Path.Combine(existing, "keep.txt")));
        Assert.Empty(Directory.GetDirectories(Tmp, "live.old-*"));
    }

    [Fact]
    public void Apply_protects_staged_Id_during_Gc()
    {
        var builds = new BuildStore(Paths);
        var installs = new InstallService(Paths, new FailingDownloader(), builds);

        // Seed 3 older builds so Gc(keep=2) must evict the oldest ones
        for (var i = 1; i <= 3; i++)
        {
            var v = $"0.{i}.0";
            var dir = Path.Combine(Paths.VersionsDir, v, "linux-client");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "VortexArena.x86_64"), v);
            builds.Register(new BuildRecord
            {
                Id = v,
                DirName = v,
                Version = v,
                PlatformKey = PlatformKey.Linux,
                Layout = InstalledState.LayoutComplete,
                Root = "linux-client",
                InstalledAt = DateTimeOffset.UtcNow.AddMinutes(i),
            });
        }

        // Apply build 0.1.0 (the oldest!) -> Gc must protect it and keep it on disk
        var staged = new InstalledState("0.1.0", InstalledState.LayoutComplete,
            PlatformKey.Linux, "linux-client", null, BuildId: "0.1.0", DirName: "0.1.0");
        installs.Apply(staged);

        Assert.NotNull(builds.Get("0.1.0"));
        Assert.True(Directory.Exists(Path.Combine(Paths.VersionsDir, "0.1.0")));
    }

    // ── DownloadService: short sha guard & Content-Range validation ───────────

    [Fact]
    public async Task DownloadService_handles_short_expected_sha256_without_throwing_out_of_range()
    {
        Directory.CreateDirectory(Tmp);
        var payload = "hello world"u8.ToArray();
        var http = new FakeHttp((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(payload),
        });
        var dl = new DownloadService(http.Client(), new DownloadOptions
        {
            Delay = (_, _) => Task.CompletedTask,
        });

        var dest = Path.Combine(Tmp, "short.zip");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            dl.DownloadAsync("https://dl/short.zip", dest, payload.Length, "abc", null, CancellationToken.None));

        Assert.Contains("checksum mismatch", ex.Message);
        Assert.Contains("abc", ex.Message);
    }

    [Fact]
    public async Task DownloadService_validates_Content_Range_offset_on_206_responses()
    {
        Directory.CreateDirectory(Tmp);
        var payload = RandomNumberGenerator.GetBytes(20_000);
        var sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var dest = Path.Combine(Tmp, "range.zip");
        await File.WriteAllBytesAsync(dest, payload.AsSpan(0, 5_000).ToArray());

        // First attempt: broken proxy answers 206 with Content-Range starting at 999 instead of 5000.
        // Second attempt: server answers 206 with correct Content-Range starting at 5000.
        var http = new FakeHttp((req, n) =>
        {
            var from = (long)(req.Headers.Range?.Ranges.First().From ?? 0);
            if (n == 1)
            {
                var bad = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(payload[999..]),
                };
                bad.Content.Headers.ContentRange = new ContentRangeHeaderValue(999, payload.Length - 1, payload.Length);
                return bad;
            }

            var good = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(payload[(int)from..]),
            };
            good.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, payload.Length - 1, payload.Length);
            return good;
        });

        var dl = new DownloadService(http.Client(), new DownloadOptions
        {
            Delay = (_, _) => Task.CompletedTask,
        });

        await dl.DownloadAsync("https://dl/range.zip", dest, payload.Length, sha, null, CancellationToken.None);

        Assert.Equal(2, http.Requests.Count);
        Assert.Equal(payload, await File.ReadAllBytesAsync(dest));
    }

    // ── ManagedArchiveExtractor: zip-slip protection & cancellation ───────────

    [Fact]
    public async Task ManagedArchiveExtractor_rejects_zip_slip_and_honours_cancellation()
    {
        Directory.CreateDirectory(Tmp);
        var evilZip = Path.Combine(Tmp, "evil.zip");
        using (var zip = ZipFile.Open(evilZip, ZipArchiveMode.Create))
        {
            using var w = new StreamWriter(zip.CreateEntry("../escaped.txt").Open());
            w.Write("pwned");
        }

        var extractor = new ManagedArchiveExtractor();
        var dest = Path.Combine(Tmp, "extract-out");
        await Assert.ThrowsAsync<IOException>(() => extractor.ExtractAsync(evilZip, dest, CancellationToken.None));
        Assert.False(File.Exists(Path.Combine(Tmp, "escaped.txt")));

        // Cancellation before extraction starts
        var goodZip = Path.Combine(Tmp, "good.zip");
        using (var zip = ZipFile.Open(goodZip, ZipArchiveMode.Create))
        {
            using var w = new StreamWriter(zip.CreateEntry("dir/file.txt").Open());
            w.Write("ok");
        }
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => extractor.ExtractAsync(goodZip, Path.Combine(Tmp, "cancel-out"), cts.Token));
    }

    // ── InstallRelocation: SourceDir, InstallLock, disk space & symlinks ──────

    [Fact]
    public void InstallRelocation_moves_SourceDir_checks_lock_and_disk_space()
    {
        var from = new LauncherPaths(Path.Combine(Tmp, "from"));
        var to = new LauncherPaths(Path.Combine(Tmp, "to"));

        Directory.CreateDirectory(Path.Combine(from.GameDir, "versions", "0.1.0"));
        File.WriteAllText(Path.Combine(from.GameDir, "versions", "0.1.0", "bin"), "game");
        Directory.CreateDirectory(Path.Combine(from.SourceDir, "checkouts", "arena"));
        File.WriteAllText(Path.Combine(from.SourceDir, "sources.json"), "{}");

        // Refuses while InstallLock is held
        using (InstallLock.Acquire(from))
        {
            Assert.Throws<InstallInProgressException>(() => InstallRelocation.Move(from, to));
        }

        // Refuses when free space probe reports insufficient space
        Assert.Throws<InsufficientDiskSpaceException>(
            () => InstallRelocation.Move(from, to, null, CancellationToken.None, freeSpace: _ => 100L));

        // Succeeds when unlocked and enough space, moving SourceDir as well
        var warnings = InstallRelocation.Move(from, to, null, CancellationToken.None, freeSpace: _ => 10_000_000_000L);
        Assert.Empty(warnings);
        Assert.True(File.Exists(Path.Combine(to.GameDir, "versions", "0.1.0", "bin")));
        Assert.True(File.Exists(Path.Combine(to.SourceDir, "sources.json")));
        Assert.False(Directory.Exists(from.SourceDir));
    }

    [Fact]
    public void InstallRelocation_preserves_symlinks_when_moving_bundles()
    {
        if (OperatingSystem.IsWindows())
            return;

        var from = new LauncherPaths(Path.Combine(Tmp, "sym-from"));
        var to = new LauncherPaths(Path.Combine(Tmp, "sym-to"));
        var fwDir = Path.Combine(from.GameDir, "versions", "0.1.0", "macos-client", "VortexArena.app", "Contents", "Frameworks");
        Directory.CreateDirectory(fwDir);
        File.WriteAllText(Path.Combine(fwDir, "libtest.1.dylib"), "dylib");
        File.CreateSymbolicLink(Path.Combine(fwDir, "libtest.dylib"), "libtest.1.dylib");

        var warnings = InstallRelocation.Move(from, to, null, CancellationToken.None, freeSpace: _ => 10_000_000_000L);
        Assert.Empty(warnings);

        var movedLink = new FileInfo(Path.Combine(to.GameDir, "versions", "0.1.0", "macos-client",
            "VortexArena.app", "Contents", "Frameworks", "libtest.dylib"));
        Assert.Equal("libtest.1.dylib", movedLink.LinkTarget);
    }

    // ── BuildStore: orphaned dir platform inference & ignoring .old-* ─────────

    [Fact]
    public void BuildStore_infers_platform_from_root_and_ignores_old_backup_dirs()
    {
        Directory.CreateDirectory(Path.Combine(Paths.VersionsDir, "0.9.0", "linux-dedicated-arm64"));
        Directory.CreateDirectory(Path.Combine(Paths.VersionsDir, "0.8.0", "macos-client"));
        Directory.CreateDirectory(Path.Combine(Paths.VersionsDir, "0.9.0.old-deadbeef", "linux-dedicated-arm64"));

        var list = new BuildStore(Paths).List();

        Assert.Equal(2, list.Count);
        Assert.Equal(PlatformKey.LinuxDedicatedArm64, list.Single(b => b.Id == "0.9.0").PlatformKey);
        Assert.Equal(PlatformKey.MacOS, list.Single(b => b.Id == "0.8.0").PlatformKey);
        Assert.DoesNotContain(list, b => b.DirName.Contains(".old-", StringComparison.Ordinal));
    }

    // ── UpdateAvailability & UpdateScheduler ──────────────────────────────────

    [Fact]
    public void UpdateAvailability_does_not_overwrite_pinned_source_build()
    {
        var manifest = new ReleaseManifest
        {
            Version = "1.0.0",
            Tag = "v1.0.0",
            Platforms =
            {
                [PlatformKey.Linux] = new ManifestPlatform(
                    new ManifestFile("VortexArena-1.0.0-linux-x86_64.zip", "linux-client", 10,
                        new string('a', 64), "https://dl/g.zip"),
                    null),
            },
        };
        var sourceInstall = new InstalledState(
            "abc1234", InstalledState.LayoutComplete, PlatformKey.Linux, "linux-client", null,
            BuildId: "source:linux-client:main@abc1234", DirName: "source-linux-client-main-abc1234");

        Assert.True(sourceInstall.IsSourceBuild);
        var verdict = UpdateAvailability.Evaluate(
            manifest, "via feed", sourceInstall, PlatformKey.Linux, ReleaseChannels.Beta);

        Assert.Equal(UpdateStatus.UpToDate, verdict.Status);
        Assert.False(verdict.CanInstall);
    }

    [Fact]
    public async Task UpdateScheduler_Stop_during_inflight_check_does_not_race_dispose()
    {
        var inCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? checkError = null;

        var scheduler = new UpdateScheduler(
            async ct =>
            {
                inCheck.TrySetResult();
                try
                {
                    await releaseCheck.Task;
                    // Access the token after Stop() was called; must not throw ObjectDisposedException
                    _ = ct.IsCancellationRequested;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    checkError = ex;
                }
            },
            () => 15,
            (_, _) => Task.CompletedTask);

        scheduler.Start();
        await inCheck.Task;

        // Non-blocking Stop() while check is still running
        scheduler.Stop();
        releaseCheck.TrySetResult();
        await Task.Delay(50);

        Assert.Null(checkError);
    }

    // ── GitHubApiFeed: mid-publish starter signature/manifest assets ──────────

    [Fact]
    public async Task GitHubApiFeed_skips_release_when_signature_or_manifest_is_still_uploading()
    {
        const string listing = """
        [
          {
            "tag_name": "v0.3.0-alpha",
            "draft": false,
            "prerelease": true,
            "html_url": "https://example/0.3.0",
            "body": "",
            "assets": [
              { "name": "VortexArena-0.3.0-alpha-linux-x86_64.zip", "size": 10, "browser_download_url": "https://dl/03.zip", "digest": "sha256:aa", "state": "uploaded" },
              { "name": "latest.json", "size": 10, "browser_download_url": "https://dl/latest.json", "digest": "sha256:bb", "state": "uploaded" },
              { "name": "latest.json.minisig", "size": 0, "browser_download_url": "https://dl/latest.json.minisig", "digest": null, "state": "starter" }
            ]
          },
          {
            "tag_name": "v0.2.0-alpha",
            "draft": false,
            "prerelease": true,
            "html_url": "https://example/0.2.0",
            "body": "",
            "assets": [
              { "name": "VortexArena-0.2.0-alpha-linux-x86_64.zip", "size": 10, "browser_download_url": "https://dl/02.zip", "digest": "sha256:cc", "state": "uploaded" }
            ]
          }
        ]
        """;

        var http = new FakeHttp((req, _) => req.RequestUri!.Host == "api.github.com"
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(listing) }
            : new HttpResponseMessage(HttpStatusCode.NotFound));

        var feed = new GitHubApiFeed(http.Client(), ManifestSignaturePolicy.VerifyIfPresent, PlatformKey.Linux);
        var manifest = await feed.FetchLatestAsync(CancellationToken.None);

        // Skipped mid-publish v0.3.0-alpha (no tamper error, not treated as unsigned) and returned v0.2.0-alpha
        Assert.NotNull(manifest);
        Assert.Equal("0.2.0-alpha", manifest!.Version);
    }

    // ── CLI channel validation ────────────────────────────────────────────────

    [Theory]
    [InlineData("install")]
    [InlineData("update")]
    public void Cli_rejects_unknown_channel_with_usage_exit_code(string subcommand)
    {
        var cliDll = FindCliAssembly();
        if (cliDll is null)
            return;

        var (code, stdout, stderr) = BuildTools.CaptureResult("dotnet",
            [cliDll, "--json", subcommand, "--channel", "bogus"], timeoutMs: 15_000);

        Assert.Equal(2, code); // ExitCodes.Usage
        Assert.Contains("invalid_channel", stdout + stderr, StringComparison.Ordinal);
    }

    private static string? FindCliAssembly()
    {
        var root = ArchitectureTests.RepoRoot();
        foreach (var cfg in new[] { "Release", "Debug" })
        {
            var candidate = Path.Combine(root, "src", "Launcher.Cli", "bin", cfg, "net8.0", "vortex.dll");
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private sealed class FailingDownloader : IDownloader
    {
        public Task DownloadAsync(string url, string destPath, long expectedSize,
            string? expectedSha256, IProgress<double>? progress, CancellationToken ct) =>
            throw new InvalidOperationException("unexpected network call");
    }
}
