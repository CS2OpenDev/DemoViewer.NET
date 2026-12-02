#region

using DemoViewer.NET.Playback2D.Pipeline.Benchmarking;

#endregion

namespace DemoViewer.NET.Diagnostics;

/// <summary>
///     The one switch for live 2D playback capture, the playback counterpart of CS2DemoKit's
///     <c>Profiling.Enabled</c>. Off by default. Armed from launch by the
///     <c>Diagnostics.CapturePlayback2D</c> setting or a profiling environment variable (see
///     <see cref="ProfilingSwitches" />), and toggled at runtime from the Diagnostics tab.
///     <para>
///         Producers (the play loop, the 2D view-model, the scene host) read <see cref="Current" /> once
///         per event and do nothing when it is null, so the disarmed cost is one static read.
///     </para>
/// </summary>
internal static class PlaybackProfiling
{
    private static LivePlaybackCapture? s_current =
        ProfilingSwitches.EnvironmentRequested ? new LivePlaybackCapture() : null;

    /// <summary>The armed capture, or null.</summary>
    public static LivePlaybackCapture? Current => Volatile.Read(ref s_current);

    /// <summary>Raised after the capture is armed or disarmed, on the caller's thread.</summary>
    public static event Action? Changed;

    /// <summary>Arms a fresh capture, replacing any armed one.</summary>
    public static LivePlaybackCapture Start()
    {
        LivePlaybackCapture capture = new();
        Volatile.Write(ref s_current, capture);
        Changed?.Invoke();
        return capture;
    }

    /// <summary>Disarms. The last capture stays readable through whoever holds it.</summary>
    public static void Stop()
    {
        Volatile.Write(ref s_current, null);
        Changed?.Invoke();
    }
}
