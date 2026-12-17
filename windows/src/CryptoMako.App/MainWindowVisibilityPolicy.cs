namespace CryptoMako.App;

/// <summary>What the main window does when the user clicks X or minimizes it.</summary>
public enum MainWindowCloseAction
{
    /// <summary>Really close (tray "Quit" or app shutdown).</summary>
    Close,
    /// <summary>Cancel the close and minimize to the taskbar; the app keeps running.</summary>
    MinimizeToTaskbar,
    /// <summary>Leave the window as it is (minimized stays minimized on the taskbar).</summary>
    Keep,
}

/// <summary>
/// The main window is never hidden off the taskbar (Guillermo, 1.2.13): X minimizes it to the
/// taskbar instead of hiding it to the tray, and minimizing never hides it either. Only Quit exits.
/// </summary>
public static class MainWindowVisibilityPolicy
{
    public static MainWindowCloseAction OnCloseRequested(bool isQuitting, bool forceClose) =>
        isQuitting || forceClose ? MainWindowCloseAction.Close : MainWindowCloseAction.MinimizeToTaskbar;

    public static MainWindowCloseAction OnMinimized() => MainWindowCloseAction.Keep;

    /// <summary>The window always stays listed in the taskbar and Alt+Tab.</summary>
    public const bool ShownInSwitchers = true;
}

/// <summary>Tray icon asset lookup for unpackaged installs (files next to the exe, never ms-appx).</summary>
public static class TrayIconAssets
{
    /// <summary>Candidate icon files, best first.</summary>
    public static readonly string[] Candidates = { "tray.ico", "AppIcon.ico" };

    /// <summary>First existing .ico under &lt;baseDirectory&gt;\Assets, or null.</summary>
    public static string? ResolveIconPath(string baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory)) return null;
        foreach (var name in Candidates)
        {
            var path = Path.Combine(baseDirectory, "Assets", name);
            if (File.Exists(path)) return path;
        }
        return null;
    }
}

