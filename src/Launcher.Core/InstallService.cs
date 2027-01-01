using System.Text.Json;
using System.Text.Json.Serialization;

namespace Launcher.Core;

/// <summary>What's installed right now — persisted as game/current.json. <see cref="Root"/> is
/// the zip's internal top dir (the game dir is versions/&lt;<see cref="Dir"/>&gt;/&lt;Root&gt;); a
/// "core" <see cref="Layout"/> install launches with --data pointing into the shared asset store.
///
/// <see cref="BuildId"/> and <see cref="DirName"/> are null in every marker written before source
/// builds existed, and null means "the same as Version" because that is what a release build's id and
/// directory name are. They exist because a source build breaks that identity: its id is
/// `source:&lt;preset&gt;:&lt;ref&gt;@&lt;sha7&gt;`, its directory is a flattened form of that, and its
/// version is the sha alone. A marker that recorded only the version pointed at versions/&lt;sha7&gt;,
/// which does not exist, so pinning a source build wrote a file that resolved to nothing and the
/// launcher reported nothing installed.</summary>
public sealed record InstalledState(
    string Version, string Layout, string PlatformKey, string Root, string? AssetsVersion,
    string? BuildId = null, string? DirName = null)
{
    /// <summary>Normalized once, here, so no consumer has to know the old spelling existed. The
    /// primary constructor is also the JSON deserialization path, so a current.json written before
    /// the rename comes back out reading "complete".</summary>
    public string Layout { get; init; } = NormalizeLayout(Layout);

    /// <summary>Binary + runtime + all game data in one download. Was <c>"fat"</c>, which was jargon
    /// and reached the player: the launcher renders this value straight into the INSTALLED box.</summary>
    public const string LayoutComplete = "complete";

    public const string LayoutCore = "core";

    /// <summary>What <see cref="LayoutComplete"/> used to be called. Still read, never written:
    /// every current.json on disk before this rename carries it, and a marker the launcher cannot
    /// read is an install it reports as missing while the files sit right there. Route reads through
    /// <see cref="NormalizeLayout"/> rather than comparing against this.</summary>
    public const string LayoutFat = "fat";

    /// <summary>Collapses the old spelling onto the new one. Anything unrecognised is returned
    /// unchanged rather than forced to a default — the value is descriptive, a marker written by a
    /// newer launcher may use a layout this one predates, and guessing "complete" for it would send
    /// the game launcher looking for assets beside the binary that are not there.</summary>
    public static string NormalizeLayout(string? layout) =>
        string.Equals(layout, LayoutFat, StringComparison.OrdinalIgnoreCase)
            ? LayoutComplete
            : layout ?? LayoutComplete;

    // Both are derived views, not stored facts. Serializing them would put four fields in current.json
    // where two are authoritative, and the next reader would have to work out which pair to trust.

    /// <summary>The build-store id this marker pins, for comparing against <c>BuildRecord.Id</c>.</summary>
    [JsonIgnore]
    public string Id => BuildId ?? Version;

    /// <summary>The directory under versions/ this marker points at.</summary>
    [JsonIgnore]
    public string Dir => DirName ?? Version;

    /// <summary>True when this active install came from a local source build rather than a published release.</summary>
    [JsonIgnore]
    public bool IsSourceBuild => BuildId?.StartsWith("source:", StringComparison.Ordinal) == true;
}

/// <summary>Game-install lifecycle (ADR-0015 §3/§6): download → verify → extract to staging →
/// move into versions/ → flip current.json. Previous version is retained for rollback.</summary>
public sealed class InstallService(LauncherPaths paths, IDownloader downloader,
    BuildStore? builds = null, IArchiveExtractor? extractor = null,
    Func<string, long?>? freeSpace = null)
{
    /// <summary>Free bytes at a path, or null for unknown. A seam so the disk-space refusal is
    /// testable without filling a disk.</summary>
    private readonly Func<string, long?> _freeSpace = freeSpace ?? DiskSpace.AvailableBytes;

    /// <summary>Headroom on top of what the archives need: current.json, builds.json, the OS
    /// itself. Running a disk to its last byte breaks more than the install.</summary>
    public const long FreeSpaceMargin = 200_000_000;

    /// <summary>Side-by-side builds, pin and GC. Defaulted rather than required so the existing
    /// two-argument construction keeps working.</summary>
    public BuildStore Builds { get; } = builds ?? new BuildStore(paths);

    /// <summary>Managed on Windows/Linux, ditto on macOS — the macOS package is an .app bundle whose
    /// symlinks the managed extractor silently drops. Injectable, like the downloader, so the macOS
    /// decision is testable on a machine that isn't a Mac.</summary>
    private readonly IArchiveExtractor _extractor = extractor ?? ArchiveExtractor.ForCurrentPlatform();

    public InstalledState? LoadCurrent()
    {
        try
        {
            if (!File.Exists(paths.CurrentJsonPath))
                return null;
            var state = JsonSerializer.Deserialize<InstalledState>(
                File.ReadAllText(paths.CurrentJsonPath), ReleaseManifest.JsonOptions);
            if (state is null)
                return null;
            var gameDir = GameDirOf(state);
            if (!Directory.Exists(gameDir))
                return null;
            // Trust the marker only if the install is intact: when files exist in the game dir, at
            // least one expected executable must be present (catches corrupt/partial directories while
            // staying compatible with minimal empty-directory fixtures).
            if (Directory.EnumerateFileSystemEntries(gameDir).Any() && !HasExecutable(state))
                return null;
            return state;
        }
        catch (JsonException)
        {
            return null; // corrupt marker = not installed; the next install rewrites it
        }
    }

    /// <summary>True when at least one expected game executable for <paramref name="state"/>'s
    /// platform exists inside <see cref="GameDirOf"/>.</summary>
    public bool HasExecutable(InstalledState state)
    {
        var gameDir = GameDirOf(state);
        if (!Directory.Exists(gameDir))
            return false;
        try
        {
            return PlatformKey.ExecutableCandidates(state.PlatformKey)
                .Any(rel => File.Exists(Path.Combine(gameDir, rel)));
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public string GameDirOf(InstalledState s) => Path.Combine(paths.VersionsDir, s.Dir, s.Root);

    public string? AssetsDataDirOf(InstalledState s) => s.AssetsVersion is null
        ? null
        : Path.Combine(paths.AssetStoreDir, s.AssetsVersion, "assets", "data");

    /// <summary>Download, verify, extract and flip — the whole thing, for callers that have already
    /// decided (the CLI, and the UI's fully-automatic mode).</summary>
    public async Task<InstalledState> InstallAsync(ReleaseManifest manifest, string platformKey,
        bool preferCore, IProgress<(string Phase, double Fraction)>? progress, CancellationToken ct) =>
        Apply(await StageAsync(manifest, platformKey, preferCore, progress, ct));

    /// <summary>Everything except going live: the new build ends up in versions/ beside the old one
    /// and current.json still points at what the player has been playing.
    ///
    /// The split is what makes "download it now, switch when you say so" possible, and it is free
    /// because the install was already built this way — the ADR-0015 invariant is verify-before-swap,
    /// so all the expensive, failure-prone work (download, checksum, extract) already happened
    /// out-of-tree with one <c>Directory.Move</c> between it and live. Staging just stops before the
    /// three cheap lines that flip the marker.
    ///
    /// A staged build that is never applied is not lost disk: <c>BuildStore.List()</c> adopts
    /// directories under versions/ with no entry in builds.json, so it shows up in
    /// <c>vortex builds list</c> and is collectable like any other.</summary>
    public async Task<InstalledState> StageAsync(ReleaseManifest manifest, string platformKey,
        bool preferCore, IProgress<(string Phase, double Fraction)>? progress, CancellationToken ct)
    {
        var plat = manifest.PlatformFor(platformKey)
            ?? throw new InvalidOperationException(
                $"release {manifest.Tag} has no {platformKey} package (its build job may have failed)");

        // Core needs the assets pack in the manifest; otherwise fall back to the complete bundle.
        ManifestFile file;
        string layout;
        if (preferCore && plat.Core is not null && manifest.Assets is not null)
            (file, layout) = (plat.Core, InstalledState.LayoutCore);
        else if (plat.Bundle is not null)
            (file, layout) = (plat.Bundle, InstalledState.LayoutComplete);
        else if (plat.Core is not null && manifest.Assets is not null)
            (file, layout) = (plat.Core, InstalledState.LayoutCore);
        else
            throw new InvalidOperationException($"release {manifest.Tag} has no usable {platformKey} package");

        paths.EnsureCreated();
        using var installLock = InstallLock.Acquire(paths);

        var needAssets = layout == InstalledState.LayoutCore && !AssetsInStore(manifest.Assets!);
        SweepStaging(keep: needAssets ? [file.Name, manifest.Assets!.Name] : [file.Name]);
        EnsureRoomToDownload(manifest.Version,
            needAssets ? [file, AsFile(manifest.Assets!)] : [file]);

        string? assetsVersion = null;
        if (layout == InstalledState.LayoutCore)
        {
            assetsVersion = manifest.Assets!.Version;
            await EnsureAssetsAsync(manifest.Assets, progress, ct);
        }

        var zipPath = Path.Combine(paths.StagingDir, file.Name);
        await downloader.DownloadAsync(file.Url, zipPath, file.Size, file.Sha256,
            new Progress<double>(f => progress?.Report(("Downloading", f))), ct);

        progress?.Report(("Extracting", 0));
        EnsureRoomToExtract(manifest.Version, zipPath);
        var extractDir = Path.Combine(paths.StagingDir, "extract-" + manifest.Version);
        if (Directory.Exists(extractDir))
            await IoRetry.RunAsync(() => Directory.Delete(extractDir, recursive: true), ct);
        await _extractor.ExtractAsync(zipPath, extractDir, ct);

        var root = file.Root ?? FindSingleRootDir(extractDir);
        if (!Directory.Exists(Path.Combine(extractDir, root)))
            throw new InvalidOperationException(
                $"{file.Name} did not contain the expected '{root}/' top-level directory");

        // The swap: everything above verified out-of-tree; rename existing live dir aside to .old-<guid>,
        // move replacement in, then remove the backup (restoring .old on failure). Retried because on
        // Windows a just-extracted tree is routinely held for a moment by Defender or the indexer.
        progress?.Report(("Installing", 0));
        var versionDir = Path.Combine(paths.VersionsDir, manifest.Version);
        await IoRetry.ReplaceDirectoryAsync(extractDir, versionDir, ct);
        await IoRetry.RunAsync(() => { if (File.Exists(zipPath)) File.Delete(zipPath); }, ct);

        return new InstalledState(manifest.Version, layout, platformKey, root, assetsVersion);
    }

    private bool AssetsInStore(ManifestAssets assets) =>
        Directory.Exists(Path.Combine(paths.AssetStoreDir, assets.Version, "assets", "data"));

    private static ManifestFile AsFile(ManifestAssets a) => new(a.Name, null, a.Size, a.Sha256, a.Url);

    /// <summary>Delete what earlier installs left in staging: partial downloads of releases that are no
    /// longer the target, extract dirs from failed or interrupted runs, and half-extracted asset packs.
    /// The partial downloads this install is about to resume are kept — that is what makes resume work
    /// across launcher restarts. Runs under the install lock, so it cannot pull files out from under
    /// another install. Failures are ignored: a leftover costs disk, not correctness.</summary>
    private void SweepStaging(IReadOnlyCollection<string> keep)
    {
        foreach (var entry in new DirectoryInfo(paths.StagingDir).EnumerateFileSystemInfos())
        {
            if (keep.Contains(entry.Name))
                continue;
            TryDelete(entry);
        }
        foreach (var dir in new DirectoryInfo(paths.AssetStoreDir).EnumerateDirectories("*.staging"))
            TryDelete(dir);
        foreach (var dir in new DirectoryInfo(paths.AssetStoreDir).EnumerateDirectories("*.old-*"))
            TryDelete(dir);
        foreach (var dir in new DirectoryInfo(paths.VersionsDir).EnumerateDirectories("*.old-*"))
            TryDelete(dir);
    }

    private static void TryDelete(FileSystemInfo entry)
    {
        try
        {
            if (entry is DirectoryInfo d)
                d.Delete(recursive: true);
            else
                entry.Delete();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Refuse up front, before a byte is fetched, when the archives plus their extracted
    /// contents cannot fit. Extracted size is estimated as the archive size, a floor: the game data is
    /// mostly pre-compressed pk3s, and <see cref="EnsureRoomToExtract"/> checks the exact figure once
    /// the archive is here. Bytes already sitting in staging from an earlier attempt are credited.</summary>
    private void EnsureRoomToDownload(string version, IReadOnlyList<ManifestFile> files)
    {
        long need = FreeSpaceMargin;
        foreach (var f in files)
        {
            var partial = Path.Combine(paths.StagingDir, f.Name);
            var have = File.Exists(partial) ? new FileInfo(partial).Length : 0;
            need += Math.Max(0, f.Size - have) + f.Size;
        }
        RequireFree(version, need);
    }

    /// <summary>The exact check, from the archive's own index, before extracting. A full disk halfway
    /// through extraction leaves a partial tree and a raw "no space left on device".</summary>
    private void EnsureRoomToExtract(string version, string zipPath)
    {
        long uncompressed;
        try
        {
            using var zip = System.IO.Compression.ZipFile.OpenRead(zipPath);
            uncompressed = zip.Entries.Sum(e => e.Length);
        }
        catch (InvalidDataException)
        {
            return; // not readable as a zip here; the extractor will say so in its own words
        }
        RequireFree(version, uncompressed + FreeSpaceMargin);
    }

    private void RequireFree(string version, long need)
    {
        if (_freeSpace(paths.Root) is not { } free || free >= need)
            return;
        throw new InsufficientDiskSpaceException(
            $"Not enough disk space to install {version}: it needs about {DiskSpace.Format(need)} free " +
            $"in {paths.Root}, and {DiskSpace.Format(free)} is available. Free up some space, or install " +
            "somewhere else (Settings → Folders in the launcher, --data-root for vortex).");
    }

    /// <summary>Make a staged build the one that launches. This is the only step in an install that
    /// changes what pressing Play does, and it is three file operations — which is why it is safe to
    /// hold back until the player agrees to it.
    ///
    /// Registering with the build store happens here rather than at stage time so that GC's
    /// <c>protectedId</c> and the store's idea of the current build change together; a build the
    /// player declined to switch to is still adopted by <c>BuildStore.List()</c> from its
    /// directory.</summary>
    public InstalledState Apply(InstalledState staged)
    {
        // Under the lock because GC below deletes build directories, which must not happen while
        // another process is moving one into place.
        using var installLock = InstallLock.Acquire(paths);
        SaveCurrent(staged);
        Builds.Register(BuildRecord.ForRelease(staged, DateTimeOffset.UtcNow));
        Builds.Gc(protectedId: staged.Id);
        return staged;
    }

    /// <summary>Whether a staged build is still on disk, for a launcher that staged it in an earlier
    /// session and wants to offer the swap without re-downloading.</summary>
    public bool IsStaged(InstalledState staged) => Directory.Exists(GameDirOf(staged));

    /// <summary>Ensure the content-addressed asset pack is in the shared store (core layout).
    /// Store hit = zero bytes downloaded — the whole point of the split payload (ADR-0015 §4).</summary>
    private async Task EnsureAssetsAsync(ManifestAssets assets,
        IProgress<(string Phase, double Fraction)>? progress, CancellationToken ct)
    {
        var storeDir = Path.Combine(paths.AssetStoreDir, assets.Version);
        if (Directory.Exists(Path.Combine(storeDir, "assets", "data")))
            return;

        var zipPath = Path.Combine(paths.StagingDir, assets.Name);
        await downloader.DownloadAsync(assets.Url, zipPath, assets.Size, assets.Sha256,
            new Progress<double>(f => progress?.Report(("Downloading game data", f))), ct);

        progress?.Report(("Extracting game data", 0));
        var tmp = storeDir + ".staging";
        if (Directory.Exists(tmp))
            Directory.Delete(tmp, recursive: true);
        EnsureRoomToExtract("the game data", zipPath);
        await _extractor.ExtractAsync(zipPath, tmp, ct);
        Directory.CreateDirectory(paths.AssetStoreDir);
        await IoRetry.ReplaceDirectoryAsync(tmp, storeDir, ct);
        await IoRetry.RunAsync(() => { if (File.Exists(zipPath)) File.Delete(zipPath); }, ct);
    }

    /// <summary>Point current.json at an already-installed build without downloading anything. This is
    /// rollback: the previous build is still on disk precisely so that this is a file write and not a
    /// reinstall.</summary>
    public InstalledState Pin(BuildRecord build)
    {
        // Under the lock for the same reason as Apply: it rewrites current.json, which an install
        // running beside it is about to flip.
        using var installLock = InstallLock.Acquire(paths);
        if (!Directory.Exists(Builds.GameDirOf(build)))
            throw new InvalidOperationException(
                $"build {build.Id} is recorded but its directory is gone; reinstall it");

        // Id and DirName are carried across rather than derived from Version, because for a source
        // build the three are different strings and only the version is ambiguous: two presets built
        // from one sha share it.
        var state = new InstalledState(
            build.Version, build.Layout, build.PlatformKey, build.Root, build.AssetsVersion,
            build.Id, build.DirName);
        SaveCurrent(state);
        return state;
    }

    private void SaveCurrent(InstalledState state)
    {
        // temp + move so a crash mid-write can't leave a torn current.json
        var tmp = paths.CurrentJsonPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(state, ReleaseManifest.JsonOptions));
            File.Move(tmp, paths.CurrentJsonPath, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch (IOException) { }
            throw;
        }
    }

    private static string FindSingleRootDir(string extractDir)
    {
        var entries = Directory.GetFileSystemEntries(extractDir);
        return entries.Length == 1 && Directory.Exists(entries[0])
            ? Path.GetFileName(entries[0])!
            : throw new InvalidOperationException(
                "zip has no single top-level directory and the manifest carried no 'root'");
    }
}
