using System.Net;
using System.Net.Http.Headers;

namespace Launcher.Core;

/// <summary>Seam between the installer and the network — the test suite substitutes a local-copy
/// double so install/swap logic is testable without HTTP.</summary>
public interface IDownloader
{
    /// <summary>Download url → destPath, resuming a partial file if present, then verify sha256.
    /// A missing checksum is a hard error: unverified bits are never handed to the installer
    /// (ADR-0015 invariant #2). On mismatch the file is deleted and the call throws.
    ///
    /// This is also the last link of the release-signature chain (see
    /// <see cref="Signing.ReleaseSigning"/>): the signature covers the manifest, the manifest carries
    /// this checksum, and this check ties it to the bytes on disk. The "no checksum, no install"
    /// rule below is what keeps that chain from having a hole in it, which is why it stays a throw
    /// and never becomes a warning.</summary>
    Task DownloadAsync(string url, string destPath, long expectedSize, string? expectedSha256,
        IProgress<double>? progress, CancellationToken ct);
}

/// <summary>How hard <see cref="DownloadService"/> tries before giving up.</summary>
public sealed record DownloadOptions
{
    /// <summary>Total attempts, the first included. Every retry resumes from the bytes already on
    /// disk, so a retry late in a 1.5 GB download costs only what was lost.</summary>
    public int MaxAttempts { get; init; } = 5;

    /// <summary>How long a body read may go without a single byte before the connection is treated as
    /// dead. <see cref="HttpClient.Timeout"/> does not cover this: with
    /// <see cref="HttpCompletionOption.ResponseHeadersRead"/> it stops at the headers, so a connection
    /// that stalls mid-body would otherwise hold the progress bar still until the player gave up.</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Wait before retry n (1-based). Exponential, capped: 2, 4, 8, 16 s.</summary>
    public Func<int, TimeSpan> Backoff { get; init; } =
        n => TimeSpan.FromSeconds(Math.Min(16, Math.Pow(2, n)));

    /// <summary>Seam for tests, so the backoff does not cost wall-clock time.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    public static DownloadOptions Default { get; } = new();
}

/// <summary>A body read that produced nothing for <see cref="DownloadOptions.StallTimeout"/>.</summary>
public sealed class DownloadStalledException(string message) : IOException(message);

/// <summary>The retries for transient failures are spent. What arrived is kept, so the next attempt
/// resumes. A separate type so callers can tell "the connection gave out" from a local disk error,
/// which is an IOException too.</summary>
public sealed class DownloadFailedException(string message, Exception inner) : IOException(message, inner);

public sealed class DownloadService(HttpClient http, DownloadOptions? options = null) : IDownloader
{
    private readonly DownloadOptions _options = options ?? DownloadOptions.Default;

    /// <summary>Retries what a flaky connection does to a large download — resets, timeouts, stalls,
    /// 5xx and 429 — resuming each time. Does not retry what another attempt cannot fix: a 404 or 403
    /// (the release moved or the URL is wrong), or a checksum mismatch on a file that was downloaded
    /// from scratch (the published bytes and the published checksum disagree). A mismatch on a file
    /// that was resumed IS retried once from zero, because the partial file on disk may have come from
    /// some other download under the same name.</summary>
    public async Task DownloadAsync(string url, string destPath, long expectedSize,
        string? expectedSha256, IProgress<double>? progress, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(expectedSha256))
            throw new InvalidOperationException(
                $"no published checksum for {Path.GetFileName(destPath)} — refusing an unverifiable download");

        var restartedFromZero = false;
        for (var attempt = 1; ; attempt++)
        {
            bool resumed;
            try
            {
                resumed = await TransferAsync(url, destPath, expectedSize, progress, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsTransient(ex)
                                       && attempt < _options.MaxAttempts)
            {
                await _options.Delay(_options.Backoff(attempt), ct);
                continue;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsTransient(ex))
            {
                throw new DownloadFailedException(
                    $"download of {Path.GetFileName(destPath)} failed after {attempt} attempts " +
                    $"({ex.Message}). What arrived is kept — try again and it picks up where it stopped.", ex);
            }
            catch (HttpRequestException ex) when (ex.StatusCode is { } status)
            {
                // A 404 or 403: not retried, but the stock "does not indicate success" text tells a
                // player nothing about what to do.
                throw new HttpRequestException(
                    $"the server answered {(int)status} ({status}) for {Path.GetFileName(destPath)} — " +
                    "the release may have moved or been removed; check for updates and try again",
                    ex, status);
            }

            var actual = await ChecksumFile.Sha256OfFileAsync(destPath, ct);
            if (actual.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
                return;

            await IoRetry.RunAsync(() => { if (File.Exists(destPath)) File.Delete(destPath); }, ct);
            if (resumed && !restartedFromZero)
            {
                restartedFromZero = true; // the partial file was the suspect; one clean run settles it
                continue;
            }
            var expectedShort = expectedSha256.Length > 12 ? expectedSha256[..12] + "…" : expectedSha256;
            var actualShort = actual.Length > 12 ? actual[..12] + "…" : actual;
            throw new InvalidOperationException(
                $"checksum mismatch for {Path.GetFileName(destPath)} " +
                $"(expected {expectedShort}, got {actualShort}) — download discarded, try again");
        }
    }

    /// <summary>One HTTP request: fetch whatever is missing from destPath onto its end. Returns
    /// whether any of the file predates this request, which is what makes a checksum mismatch worth
    /// one clean retry. False when the server ignored the Range and the file was rewritten from zero:
    /// those bytes are all the server's, so another full download would get the same ones.</summary>
    private async Task<bool> TransferAsync(string url, string destPath, long expectedSize,
        IProgress<double>? progress, CancellationToken ct)
    {
        var have = File.Exists(destPath) ? new FileInfo(destPath).Length : 0;
        if (have > expectedSize && expectedSize > 0)
        {
            await IoRetry.RunAsync(() => { if (File.Exists(destPath)) File.Delete(destPath); }, ct); // stale junk from some other release — start over
            have = 0;
        }
        if (expectedSize > 0 && have == expectedSize)
            return true; // complete already; the checksum decides whether it is the right file

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (have > 0)
            req.Headers.Range = new RangeHeaderValue(have, null);

        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (have > 0 && resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            // The partial file is at or past the end of what the server has (only possible with no
            // expected size). Drop it; the retry starts clean.
            await IoRetry.RunAsync(() => { if (File.Exists(destPath)) File.Delete(destPath); }, ct);
            throw new HttpRequestException("server rejected the resume offset", null, resp.StatusCode);
        }
        if (have > 0 && resp.StatusCode != HttpStatusCode.PartialContent)
            have = 0; // server ignored the Range — restart from scratch
        else if (have > 0 && resp.StatusCode == HttpStatusCode.PartialContent
                 && resp.Content.Headers.ContentRange is { HasRange: true } contentRange
                 && contentRange.From != have)
        {
            if (contentRange.From == 0)
                have = 0; // proxy/server returned from byte 0 despite 206 — overwrite cleanly from start
            else
                throw new IOException(
                    $"server returned Content-Range starting at {contentRange.From} instead of requested offset {have}");
        }
        resp.EnsureSuccessStatusCode();

        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
        await using var fs = LocalWrite(destPath, () => new FileStream(destPath,
            have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None,
            bufferSize: 1 << 20, useAsync: true));
        await using var body = await resp.Content.ReadAsStreamAsync(ct);

        var buf = new byte[1 << 16];
        long total = have;
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        while (true)
        {
            stall.CancelAfter(_options.StallTimeout);
            int n;
            try
            {
                n = await body.ReadAsync(buf, stall.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new DownloadStalledException(
                    $"no data for {_options.StallTimeout.TotalSeconds:0} s");
            }
            if (n == 0)
                break;

            try
            {
                await fs.WriteAsync(buf.AsMemory(0, n), ct);
            }
            catch (IOException ex)
            {
                throw LocalWriteFailed(destPath, ex);
            }
            total += n;
            if (expectedSize > 0)
                progress?.Report(Math.Min(1.0, (double)total / expectedSize));
        }

        // A connection closed cleanly before the end is still a short file. Retry rather than hand a
        // truncated archive to the checksum, which would discard everything that did arrive.
        if (expectedSize > 0 && total < expectedSize)
            throw new IOException($"connection closed at {total} of {expectedSize} bytes");
        return have > 0;
    }

    /// <summary>Local disk errors — full disk, the file held by another install — are IOExceptions
    /// too, and retrying them five times with backoff only delays the message. They come out of here
    /// as InvalidOperationException, which <see cref="IsTransient"/> does not retry.</summary>
    private static T LocalWrite<T>(string path, Func<T> open)
    {
        try { return open(); }
        catch (IOException ex) { throw LocalWriteFailed(path, ex); }
    }

    private static InvalidOperationException LocalWriteFailed(string path, IOException ex) =>
        new($"couldn't write {Path.GetFileName(path)} to {Path.GetDirectoryName(path)}: {ex.Message}", ex);

    private static bool IsTransient(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: { } status } => (int)status >= 500
            || status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            || status == HttpStatusCode.RequestedRangeNotSatisfiable,
        HttpRequestException => true, // no status: DNS, refused, reset
        IOException => true,          // includes DownloadStalledException and a short read
        OperationCanceledException => true, // HttpClient.Timeout on the headers
        _ => false,
    };
}
