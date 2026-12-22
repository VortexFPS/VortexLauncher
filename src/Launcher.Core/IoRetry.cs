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
}
