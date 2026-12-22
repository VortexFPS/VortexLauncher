using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Launcher.Core;
using Launcher.Core.Signing;
using Xunit;

namespace Launcher.Tests;

/// <summary>An HttpMessageHandler answering from a function, recording every request.</summary>
internal sealed class FakeHttp(Func<HttpRequestMessage, int, HttpResponseMessage> respond) : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = new();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(request);
        return Task.FromResult(respond(request, Requests.Count));
    }

    public HttpClient Client() => new(this);
}

/// <summary>The beta feed has to land on something a fresh player can install: the newest v* build
/// with a verifiable package for their platform, past engine-* template releases and builds whose job
/// failed for their OS.</summary>
public class InstallableFeedTests
{
    private static string Asset(string name, string? digest = "sha256:" + "ab", string? state = "uploaded") =>
        $$"""{ "name": "{{name}}", "size": 10, "browser_download_url": "https://dl/{{name}}", "digest": {{(digest is null ? "null" : $"\"{digest}\"")}}, "state": "{{state}}" }""";

    private static string Release(string tag, bool draft = false, params string[] assets) =>
        $$"""{ "tag_name": "{{tag}}", "draft": {{(draft ? "true" : "false")}}, "prerelease": true, "html_url": "h", "body": "", "assets": [{{string.Join(",", assets)}}] }""";

    private static string Listing(params string[] releases) => "[" + string.Join(",", releases) + "]";

    private static (GitHubApiFeed Feed, FakeHttp Http) FeedOver(string listing, string platform)
    {
        var http = new FakeHttp((req, _) => req.RequestUri!.Host == "api.github.com"
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(listing) }
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        return (new GitHubApiFeed(http.Client(), ManifestSignaturePolicy.VerifyIfPresent, platform), http);
    }

    [Fact]
    public void Candidates_are_game_builds_only()
    {
        var json = Listing(
            Release("engine-4.4.1-patched-3"),
            Release("v0.3.0", draft: true),
            Release("v0.2.0-alpha"),
            Release("nightly-2026-12-01"),
            Release("v0.1.0-alpha"));

        Assert.Equal(new[] { "v0.2.0-alpha", "v0.1.0-alpha" },
            GitHubApiFeed.Candidates(json).Select(r => r.TagName));
        Assert.Equal("v0.2.0-alpha", GitHubApiFeed.PickLatest(json)!.TagName);
    }

    [Fact]
    public async Task Skips_an_engine_release_and_a_build_with_nothing_for_this_platform()
    {
        var json = Listing(
            Release("engine-4.4.1-patched-3", false, Asset("godot-template-linux.zip")),
            // Newest game build, but its Linux job failed.
            Release("v0.2.0-alpha", false, Asset("VortexArena-0.2.0-alpha-windows-x86_64.zip")),
            Release("v0.1.9-alpha", false,
                Asset("VortexArena-0.1.9-alpha-windows-x86_64.zip"),
                Asset("VortexArena-0.1.9-alpha-linux-x86_64.zip")));

        var (feed, _) = FeedOver(json, PlatformKey.Linux);
        var m = await feed.FetchLatestAsync(CancellationToken.None);

        Assert.Equal("0.1.9-alpha", m!.Version);
        Assert.True(m.IsInstallableOn(PlatformKey.Linux));
    }

    [Fact]
    public async Task The_newest_build_wins_when_it_has_this_platform()
    {
        var json = Listing(
            Release("engine-4.4.1-patched-3"),
            Release("v0.2.0-alpha", false, Asset("VortexArena-0.2.0-alpha-windows-x86_64.zip")),
            Release("v0.1.9-alpha", false, Asset("VortexArena-0.1.9-alpha-windows-x86_64.zip")));

        var (feed, _) = FeedOver(json, PlatformKey.Windows);

        Assert.Equal("0.2.0-alpha", (await feed.FetchLatestAsync(CancellationToken.None))!.Version);
    }

    [Fact]
    public async Task A_package_still_uploading_or_without_a_checksum_does_not_count()
    {
        var json = Listing(
            Release("v0.2.0-alpha", false, Asset("VortexArena-0.2.0-alpha-linux-x86_64.zip", state: "starter")),
            Release("v0.1.9-alpha", false, Asset("VortexArena-0.1.9-alpha-linux-x86_64.zip", digest: null)),
            Release("v0.1.8-alpha", false, Asset("VortexArena-0.1.8-alpha-linux-x86_64.zip")));

        var (feed, _) = FeedOver(json, PlatformKey.Linux);

        Assert.Equal("0.1.8-alpha", (await feed.FetchLatestAsync(CancellationToken.None))!.Version);
    }

    [Fact]
    public async Task Nothing_installable_is_null_so_the_chain_moves_on()
    {
        var json = Listing(Release("engine-4.4.1-patched-3"),
            Release("v0.2.0-alpha", false, Asset("VortexArena-0.2.0-alpha-windows-x86_64.zip")));

        var (feed, http) = FeedOver(json, PlatformKey.MacOS);

        Assert.Null(await feed.FetchLatestAsync(CancellationToken.None));
        Assert.Single(http.Requests); // no SHA256SUMS fetched for releases with nothing for macOS
    }

    // A release that publishes latest.json.minisig. The key is throwaway test data from a fixed seed, and the
    // signature was made with python's cryptography package, like the fixtures in SigningTests.
    private const string SignedManifest =
        """{"schema":1,"version":"0.3.0-alpha","tag":"v0.3.0-alpha","channel":"prerelease","platforms":{"linux-x86_64":{"complete":{"name":"VortexArena-0.3.0-alpha-linux-x86_64.zip","root":"linux-client","size":10,"sha256":"cdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcd","url":"https://dl/signed.zip"}}}}""" + "\n";
    private const string ManifestSignature =
        "untrusted comment: signature from minisign secret key\n" +
        "RWQBAgMEBQYHCHqxZzuUy/83ECDKsXao4mZKftinQnrjFmiUW1EoG3tjIj5Toqga6vpMSe7HNvD75DCr90aE9w37ZpZvci4DCAk=\n" +
        "trusted comment: timestamp:1764460800\tfile:latest.json\n" +
        "fF671yDx71YfSuKxo9+K0ywMSGHKnh1ttUyj8+Jb+fcp806Jut77OVXtI8xwILxvf7aAm7IbnvjEV6h9OfK4Dg==\n";
    private static readonly MinisignPublicKey TestKey =
        MinisignPublicKey.Parse("RWQBAgMEBQYHCODbfsr9fC6psreM15rgyZRmLf/5t7RRH2DYm183RkeC");

    /// <summary>A listing with one release under <paramref name="tag"/>, whose latest.json and signature are
    /// served as given; null means listed but failing to download.</summary>
    private static GitHubApiFeed SignedFeed(string? manifest, string? signature, string tag = "v0.3.0-alpha",
        ManifestSignaturePolicy policy = ManifestSignaturePolicy.Required, bool listSignature = true)
    {
        List<string> assets = [Asset($"VortexArena-{tag[1..]}-linux-x86_64.zip"), Asset("latest.json")];
        if (listSignature)
            assets.Add(Asset("latest.json.minisig"));
        var listing = Listing(Release(tag, false, [.. assets]));
        var http = new FakeHttp((req, _) =>
        {
            var body = req.RequestUri!.Host == "api.github.com" ? listing
                : req.RequestUri.AbsolutePath.EndsWith("latest.json.minisig") ? signature
                : req.RequestUri.AbsolutePath.EndsWith("latest.json") ? manifest
                : null;
            return body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        });
        return new GitHubApiFeed(http.Client(), policy, PlatformKey.Linux, [TestKey]);
    }

    [Theory]
    [InlineData(ManifestSignaturePolicy.VerifyIfPresent)]
    [InlineData(ManifestSignaturePolicy.Required)]
    public async Task A_signed_prerelease_is_read_from_its_own_manifest(ManifestSignaturePolicy policy)
    {
        var m = await SignedFeed(SignedManifest, ManifestSignature, policy: policy)
            .FetchLatestAsync(CancellationToken.None);

        // The download and checksum come from the signed file, not from the listing.
        Assert.Equal("https://dl/signed.zip", m!.PlatformFor(PlatformKey.Linux)!.Bundle!.Url);
        Assert.StartsWith("cdcd", m.PlatformFor(PlatformKey.Linux)!.Bundle!.Sha256);
        Assert.Contains("signed by key", m.SignatureStatus);
        Assert.True(m.Prerelease);
    }

    [Fact]
    public async Task A_changed_manifest_stops_the_update() =>
        await Assert.ThrowsAsync<ManifestSignatureException>(() =>
            SignedFeed(SignedManifest.Replace("signed.zip", "other.zip"), ManifestSignature,
                policy: ManifestSignaturePolicy.VerifyIfPresent).FetchLatestAsync(CancellationToken.None));

    [Fact]
    public async Task A_signed_manifest_of_another_release_stops_the_update()
    {
        var ex = await Assert.ThrowsAsync<ManifestSignatureException>(() =>
            SignedFeed(SignedManifest, ManifestSignature, tag: "v0.4.0-alpha",
                policy: ManifestSignaturePolicy.VerifyIfPresent).FetchLatestAsync(CancellationToken.None));
        Assert.Contains("v0.3.0-alpha", ex.Message);
    }

    [Theory]
    [InlineData(null, ManifestSignature)]
    [InlineData(SignedManifest, null)]
    public async Task A_listed_signature_that_cannot_be_checked_is_not_unsigned(string? manifest, string? signature) =>
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            SignedFeed(manifest, signature, policy: ManifestSignaturePolicy.VerifyIfPresent)
                .FetchLatestAsync(CancellationToken.None));

    [Fact]
    public async Task An_unsigned_release_is_used_only_while_signatures_are_optional()
    {
        var m = await SignedFeed(SignedManifest, null, policy: ManifestSignaturePolicy.VerifyIfPresent,
            listSignature: false).FetchLatestAsync(CancellationToken.None);
        Assert.StartsWith("unsigned", m!.SignatureStatus);

        await Assert.ThrowsAsync<UnsignableFeedException>(() =>
            SignedFeed(SignedManifest, null, listSignature: false).FetchLatestAsync(CancellationToken.None));
    }

    [Fact]
    public void A_core_zip_without_its_assets_pack_is_not_installable()
    {
        var core = new ManifestFile("c.zip", "linux-client", 1, "aa", "u");
        var m = new ReleaseManifest
        {
            Version = "0.2.0", Tag = "v0.2.0",
            Platforms = { [PlatformKey.Linux] = new ManifestPlatform(null, core) },
        };

        Assert.False(m.IsInstallableOn(PlatformKey.Linux));
        Assert.True((m with { Assets = new ManifestAssets("a.zip", "abc", 1, "bb", "u") })
            .IsInstallableOn(PlatformKey.Linux));
        Assert.Equal(UpdateStatus.NoPackageForPlatform,
            UpdateAvailability.Evaluate(m, "", null, PlatformKey.Linux, ReleaseChannels.Beta).Status);
    }
}

/// <summary>A 1.5 GB first install over a home connection: drops, stalls and bad partials have to be
/// absorbed rather than reported.</summary>
public sealed class DownloadResilienceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vortex-dl-tests", Path.GetRandomFileName());
    private readonly byte[] _payload = RandomNumberGenerator.GetBytes(200_000);
    private string Sha => Convert.ToHexString(SHA256.HashData(_payload)).ToLowerInvariant();
    private string Dest => Path.Combine(_dir, "game.zip");

    private static readonly DownloadOptions Fast = new()
    {
        StallTimeout = TimeSpan.FromMilliseconds(200),
        Delay = (_, _) => Task.CompletedTask,
    };

    public DownloadResilienceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    /// <summary>Serve _payload honouring Range, optionally cutting the body short.</summary>
    private HttpResponseMessage Serve(HttpRequestMessage req, Stream? bodyOverride = null)
    {
        var from = (int)(req.Headers.Range?.Ranges.First().From ?? 0);
        var resp = new HttpResponseMessage(from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
        {
            Content = new StreamContent(bodyOverride ?? new MemoryStream(_payload, from, _payload.Length - from)),
        };
        return resp;
    }

    [Fact]
    public async Task A_dropped_connection_resumes_where_it_stopped()
    {
        var http = new FakeHttp((req, n) => n == 1
            ? Serve(req, new BreakingStream(_payload, breakAfter: 120_000))
            : Serve(req));

        await new DownloadService(http.Client(), Fast)
            .DownloadAsync("https://dl/x", Dest, _payload.Length, Sha, null, CancellationToken.None);

        Assert.Equal(_payload, await File.ReadAllBytesAsync(Dest));
        Assert.Equal(120_000, http.Requests[1].Headers.Range!.Ranges.First().From);
    }

    [Fact]
    public async Task A_stalled_connection_is_abandoned_and_retried()
    {
        var http = new FakeHttp((req, n) => n == 1 ? Serve(req, new StallingStream()) : Serve(req));

        await new DownloadService(http.Client(), Fast)
            .DownloadAsync("https://dl/x", Dest, _payload.Length, Sha, null, CancellationToken.None);

        Assert.Equal(2, http.Requests.Count);
        Assert.Equal(_payload, await File.ReadAllBytesAsync(Dest));
    }

    [Fact]
    public async Task A_clean_close_before_the_end_is_retried_not_checksummed()
    {
        var http = new FakeHttp((req, n) => n == 1
            ? Serve(req, new MemoryStream(_payload, 0, 50_000))
            : Serve(req));

        await new DownloadService(http.Client(), Fast)
            .DownloadAsync("https://dl/x", Dest, _payload.Length, Sha, null, CancellationToken.None);

        Assert.Equal(_payload, await File.ReadAllBytesAsync(Dest));
    }

    [Fact]
    public async Task A_resumed_partial_that_fails_the_checksum_is_redone_from_zero_once()
    {
        // Same name, wrong bytes: some other download left this here.
        await File.WriteAllBytesAsync(Dest, RandomNumberGenerator.GetBytes(80_000));
        var http = new FakeHttp((req, _) => Serve(req));

        await new DownloadService(http.Client(), Fast)
            .DownloadAsync("https://dl/x", Dest, _payload.Length, Sha, null, CancellationToken.None);

        Assert.Equal(_payload, await File.ReadAllBytesAsync(Dest));
        Assert.Null(http.Requests[^1].Headers.Range);
    }

    [Fact]
    public async Task A_404_is_not_retried()
    {
        var http = new FakeHttp((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => new DownloadService(http.Client(), Fast)
            .DownloadAsync("https://dl/x", Dest, _payload.Length, Sha, null, CancellationToken.None));
        Assert.Single(http.Requests);

        // Reported as what it is, in words a player can act on — not as a dropped connection, and not
        // as an unhandled exception out of `vortex install`.
        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
        Assert.Contains("404", ex.Message);
        Assert.Contains("game.zip", ex.Message);
        Assert.Equal(InstallFailureKind.PackageUnavailable, InstallFailure.Classify(ex));
    }

    [Fact]
    public async Task Gives_up_after_max_attempts_keeping_what_arrived()
    {
        var http = new FakeHttp((req, _) => Serve(req, new BreakingStream(_payload, breakAfter: 1_000)));
        var options = Fast with { MaxAttempts = 3 };

        var ex = await Assert.ThrowsAsync<DownloadFailedException>(() => new DownloadService(http.Client(), options)
            .DownloadAsync("https://dl/x", Dest, _payload.Length, Sha, null, CancellationToken.None));

        Assert.Equal(3, http.Requests.Count);
        Assert.Contains("after 3 attempts", ex.Message);
        Assert.True(new FileInfo(Dest).Length > 0); // kept for the next try to resume
        Assert.Equal(InstallFailureKind.DownloadFailed, InstallFailure.Classify(ex));
    }

    [Fact]
    public async Task A_server_that_ignores_Range_is_not_downloaded_twice_for_a_bad_checksum()
    {
        // A partial on disk, a server that answers the Range with a full 200, and a published checksum
        // that does not match the bytes. The file was rewritten from zero, so none of it is suspect:
        // a second full download would fetch the same bytes and fail the same way.
        await File.WriteAllBytesAsync(Dest, _payload.AsSpan(0, 80_000).ToArray());
        var http = new FakeHttp((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(_payload),
        });
        var wrongSha = Convert.ToHexString(SHA256.HashData([1, 2, 3])).ToLowerInvariant();

        await Assert.ThrowsAsync<InvalidOperationException>(() => new DownloadService(http.Client(), Fast)
            .DownloadAsync("https://dl/x", Dest, _payload.Length, wrongSha, null, CancellationToken.None));

        Assert.Single(http.Requests);
        Assert.NotNull(http.Requests[0].Headers.Range);
    }

    [Fact]
    public async Task Cancellation_is_not_retried()
    {
        using var cts = new CancellationTokenSource();
        var http = new FakeHttp((req, _) =>
        {
            cts.Cancel();
            return Serve(req, new StallingStream());
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new DownloadService(http.Client(), Fast)
            .DownloadAsync("https://dl/x", Dest, _payload.Length, Sha, null, cts.Token));
        Assert.Single(http.Requests);
    }

    /// <summary>Serves bytes then throws, the way a reset connection surfaces from a response body.</summary>
    private sealed class BreakingStream(byte[] data, int breakAfter) : MemoryStream(data, 0, breakAfter)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var n = await base.ReadAsync(buffer, ct);
            return n > 0 ? n : throw new IOException("connection reset by peer");
        }
    }

    /// <summary>Never produces a byte.</summary>
    private sealed class StallingStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
    }
}

/// <summary>Disk space, the staging sweep and the cross-process install lock.</summary>
public sealed class InstallHousekeepingTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "vortex-install-tests", Path.GetRandomFileName());
    private readonly LauncherPaths _paths;
    private readonly CopyDownloader _net = new();

    public InstallHousekeepingTests() => _paths = new LauncherPaths(Path.Combine(_tmp, "root"));

    public void Dispose()
    {
        try { Directory.Delete(_tmp, recursive: true); } catch { /* best-effort */ }
    }

    private InstallService Installs(long? free = null) =>
        new(_paths, _net, freeSpace: _ => free);

    private ReleaseManifest Manifest(string version)
    {
        var src = Path.Combine(_tmp, "src", version);
        Directory.CreateDirectory(Path.Combine(src, "linux-client"));
        File.WriteAllText(Path.Combine(src, "linux-client", "VortexArena.x86_64"), "bin " + version);
        var zip = Path.Combine(_tmp, $"VortexArena-{version}-linux-x86_64.zip");
        if (!File.Exists(zip))
            ZipFile.CreateFromDirectory(src, zip);
        var url = "https://dl/" + Path.GetFileName(zip);
        _net.Map[url] = zip;
        var sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(zip))).ToLowerInvariant();
        return new ReleaseManifest
        {
            Version = version, Tag = "v" + version,
            Platforms =
            {
                [PlatformKey.Linux] = new ManifestPlatform(
                    new ManifestFile(Path.GetFileName(zip), "linux-client", new FileInfo(zip).Length, sha, url), null),
            },
        };
    }

    [Fact]
    public async Task Too_little_space_refuses_before_downloading_anything()
    {
        var m = Manifest("0.2.0");

        var ex = await Assert.ThrowsAsync<InsufficientDiskSpaceException>(() => Installs(free: 1_000)
            .InstallAsync(m, PlatformKey.Linux, preferCore: false, null, CancellationToken.None));

        Assert.Contains("0.2.0", ex.Message);
        Assert.Empty(_net.Downloads);
    }

    [Fact]
    public async Task Unknown_free_space_does_not_block_an_install()
    {
        var state = await Installs(free: null)
            .InstallAsync(Manifest("0.2.0"), PlatformKey.Linux, preferCore: false, null, CancellationToken.None);

        Assert.Equal("0.2.0", state.Version);
    }

    [Fact]
    public async Task Staging_is_swept_of_stale_leftovers_but_keeps_the_partial_being_resumed()
    {
        var m = Manifest("0.2.0");
        _paths.EnsureCreated();
        var target = m.Platforms[PlatformKey.Linux].Bundle!.Name;
        File.WriteAllText(Path.Combine(_paths.StagingDir, "VortexArena-0.1.0-linux-x86_64.zip"), "old partial");
        Directory.CreateDirectory(Path.Combine(_paths.StagingDir, "extract-0.1.0", "linux-client"));
        Directory.CreateDirectory(Path.Combine(_paths.AssetStoreDir, "abc123def456.staging"));

        // Observe staging at the moment the download starts.
        string[]? seen = null;
        _net.OnDownload = () => seen = Directory.GetFileSystemEntries(_paths.StagingDir).Select(Path.GetFileName).ToArray()!;
        File.WriteAllText(Path.Combine(_paths.StagingDir, target), "partial of the target");

        await Installs().InstallAsync(m, PlatformKey.Linux, preferCore: false, null, CancellationToken.None);

        Assert.Equal(new[] { target }, seen);
        Assert.Empty(Directory.GetDirectories(_paths.AssetStoreDir));
    }

    [Fact]
    public async Task A_second_install_on_the_same_root_is_refused_while_one_runs()
    {
        using (InstallLock.Acquire(_paths))
        {
            await Assert.ThrowsAsync<InstallInProgressException>(() => Installs()
                .InstallAsync(Manifest("0.2.0"), PlatformKey.Linux, preferCore: false, null, CancellationToken.None));
        }

        // Released on dispose: the next one goes through.
        await Installs().InstallAsync(Manifest("0.2.0"), PlatformKey.Linux, preferCore: false, null, CancellationToken.None);
    }

    [Fact]
    public async Task Pinning_is_refused_while_an_install_runs()
    {
        var installs = Installs();
        await installs.InstallAsync(Manifest("0.2.0"), PlatformKey.Linux, preferCore: false, null, CancellationToken.None);
        var build = installs.Builds.List().Single();

        using (InstallLock.Acquire(_paths))
            Assert.Throws<InstallInProgressException>(() => installs.Pin(build));

        Assert.Equal("0.2.0", installs.Pin(build).Version);
    }

    [Fact]
    public void Only_a_held_lock_file_counts_as_another_install()
    {
        var path = Path.Combine(_paths.GameDir, InstallLock.FileName);

        // Missing, or present and unheld: whatever stopped the open, it was not another install, and
        // the player must not be told to wait for one.
        Assert.False(InstallLock.HeldByAnother(path));
        Directory.CreateDirectory(_paths.GameDir);
        File.WriteAllText(path, "");
        Assert.False(InstallLock.HeldByAnother(path));

        using (InstallLock.Acquire(_paths))
            Assert.True(InstallLock.HeldByAnother(path));
    }

    [Fact]
    public void Install_failures_map_to_what_a_player_can_do_about_them()
    {
        var inner = new IOException("x");
        Assert.Equal(InstallFailureKind.DiskFull, InstallFailure.Classify(new InsufficientDiskSpaceException("x")));
        Assert.Equal(InstallFailureKind.InProgress, InstallFailure.Classify(new InstallInProgressException("x", inner)));
        Assert.Equal(InstallFailureKind.DownloadFailed, InstallFailure.Classify(new DownloadFailedException("x", inner)));
        Assert.Equal(InstallFailureKind.PackageUnavailable,
            InstallFailure.Classify(new HttpRequestException("x", null, HttpStatusCode.NotFound)));

        // Local trouble on the last step is a failed install, not a download to retry later.
        Assert.Equal(InstallFailureKind.Failed, InstallFailure.Classify(new IOException("sharing violation")));
        Assert.Equal(InstallFailureKind.Failed, InstallFailure.Classify(new UnauthorizedAccessException("denied")));
        Assert.Equal(InstallFailureKind.Failed, InstallFailure.Classify(new InvalidOperationException("checksum")));

        // A bug stays a bug.
        Assert.Null(InstallFailure.Classify(new NullReferenceException()));
        Assert.Null(InstallFailure.Classify(new OperationCanceledException()));
    }

    [Fact]
    public void Free_space_is_measured_where_a_symlinked_root_points()
    {
        if (OperatingSystem.IsWindows())
            return; // the Unix mount-prefix path only; Windows asks the drive letter

        var real = Path.Combine(_tmp, "real");
        Directory.CreateDirectory(real);
        Directory.CreateSymbolicLink(Path.Combine(_tmp, "link"), real);

        // Through the link, and past it into a root that does not exist yet. The expected side is
        // resolved too, because on macOS the temp dir itself sits behind /var -> /private/var.
        Assert.Equal(Path.Combine(DiskSpace.ResolveLinks(real), "not-yet", "root"),
            DiskSpace.ResolveLinks(Path.Combine(_tmp, "link", "not-yet", "root")));
    }

    [Fact]
    public async Task IoRetry_absorbs_a_transient_lock_and_surfaces_a_persistent_one()
    {
        var calls = 0;
        await IoRetry.RunAsync(() =>
        {
            if (++calls < 3)
                throw new UnauthorizedAccessException("held by the scanner");
        }, CancellationToken.None, delay: (_, _) => Task.CompletedTask);
        Assert.Equal(3, calls);

        await Assert.ThrowsAsync<IOException>(() => IoRetry.RunAsync(
            () => throw new IOException("still held"), CancellationToken.None, attempts: 4,
            delay: (_, _) => Task.CompletedTask));
    }

    private sealed class CopyDownloader : IDownloader
    {
        public Dictionary<string, string> Map { get; } = new();
        public List<string> Downloads { get; } = new();
        public Action? OnDownload { get; set; }

        public Task DownloadAsync(string url, string destPath, long expectedSize, string? expectedSha256,
            IProgress<double>? progress, CancellationToken ct)
        {
            OnDownload?.Invoke();
            Downloads.Add(url);
            File.Copy(Map[url], destPath, overwrite: true);
            return Task.CompletedTask;
        }
    }
}
