#region

using System.Diagnostics;

#endregion

namespace DemoViewer.NET.Services.LiveSync;

/// <summary>
///     Detects FACEIT and its anti-cheat, which stop Live Sync and Reels from launching CS2. While the FACEIT
///     anti-cheat driver is loaded it refuses to let any process start an executable named <c>cs2.exe</c>
///     (CreateProcess fails with access denied, whatever the path or arguments), so a CSVG launch fails with
///     .NET's generic "target file or working directory doesn't exist" message. Both launch paths check this
///     first and ask the user to quit FACEIT instead.
/// </summary>
public static class FaceitAntiCheat
{
    /// <summary>The blocking-strip copy shown instead of launching CS2.</summary>
    public const string Message =
        "FACEIT is running. Its anti-cheat stops other programs from starting CS2, so DemoViewer can't " +
        "launch it. Quit FACEIT completely (right-click its icon in the system tray, then Exit), then " +
        "select Try again. If this still shows after FACEIT is closed, restart your PC.";

    // faceit = the FACEIT app, faceitclient = the anti-cheat client, faceitservice = the anti-cheat service.
    private static readonly string[] ProcessNames = ["faceit", "faceitclient", "faceitservice"];

    /// <summary>
    ///     True when a FACEIT app or anti-cheat process is running. Windows only (FACEIT has no other client);
    ///     best-effort, so a failed process query reports false and the launch goes ahead as before.
    /// </summary>
    public static bool IsRunning()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            Process[] processes = Process.GetProcesses();
            bool found = false;
            foreach (Process process in processes)
            {
                found |= IsFaceitProcessName(process.ProcessName);
                process.Dispose();
            }

            return found;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
                                       or PlatformNotSupportedException)
        {
            return false;
        }
    }

    /// <summary>Whether <paramref name="processName" /> (no extension, as <see cref="Process.ProcessName" />) is FACEIT's.</summary>
    internal static bool IsFaceitProcessName(string processName) =>
        Array.Exists(ProcessNames, n => string.Equals(n, processName, StringComparison.OrdinalIgnoreCase));
}
