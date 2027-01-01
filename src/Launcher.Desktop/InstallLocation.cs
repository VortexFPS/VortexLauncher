namespace Launcher.Desktop;

/// <summary>Whether the launcher is running from somewhere it can update itself.
///
/// The case this exists for is macOS <b>App Translocation</b>. An app that still carries the
/// download quarantine and is opened where it was unpacked (the portable zip, double-clicked in
/// Downloads) is not run from there: Gatekeeper copies it to a randomized read-only mount under
/// <c>/private/var/folders/…/AppTranslocation/</c> and runs that. Everything works except replacing
/// the bundle, which is all a Velopack update is — so a translocated launcher would find its update,
/// download it and fail to apply it, every time, with nothing on screen saying why.
///
/// The fix is the player's, and it is one drag: moving the app with Finder clears translocation.
/// The <c>.pkg</c> the website links installs into /Applications and never hits this; it is here
/// for the portable zip and for anyone who copies the app somewhere by hand.
///
/// A path test rather than <c>SecTranslocateIsTranslocatedURL</c>: the path is what that API reads
/// too, it has been stable since translocation shipped (10.12), and a P/Invoke into
/// Security.framework is code nobody here can run outside a Mac. Not a general "is this directory
/// writable" test either: /Applications is not writable by a standard user, and Velopack asks for
/// an admin password to update there, which works.</summary>
public static class InstallLocation
{
    /// <summary>A sentence for the player when self-update cannot work from where the launcher is
    /// running, or null when it can (or when this platform has no such problem).</summary>
    public static string? SelfUpdateBlocker(string? processPath, bool isMacOs)
    {
        if (!isMacOs || string.IsNullOrEmpty(processPath))
            return null;

        if (processPath.Contains("/AppTranslocation/", StringComparison.Ordinal))
            return "macOS is running Vortex Arena from a temporary read-only copy, so the launcher "
                + "can't update itself. Quit it, drag Vortex Arena into your Applications folder in "
                + "Finder, and open it from there.";

        return null;
    }

    public static string? Current =>
        SelfUpdateBlocker(Environment.ProcessPath, OperatingSystem.IsMacOS());
}
