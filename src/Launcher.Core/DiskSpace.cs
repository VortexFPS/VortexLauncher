namespace Launcher.Core;

/// <summary>Free space where a path lives.</summary>
public static class DiskSpace
{
    /// <summary>Bytes available to this user on the volume holding <paramref name="path"/> (which
    /// need not exist yet), or null when the OS will not say. Null means "unknown", and callers treat
    /// it as permission to go ahead: a check that cannot be made must not block an install.
    ///
    /// On Linux and macOS the volume is the longest mount point that prefixes the path, not
    /// <c>Path.GetPathRoot</c>, which is always "/" there and would report the root filesystem for a
    /// home directory on its own partition. Symlinks are followed first, so a data root linked onto
    /// another partition is measured where its bytes will actually go.</summary>
    public static long? AvailableBytes(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            if (OperatingSystem.IsWindows())
                return new DriveInfo(Path.GetPathRoot(full)!).AvailableFreeSpace;

            full = ResolveLinks(full);
            var mount = DriveInfo.GetDrives()
                .Where(d => d.IsReady && IsUnder(full, d.RootDirectory.FullName))
                .MaxBy(d => d.RootDirectory.FullName.Length);
            return mount?.AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                   or ArgumentException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>An absolute Unix path with each existing component's symlinks followed, close to
    /// realpath(3) but keeping the missing tail as written (the data root need not exist yet). Links
    /// inside a link's own target path are not chased; that is rare enough not to be worth a full
    /// realpath.
    /// <see cref="Path.GetFullPath(string)"/> only normalizes the text, so without this the mount-point
    /// match would measure the filesystem the link sits on, not the one it points to.</summary>
    internal static string ResolveLinks(string fullPath)
    {
        var result = "/";
        foreach (var part in fullPath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var next = Path.Combine(result, part);
            var info = new DirectoryInfo(next);
            // Exists follows the link, so a dangling one counts as missing and stays literal.
            result = info.Exists
                ? info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? next
                : next;
        }
        return result;
    }

    private static bool IsUnder(string path, string mountPoint)
    {
        var root = mountPoint.EndsWith('/') ? mountPoint : mountPoint + "/";
        return path == mountPoint || path.StartsWith(root, StringComparison.Ordinal) || mountPoint == "/";
    }

    /// <summary>"1.4 GB", for messages a player reads.</summary>
    public static string Format(long bytes) => bytes >= 1_000_000_000
        ? $"{bytes / 1e9:0.0} GB"
        : $"{Math.Max(1, bytes / 1_000_000)} MB";
}

/// <summary>Not enough room for an install. A separate type so the UI and CLI can say what to do
/// about it instead of reporting a generic failure.</summary>
public sealed class InsufficientDiskSpaceException(string message) : InvalidOperationException(message);
