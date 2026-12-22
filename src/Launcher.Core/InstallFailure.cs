namespace Launcher.Core;

/// <summary>What kind of install failure an exception is, for callers that turn one into a code a
/// player or a script acts on.</summary>
public enum InstallFailureKind
{
    /// <summary>Not enough room. Free some up or install somewhere else.</summary>
    DiskFull,

    /// <summary>Another process holds the data root's install lock.</summary>
    InProgress,

    /// <summary>The download's retries are spent on transient failures. Trying again later resumes it.</summary>
    DownloadFailed,

    /// <summary>The server refused the package outright (a 404 or 403): the release moved or was
    /// removed. Retrying the same URL will not help; fetching the feed again might.</summary>
    PackageUnavailable,

    /// <summary>Everything else that is not a bug: a checksum mismatch, a release with no package for
    /// this platform, an archive without the expected root, a local disk or permission error.</summary>
    Failed,
}

public static class InstallFailure
{
    /// <summary>The kind of failure <paramref name="ex"/> is, or null for an exception that means a
    /// bug, which should propagate with its stack trace.
    ///
    /// Order matters: the specific types derive from the general ones below them
    /// (<see cref="InsufficientDiskSpaceException"/> and <see cref="InstallInProgressException"/> from
    /// InvalidOperationException, <see cref="DownloadFailedException"/> from IOException).</summary>
    public static InstallFailureKind? Classify(Exception ex) => ex switch
    {
        InsufficientDiskSpaceException => InstallFailureKind.DiskFull,
        InstallInProgressException => InstallFailureKind.InProgress,
        DownloadFailedException => InstallFailureKind.DownloadFailed,
        HttpRequestException => InstallFailureKind.PackageUnavailable,
        IOException or UnauthorizedAccessException or InvalidOperationException => InstallFailureKind.Failed,
        _ => null,
    };
}
