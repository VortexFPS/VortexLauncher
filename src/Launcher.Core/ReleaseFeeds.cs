using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Launcher.Core.Signing;

namespace Launcher.Core;

public interface IReleaseFeed
{
    string Name { get; }
    Task<ReleaseManifest?> FetchLatestAsync(CancellationToken ct);
}

/// <summary>The default path (ADR-0015 §5): latest.json off the newest FULL release via the
/// /releases/latest/download redirect. Plain HTTP, no API quota. Returns null (not an error)
/// while no stable release carries a manifest — the API fallback covers that window.
///
/// This is also where the release signature is checked, and it is checked here rather than in the
/// installer on purpose: this is the one door a manifest comes through, so verification cannot be
/// skipped by a caller that forgot to ask for it. See <see cref="ReleaseSigning"/> for why the
/// manifest is the thing signed.</summary>
public sealed class ManifestFeed(HttpClient http, ManifestSignaturePolicy? policy = null) : IReleaseFeed
{
    private readonly ManifestSignaturePolicy _policy = policy ?? ReleaseSigning.ResolvePolicy();

    public string Name => "latest.json (stable channel)";

    public async Task<ReleaseManifest?> FetchLatestAsync(CancellationToken ct)
    {
        using var resp = await http.GetAsync(LauncherConfig.LatestManifestUrl, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            return null; // no stable release yet, or it predates latest.json
        resp.EnsureSuccessStatusCode();

        // Bytes, not ReadAsStringAsync: the signature covers latest.json exactly as published, and a
        // trip through string and back would be verifying a re-encoding of it rather than it.
        var published = await resp.Content.ReadAsByteArrayAsync(ct);
        var signature = await FetchSignatureAsync(ct);
        var status = ReleaseSigning.Check(_policy, published, signature, "latest.json");

        var manifest = ParsePublished(published);
        return manifest is null ? null : manifest with { SignatureStatus = status };
    }

    /// <summary>The .minisig published beside the manifest, or null if the release carries none.
    ///
    /// Only a 404 means "not signed". Any other status throws rather than reading as unsigned,
    /// because a signature fetch that merely fails looks exactly like one an attacker made fail, and
    /// letting a 500 mean "no signature here" hands over the downgrade for the price of breaking one
    /// asset. Note where that guarantee actually lands: this throws
    /// <see cref="HttpRequestException"/>, which <see cref="CompositeFeed"/> treats as "feed
    /// unavailable" and moves past. Under <see cref="ManifestSignaturePolicy.Required"/> that is
    /// still closed, because the only feed behind this one is unsignable and gets refused too.
    /// Under verify-if-present the chain does land on that unsigned fallback — the same place a 404
    /// would have left it, which is the policy's known cost, not a hole this method can close.</summary>
    private async Task<string?> FetchSignatureAsync(CancellationToken ct)
    {
        if (_policy == ManifestSignaturePolicy.Off)
            return null;

        using var resp = await http.GetAsync(LauncherConfig.LatestManifestSignatureUrl, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            return null;
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct);
    }

    /// <summary>Parse latest.json from its published bytes, minus a byte-order mark. The BOM is part
    /// of what the signature covers, so it comes off here, after the check, and not before.</summary>
    internal static ReleaseManifest? ParsePublished(byte[] bytes) =>
        ReleaseManifest.Parse(Encoding.UTF8.GetString(
            bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
                ? bytes.AsSpan(3)
                : bytes));
}

/// <summary>The fallback (and the only path that sees prereleases): list releases via the GitHub
/// API and take the newest game build this platform can install.
///
/// A release that publishes <c>latest.json.minisig</c> is read from its own signed
/// <c>latest.json</c>, checked as <see cref="ManifestFeed"/> checks the stable one. The listing then
/// only decides which release to look at.
///
/// For any other release the manifest is assembled here out of the listing, taking checksums from
/// the SHA256SUMS file, else from GitHub's own per-asset sha256 digest. Nobody can have signed that,
/// which is fine while the policy is verify-if-present and refused once it is required; see
/// <see cref="ReleaseSigning.EnsureUnsignedFeedAllowed"/>.</summary>
public sealed partial class GitHubApiFeed(
    HttpClient http, ManifestSignaturePolicy? policy = null, string? platformKey = null,
    IReadOnlyList<MinisignPublicKey>? trustedKeys = null)
    : IReleaseFeed
{
    private const string ManifestAsset = "latest.json";
    private const string SignatureAsset = ManifestAsset + ".minisig";

    private readonly ManifestSignaturePolicy _policy = policy ?? ReleaseSigning.ResolvePolicy();

    /// <summary>The platform a release has to be installable on to be returned. Defaults to this
    /// machine's, which is what every caller installing for itself wants.</summary>
    private readonly string _platformKey = platformKey ?? PlatformKey.Current;

    /// <summary>Optional token for the API listing, read from this environment variable. Unset for
    /// players: 60 unauthenticated requests an hour per IP is plenty for one launcher. It exists for
    /// CI runners, whose IPs are shared with everybody else's jobs and routinely exhaust that budget.
    /// Sent only to api.github.com, never to download URLs.</summary>
    public const string TokenVariable = "VORTEX_GITHUB_TOKEN";

    public string Name => "GitHub Releases API (fallback)";

    /// <summary>The newest game build that is actually installable on this platform, not merely the
    /// newest release.
    ///
    /// The game repo publishes more than game builds: <c>engine-*</c> releases carry Godot export
    /// templates and no game at all, and a build whose job failed for one OS has nothing for it.
    /// Taking the first non-draft release, as this did, handed a brand-new player "has no
    /// downloadable package" whenever an engine release was the newest thing on the repo — on the
    /// default (beta) channel, where this feed is asked first. Walking back to the newest build
    /// that has a verifiable package for this platform is what the player wanted.</summary>
    public async Task<ReleaseManifest?> FetchLatestAsync(CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, LauncherConfig.ReleasesApiUrl);
        if (Environment.GetEnvironmentVariable(TokenVariable) is { Length: > 0 } token)
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        using var resp = await http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct);

        foreach (var release in Candidates(json))
        {
            // Cheap filter first: only fetch SHA256SUMS for a release that has a zip for this platform.
            if (!release.Assets.Any(a => IsUploaded(a)
                    && PlatformKey.TryParseZipName(a.Name, VersionOf(release), out var key, out _, out _)
                    && key == _platformKey))
                continue;

            var sigAsset = release.Assets.FirstOrDefault(a => a.Name == SignatureAsset);
            var manifestAsset = release.Assets.FirstOrDefault(a => a.Name == ManifestAsset);

            // A release whose manifest or signature asset is still uploading (state: "starter") is
            // mid-publish: skip it rather than treating it as unsigned or throwing a tamper error.
            if ((sigAsset is not null && !IsUploaded(sigAsset))
                || (manifestAsset is not null && !IsUploaded(manifestAsset)))
                continue;

            ReleaseManifest manifest;
            if (_policy != ManifestSignaturePolicy.Off && sigAsset is not null)
                manifest = await FetchSignedAsync(release, manifestAsset, sigAsset, ct);
            else
            {
                ReleaseSigning.EnsureUnsignedFeedAllowed(_policy, $"{Name}, {release.TagName}");
                manifest = Synthesize(release, await FetchSumsAsync(release, ct));
            }
            if (manifest.IsInstallableOn(_platformKey))
                return manifest;
        }
        return null;
    }

    /// <summary>The release's own latest.json, once its signature checks out.
    ///
    /// A signature proves who wrote the file, not which release it belongs to, so the tag inside it has
    /// to match the release it was attached to. Otherwise the signed file of an older build could be
    /// attached to a newer tag and still pass. A listed file that then fails to download throws
    /// <see cref="HttpRequestException"/>: "could not check" must not read as "not signed".</summary>
    private async Task<ReleaseManifest> FetchSignedAsync(
        ApiRelease release, ApiAsset? manifestAsset, ApiAsset signatureAsset, CancellationToken ct)
    {
        var name = $"{ManifestAsset} of {release.TagName}";
        if (manifestAsset is null || !IsUploaded(manifestAsset))
            throw new ManifestSignatureException(
                $"{release.TagName} publishes a signature but not the {ManifestAsset} it signs.");

        var published = await http.GetByteArrayAsync(manifestAsset.BrowserDownloadUrl, ct);
        var signature = await http.GetStringAsync(signatureAsset.BrowserDownloadUrl, ct);
        var status = ReleaseSigning.Check(_policy, published, signature, name, trustedKeys);

        var manifest = ManifestFeed.ParsePublished(published);
        if (manifest?.Tag != release.TagName)
            throw new ManifestSignatureException(
                $"{name} is signed, but it describes {manifest?.Tag ?? "no release"}. Refusing to " +
                "install anything from it — your installed version still plays.");
        return manifest with
        {
            NotesBody = release.Body,
            Prerelease = release.Prerelease,
            SignatureStatus = status,
        };
    }

    /// <summary>The SHA256SUMS file is small — fetch it for checksums when present. Its absence or a
    /// failed fetch is not fatal: GitHub's per-asset digests still cover the files.</summary>
    private async Task<Dictionary<string, string>> FetchSumsAsync(ApiRelease release, CancellationToken ct)
    {
        var sumsAsset = release.Assets.FirstOrDefault(a =>
            IsUploaded(a) && a.Name.StartsWith("SHA256SUMS-", StringComparison.Ordinal));
        if (sumsAsset is null)
            return new Dictionary<string, string>();
        try { return ChecksumFile.Parse(await http.GetStringAsync(sumsAsset.BrowserDownloadUrl, ct)); }
        catch (HttpRequestException) { return new Dictionary<string, string>(); }
    }

    /// <summary>Game builds from a /releases listing, newest first: not drafts, and tagged
    /// <c>v&lt;digit&gt;</c>. The tag rule is the game repo's convention (v0.1.1-alpha) and the one the
    /// website's build badge uses too; it is what keeps <c>engine-*</c> template releases out.
    /// Prereleases are included — every game build so far is one.</summary>
    public static IReadOnlyList<ApiRelease> Candidates(string releasesJson) =>
        (JsonSerializer.Deserialize<List<ApiRelease>>(releasesJson, ReleaseManifest.JsonOptions) ?? [])
            .Where(r => !r.Draft && GameBuildTag().IsMatch(r.TagName))
            .ToList();

    /// <summary>The newest game build in a /releases listing, installable or not.</summary>
    public static ApiRelease? PickLatest(string releasesJson) => Candidates(releasesJson).FirstOrDefault();

    /// <summary>GitHub lists an asset while it is still uploading (<c>state: "starter"</c>), with its
    /// final name and a size that is not the final one. A release seen mid-publish must not be
    /// installed from. An absent state is treated as uploaded, which is what older payloads mean.</summary>
    private static bool IsUploaded(ApiAsset a) => a.State is null or "uploaded";

    private static string VersionOf(ApiRelease release) => release.TagName.TrimStart('v');

    [System.Text.RegularExpressions.GeneratedRegex(@"^v\d")]
    private static partial System.Text.RegularExpressions.Regex GameBuildTag();

    /// <summary>Build a manifest from bare release assets. Checksum precedence: SHA256SUMS entry,
    /// then the GitHub asset digest. A file with NO checksum from either source is dropped —
    /// the installer never installs unverified bits (ADR-0015 invariant #2).</summary>
    public static ReleaseManifest Synthesize(ApiRelease release, IReadOnlyDictionary<string, string> sums)
    {
        var version = release.TagName.TrimStart('v');
        // Synthesized from asset filenames, which carry no key name at all — a zip is "core" if it
        // ends -core.zip and complete otherwise — so this side of the rename is naming only.
        var complete = new Dictionary<string, ManifestFile>();
        var core = new Dictionary<string, ManifestFile>();
        ManifestAssets? assetsPack = null;

        foreach (var a in release.Assets)
        {
            if (!IsUploaded(a))
                continue;
            var sha = sums.TryGetValue(a.Name, out var s) ? s
                : a.Digest?.StartsWith("sha256:", StringComparison.Ordinal) == true
                    ? a.Digest["sha256:".Length..].ToLowerInvariant()
                    : null;
            if (sha is null)
                continue;

            if (AssetsPackName().Match(a.Name) is { Success: true } m)
            {
                assetsPack = new ManifestAssets(a.Name, m.Groups[1].Value, a.Size, sha, a.BrowserDownloadUrl);
                continue;
            }
            if (PlatformKey.TryParseZipName(a.Name, version, out var key, out var root, out var isCore))
                (isCore ? core : complete)[key] = new ManifestFile(a.Name, root, a.Size, sha, a.BrowserDownloadUrl);
        }

        var platforms = complete.Keys.Union(core.Keys).ToDictionary(
            k => k,
            k => new ManifestPlatform(complete.GetValueOrDefault(k), core.GetValueOrDefault(k)));

        return new ReleaseManifest
        {
            Version = version,
            Tag = release.TagName,
            Channel = release.Prerelease ? "prerelease" : "stable",
            NotesUrl = release.HtmlUrl,
            Assets = assetsPack,
            Platforms = platforms,
            NotesBody = release.Body,
            Prerelease = release.Prerelease,
            SignatureStatus = "unsigned (assembled from the GitHub API, nothing to verify)",
        };
    }

    [System.Text.RegularExpressions.GeneratedRegex(
        "^(?:" + LauncherConfig.ArtifactPrefixPattern + @")-assets-([0-9a-f]{12})\.zip$")]
    private static partial System.Text.RegularExpressions.Regex AssetsPackName();

    public sealed record ApiRelease(
        [property: JsonPropertyName("tag_name")] string TagName,
        [property: JsonPropertyName("prerelease")] bool Prerelease,
        [property: JsonPropertyName("draft")] bool Draft,
        [property: JsonPropertyName("html_url")] string? HtmlUrl,
        [property: JsonPropertyName("body")] string? Body,
        [property: JsonPropertyName("assets")] List<ApiAsset> Assets);

    public sealed record ApiAsset(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("size")] long Size,
        [property: JsonPropertyName("browser_download_url")] string BrowserDownloadUrl,
        [property: JsonPropertyName("digest")] string? Digest,
        [property: JsonPropertyName("state")] string? State = null);
}

/// <summary>Manifest first, API fallback. Network failure → null + a reason the UI can show;
/// the caller NEVER blocks Play on this (ADR-0015 invariant #1).</summary>
public sealed class CompositeFeed(params IReleaseFeed[] feeds)
{
    /// <summary>Note what is NOT caught below: <see cref="ManifestSignatureException"/> propagates out
    /// of the whole chain. Falling through to the next feed after a signature failure would turn
    /// "this manifest was tampered with" into "try a source with weaker checks", which is the
    /// attack, not the recovery. It has to reach the caller as an error with its message intact —
    /// a soft "feed unavailable" return would be summarized away by the UI, and the one thing a
    /// failed signature check must not be is quiet. Play is unaffected either way: nothing here
    /// touches the installed build.
    ///
    /// Its <see cref="UnsignableFeedException"/> subclass IS caught, because "this feed has no
    /// signature to check" is a reason to try the next feed, not to stop.</summary>
    public async Task<(ReleaseManifest? Manifest, string Detail)> FetchLatestAsync(CancellationToken ct)
    {
        var notes = new List<string>();
        foreach (var feed in feeds)
        {
            try
            {
                var m = await feed.FetchLatestAsync(ct);
                if (m is not null)
                    return (m, $"via {feed.Name}");
                notes.Add($"{feed.Name}: no release found");
            }
            catch (UnsignableFeedException ex)
            {
                notes.Add($"{feed.Name}: {ex.Message}");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                notes.Add($"{feed.Name}: timed out");
            }
            catch (HttpRequestException ex)
            {
                notes.Add($"{feed.Name}: {ex.Message}");
            }
        }
        return (null, string.Join("; ", notes));
    }
}
