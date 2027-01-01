using System.Text;

namespace Launcher.Desktop;

/// <summary>Freedesktop <c>.desktop</c> file helpers shared by the menu entry and the autostart
/// entry, so both quote an Exec line the same (correct) way.</summary>
public static class DesktopEntry
{
    /// <summary>One argument of an <c>Exec=</c> value, quoted per the Desktop Entry spec.
    ///
    /// Two layers: inside the double quotes, <c>"</c> <c>`</c> <c>$</c> and <c>\</c> take a
    /// backslash; then the whole value is a desktop-file string, in which every backslash is doubled
    /// again. <c>%</c> starts a field code anywhere on the line and is written <c>%%</c>. A path is
    /// always quoted, because the common case (a space in a folder name) is exactly what an unquoted
    /// Exec splits into two arguments.</summary>
    public static string QuoteExecArg(string arg)
    {
        var quoted = new StringBuilder("\"");
        foreach (var c in arg)
        {
            switch (c)
            {
                case '"' or '`' or '$':
                    quoted.Append(@"\\").Append(c);
                    break;
                case '\\':
                    quoted.Append(@"\\\\");
                    break;
                case '%':
                    quoted.Append("%%");
                    break;
                default:
                    quoted.Append(c);
                    break;
            }
        }
        return quoted.Append('"').ToString();
    }

    /// <summary>A plain desktop-file string value (Name=, TryExec=, Icon=). Only the backslash and
    /// line breaks are special, and a line break would end the key.</summary>
    public static string EscapeString(string value) => value
        .Replace(@"\", @"\\")
        .Replace("\n", @"\n")
        .Replace("\r", @"\r")
        .Replace("\t", @"\t");

    /// <summary>The inverse of <see cref="EscapeString"/>, plus the spec's <c>\s</c> for a space.
    /// An unknown escape is kept as written.</summary>
    public static string UnescapeString(string value)
    {
        var plain = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] != '\\' || i + 1 == value.Length)
            {
                plain.Append(value[i]);
                continue;
            }
            switch (value[++i])
            {
                case '\\': plain.Append('\\'); break;
                case 's': plain.Append(' '); break;
                case 'n': plain.Append('\n'); break;
                case 'r': plain.Append('\r'); break;
                case 't': plain.Append('\t'); break;
                default: plain.Append('\\').Append(value[i]); break;
            }
        }
        return plain.ToString();
    }
}

/// <summary>A launcher menu entry for the AppImage, written the first time it runs.
///
/// An AppImage is one file the player downloaded; nothing installs it, so on its own it never shows
/// up in the applications menu, and "where did I put that file" becomes how a player gets back to
/// the game. Velopack's AppImage carries a <c>.desktop</c> file but only for an integrator to read,
/// and most desktops have none. So the launcher writes its own, pointing at <c>$APPIMAGE</c> (see
/// <see cref="Autostart.ResolveExecutable"/>) — the file's own path, which a Velopack update
/// rewrites in place and so never moves.
///
/// Written once. A marker in the data root records that it was, and from then on the entry is only
/// ever retargeted: if the player moves the AppImage, the next start from the new place fixes the
/// entry's paths and leaves everything else — a menu editor's <c>NoDisplay=true</c>, extra
/// arguments on the Exec line — alone; if the player deleted the entry, it stays deleted. An entry
/// that exists without the marker (the data root was wiped) is retargeted too, never rewritten.
/// <c>TryExec</c> makes a desktop hide the entry by itself once the AppImage is gone, which is the
/// only "uninstall" an AppImage has.</summary>
public static class LinuxMenuEntry
{
    /// <summary>Also vpk's StartupWMClass and Avalonia's X11 WM_CLASS (the entry assembly name),
    /// which is what lets a dock group the running window under this entry's icon.</summary>
    public const string WmClass = "VortexLauncher";

    private const string FileName = "vortex-arena.desktop";
    private const string IconName = "vortex-arena.png";
    private const string MarkerName = ".menu-entry-written";

    /// <summary>Best-effort, never throws, returns what it did (for the trace log). A launcher that
    /// cannot write a menu entry still installs and plays the game.</summary>
    public static string Ensure()
    {
        if (!OperatingSystem.IsLinux())
            return "not Linux";
        var appDir = Environment.GetEnvironmentVariable("APPDIR");
        var appImage = RunningAppImage(
            Environment.ProcessPath, Environment.GetEnvironmentVariable("APPIMAGE"), appDir);
        if (appImage is null)
            return "not running from an AppImage";

        try
        {
            var dataHome = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.Create); // honours XDG_DATA_HOME
            var entry = Path.Combine(dataHome, "applications", FileName);
            // Beside the launcher's own data and named by absolute path, so it needs no icon theme,
            // no size directory and no icon-cache refresh to show up.
            var root = Launcher.Core.LauncherSettingsStore.DefaultRoot;
            var icon = Path.Combine(root, IconName);
            var marker = Path.Combine(root, MarkerName);

            var markerExists = File.Exists(marker);
            var existing = File.Exists(entry) ? File.ReadAllText(entry) : null;
            var (action, content) = Plan(markerExists, existing, appImage, icon);
            if (action == MenuEntryAction.None && (markerExists || existing is null))
                return "menu entry up to date";

            // The icon lives in the data root, so a wiped data root takes it with it even though
            // the entry survives.
            if (!File.Exists(icon))
                WriteIcon(icon, appDir);
            if (content is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(entry)!);
                File.WriteAllText(entry, content);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
            File.WriteAllText(marker, "");
            return action switch
            {
                MenuEntryAction.Create => $"menu entry written: {entry}",
                MenuEntryAction.Retarget => $"menu entry retargeted to {appImage}",
                _ => "menu entry adopted",
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"couldn't write the menu entry: {ex.Message}";
        }
    }

    /// <summary>The AppImage file this process was started from, or null when it was not started
    /// from one. <c>APPIMAGE</c> alone is not enough: the AppImage runtime's variables are inherited
    /// by every child of an AppImage (an editor's integrated terminal, say), so a tarball or dev
    /// build started from there would otherwise put the OTHER app in the menu as Vortex Arena.</summary>
    public static string? RunningAppImage(string? processPath, string? appImage, string? appDir) =>
        !string.IsNullOrEmpty(appImage) && Autostart.ResolveExecutable(processPath, appImage, appDir) == appImage
            ? appImage
            : null;

    public enum MenuEntryAction { None, Create, Retarget }

    /// <summary>The decision, as a function of what is on disk, so it can be tested without a home
    /// directory. <paramref name="existing"/> is the current entry's text, or null when there is none.</summary>
    public static (MenuEntryAction Action, string? Content) Plan(
        bool alreadyWritten, string? existing, string appImage, string iconPath)
    {
        if (existing is null)
            return alreadyWritten
                ? (MenuEntryAction.None, null) // the player removed it; respect that
                : (MenuEntryAction.Create, Render(appImage, iconPath));

        // An entry is there, ours from before or one that outlived the marker: never rewrite it
        // wholesale, only point it at this file.
        var retargeted = Retarget(existing, appImage);
        return retargeted is null ? (MenuEntryAction.None, null) : (MenuEntryAction.Retarget, retargeted);
    }

    public static string Render(string appImage, string iconPath) => ($"""
        [Desktop Entry]
        Type=Application
        Name=Vortex Arena
        GenericName=Game Launcher
        Comment=Install, update and play Vortex Arena
        Exec={DesktopEntry.QuoteExecArg(appImage)}
        TryExec={DesktopEntry.EscapeString(appImage)}
        Icon={DesktopEntry.EscapeString(iconPath)}
        Terminal=false
        Categories=Game;ActionGame;
        Keywords=vortex;arena;fps;shooter;
        StartupWMClass={WmClass}
        X-Vortex-Managed=true

        """).Replace("\r\n", "\n");

    /// <summary>The entry pointed at <paramref name="appImage"/>, or null when it already is (or
    /// there is nothing to go on).
    ///
    /// <c>TryExec</c> in the <c>[Desktop Entry]</c> group says which file the entry runs today. That
    /// line is replaced, and on the Exec line only the quoted old path is swapped for the new one,
    /// so arguments or an <c>env</c> prefix the player added survive. An Exec line that no longer
    /// contains the old path was rewritten by hand and is left as it is; so is any Exec in a
    /// <c>[Desktop Action …]</c> group.</summary>
    public static string? Retarget(string existing, string appImage)
    {
        var lines = existing.Split('\n');
        int tryExecAt = -1, execAt = -1;
        var inMainGroup = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (line.StartsWith('['))
            {
                inMainGroup = line == "[Desktop Entry]";
                continue;
            }
            if (!inMainGroup)
                continue;
            if (tryExecAt < 0 && line.StartsWith("TryExec=", StringComparison.Ordinal))
                tryExecAt = i;
            else if (execAt < 0 && line.StartsWith("Exec=", StringComparison.Ordinal))
                execAt = i;
        }
        if (tryExecAt < 0)
            return null;

        var oldPath = DesktopEntry.UnescapeString(lines[tryExecAt].TrimEnd('\r')["TryExec=".Length..]);
        if (oldPath == appImage)
            return null;

        var cr = lines[tryExecAt].EndsWith('\r') ? "\r" : "";
        lines[tryExecAt] = "TryExec=" + DesktopEntry.EscapeString(appImage) + cr;
        if (execAt >= 0)
            lines[execAt] = lines[execAt].Replace(
                DesktopEntry.QuoteExecArg(oldPath), DesktopEntry.QuoteExecArg(appImage), StringComparison.Ordinal);
        return string.Join('\n', lines);
    }

    /// <summary>The AppImage's own 512 px icon when it is mounted (<c>$APPDIR/.DirIcon</c>, which
    /// vpk writes from packaging/icons), else the window icon compiled into the launcher.</summary>
    private static void WriteIcon(string path, string? appDir)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var dirIcon = appDir is null ? null : Path.Combine(appDir, ".DirIcon");
        if (dirIcon is not null && File.Exists(dirIcon))
        {
            File.Copy(dirIcon, path, overwrite: true);
            return;
        }

        var loader = new Avalonia.Platform.StandardAssetLoader(typeof(LinuxMenuEntry).Assembly);
        using var source = loader.Open(new Uri("avares://VortexLauncher/Assets/app-icon.png"));
        using var target = File.Create(path);
        source.CopyTo(target);
    }
}
