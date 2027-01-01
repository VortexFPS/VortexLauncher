namespace Launcher.Core;

/// <summary>Retry a filesystem step that fails transiently. On Windows, a file that was just written
/// is commonly opened for a moment by Defender, the search indexer or a sync client, and a delete or
/// a directory move in that window fails with a sharing violation or "access denied" that succeeds a
/// second later.</summary>
public static class IoRetry
{
    /// <summary>About five seconds in all before giving up and letting the error through.</summary>
    public static async Task RunAsync(Action op, CancellationToken ct, int attempts = 8,
        Func<int, TimeSpan>? backoff = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        backoff ??= n => TimeSpan.FromMilliseconds(Math.Min(1500, 100 * Math.Pow(2, n - 1)));
        delay ??= Task.Delay;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                op();
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       && attempt < attempts)
            {
                await delay(backoff(attempt), ct);
            }
        }
    }

    /// <summary>Atomically replace <paramref name="destinationDir"/> with <paramref name="sourceDir"/>
    /// by moving any existing destination aside to a sibling <c>.old-&lt;guid&gt;</c> directory first,
    /// moving the replacement in, and deleting the backup afterwards. If the replacement move fails, the
    /// backup is restored so the previous install is never destroyed.</summary>
    internal static async Task ReplaceDirectoryAsync(string sourceDir, string destinationDir, CancellationToken ct)
    {
        var fullDest = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationDir));
        string? backup = null;
        if (Directory.Exists(fullDest))
        {
            backup = fullDest + ".old-" + Guid.NewGuid().ToString("N");
            await RunAsync(() => Directory.Move(fullDest, backup), ct);
        }

        try
        {
            await RunAsync(() => Directory.Move(sourceDir, fullDest), ct);
        }
        catch
        {
            if (backup is not null && Directory.Exists(backup) && !Directory.Exists(fullDest))
            {
                try { await RunAsync(() => Directory.Move(backup, fullDest), CancellationToken.None); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }

        if (backup is not null && Directory.Exists(backup))
        {
            try { await RunAsync(() => Directory.Delete(backup, recursive: true), CancellationToken.None); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Clear read-only attributes on files and directories under <paramref name="dir"/>
    /// (including <paramref name="dir"/> itself) before deleting recursively with retry. Git marks loose
    /// objects read-only and Windows refuses to delete read-only files or directories.</summary>
    internal static async Task DeleteTreeAsync(string dir, CancellationToken ct)
    {
        if (!Directory.Exists(dir))
            return;

        ClearReadOnlyAttributes(dir);
        await RunAsync(() =>
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }, ct);
    }

    internal static void ClearReadOnlyAttributes(string dir)
    {
        if (!Directory.Exists(dir))
            return;

        foreach (var entry in Directory.EnumerateFileSystemEntries(dir, "*", SearchOption.AllDirectories))
        {
            try
            {
                var attrs = File.GetAttributes(entry);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(entry, attrs & ~FileAttributes.ReadOnly);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        try
        {
            var rootAttrs = File.GetAttributes(dir);
            if ((rootAttrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(dir, rootAttrs & ~FileAttributes.ReadOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
