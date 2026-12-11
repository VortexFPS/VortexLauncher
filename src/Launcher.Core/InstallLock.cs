namespace Launcher.Core;

/// <summary>One install at a time per data root, across processes. The desktop launcher, the
/// <c>vortex</c> CLI and a second launcher window all write the same staging dir, versions/ and
/// current.json; two of them at once could resume each other's partial download, sweep each other's
/// extract dir, or GC the build the other just moved into place.
///
/// An exclusive handle on <c>game/.install.lock</c> (beside, not in, staging, which a finished install
/// leaves empty). The OS releases it when the process dies,
/// so a crashed install never leaves the root locked — which is why it is a held handle and not a
/// marker file whose existence means "locked".</summary>
public sealed class InstallLock : IDisposable
{
    public const string FileName = ".install.lock";

    private readonly FileStream _handle;

    private InstallLock(FileStream handle) => _handle = handle;

    /// <summary>Take the lock or throw saying who probably has it. Does not wait: a second install is
    /// almost always a mistake (two launcher windows, the CLI run beside the app), and blocking it
    /// silently for the twenty minutes the first takes would look like a hang.</summary>
    public static InstallLock Acquire(LauncherPaths paths)
    {
        Directory.CreateDirectory(paths.GameDir);
        var path = Path.Combine(paths.GameDir, FileName);
        try
        {
            return new InstallLock(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None, bufferSize: 1, FileOptions.None));
        }
        catch (IOException ex) when (HeldByAnother(path))
        {
            throw new InstallInProgressException(
                "another install is already running in " + paths.Root +
                " (another launcher window, or the vortex CLI) — wait for it to finish, then try again", ex);
        }
        // Any other IOException (a read-only or full filesystem, a bad path) propagates as itself:
        // telling the player to wait for an install that does not exist would send them nowhere.
    }

    /// <summary>Whether the lock file is held, as opposed to unopenable for some other reason. A
    /// shared, read-only probe fails only while someone holds the exclusive handle: a sharing
    /// violation on Windows, a conflicting flock on Unix (.NET takes LOCK_SH for any share mode but
    /// None). A missing file or a permission problem fails differently, and is not a conflict.</summary>
    internal static bool HeldByAnother(string path)
    {
        try
        {
            using var _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return false;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public void Dispose() => _handle.Dispose();
}

/// <summary>The data root's install lock is held by someone else.</summary>
public sealed class InstallInProgressException(string message, Exception inner)
    : InvalidOperationException(message, inner);
