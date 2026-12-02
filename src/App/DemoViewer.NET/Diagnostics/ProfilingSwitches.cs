#region

using CS2DemoKit.Parser;
using DemoViewer.NET.Configuration;

#endregion

namespace DemoViewer.NET.Diagnostics;

/// <summary>
///     Applies the two profiling settings (<see cref="DiagnosticsSettings.EnableProfiling" /> and
///     <see cref="DiagnosticsSettings.CapturePlayback2D" />) to the switches they stand for, at startup and
///     on every settings change, so profiling can be turned on without an environment variable.
///     <para>
///         <b>The environment still wins.</b> <c>CS2DEMOKIT_PROFILE</c>, the engine's own variable, and
///         <c>DEMOVIEWER_PROFILE</c>, the app's older spelling, both force profiling on for the session,
///         whatever the settings say.
///     </para>
///     <para>
///         <b>Only a change to a setting moves a switch.</b> Every settings write raises a change, and the
///         Diagnostics tab flips the same switches for one capture; re-asserting the stored value on an
///         unrelated write would undo that.
///     </para>
/// </summary>
internal static class ProfilingSwitches
{
    private static bool? s_engine;
    private static bool? s_playback;

    /// <summary>Whether a profiling environment variable is set to 1, true or yes.</summary>
    public static bool EnvironmentRequested { get; } =
        IsTruthy(Environment.GetEnvironmentVariable("CS2DEMOKIT_PROFILE")) ||
        IsTruthy(Environment.GetEnvironmentVariable("DEMOVIEWER_PROFILE"));

    /// <summary>Applies whichever of the two settings changed since the last call. UI thread.</summary>
    /// <param name="settings">The current diagnostics settings.</param>
    public static void Apply(DiagnosticsSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (s_engine != settings.EnableProfiling)
        {
            s_engine = settings.EnableProfiling;
            Profiling.Enabled = settings.EnableProfiling || EnvironmentRequested;
        }

        if (s_playback != settings.CapturePlayback2D)
        {
            s_playback = settings.CapturePlayback2D;
            if (settings.CapturePlayback2D)
            {
                if (PlaybackProfiling.Current is null)
                {
                    PlaybackProfiling.Start();
                }
            }
            else if (!EnvironmentRequested)
            {
                PlaybackProfiling.Stop();
            }
        }
    }

    /// <summary>Forgets what was last applied. Tests only.</summary>
    internal static void ResetForTest()
    {
        s_engine = null;
        s_playback = null;
    }

    private static bool IsTruthy(string? value) =>
        value is not null &&
        (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("yes", StringComparison.OrdinalIgnoreCase));
}
