#region

using CS2DemoKit.Parser;
using DemoViewer.NET.Configuration;
using DemoViewer.NET.Diagnostics;
using DemoViewer.NET.Playback2D.Pipeline.Benchmarking;

#endregion

namespace DemoViewer.NET.AppTests;

/// <summary>
///     The profiling settings drive the same process-wide switches the environment variables do, and only
///     a change to a setting moves a switch. Both switches are static, hence not in parallel.
/// </summary>
[NotInParallel]
public class ProfilingSwitchesTests
{
    [Test]
    public async Task TheSettings_TurnBothSwitchesOnAndOff()
    {
        if (ProfilingSwitches.EnvironmentRequested)
        {
            Skip.Test("a profiling environment variable forces both switches on");
        }

        bool wasEnabled = Profiling.Enabled;
        try
        {
            ProfilingSwitches.ResetForTest();
            DiagnosticsSettings settings = new() { EnableProfiling = true, CapturePlayback2D = true };

            ProfilingSwitches.Apply(settings);
            await Assert.That(Profiling.Enabled).IsTrue();
            await Assert.That(PlaybackProfiling.Current).IsNotNull();

            settings.EnableProfiling = false;
            settings.CapturePlayback2D = false;
            ProfilingSwitches.Apply(settings);
            await Assert.That(Profiling.Enabled).IsFalse();
            await Assert.That(PlaybackProfiling.Current).IsNull();
        }
        finally
        {
            Restore(wasEnabled);
        }
    }

    /// <summary>
    ///     The Diagnostics tab arms the same switches for one capture. Saving any unrelated setting raises
    ///     a change too, and must not switch them back off.
    /// </summary>
    [Test]
    public async Task AnUnrelatedSettingsChange_LeavesARuntimeToggleAlone()
    {
        if (ProfilingSwitches.EnvironmentRequested)
        {
            Skip.Test("a profiling environment variable forces both switches on");
        }

        bool wasEnabled = Profiling.Enabled;
        try
        {
            ProfilingSwitches.ResetForTest();
            DiagnosticsSettings settings = new();
            ProfilingSwitches.Apply(settings);

            Profiling.Enabled = true;
            LivePlaybackCapture armed = PlaybackProfiling.Start();

            settings.MaxLogRows = 1234;
            ProfilingSwitches.Apply(settings);

            await Assert.That(Profiling.Enabled).IsTrue();
            await Assert.That(PlaybackProfiling.Current).IsSameReferenceAs(armed);
        }
        finally
        {
            Restore(wasEnabled);
        }
    }

    [Test]
    public async Task TurningCaptureOn_KeepsACaptureAlreadyRunning()
    {
        if (ProfilingSwitches.EnvironmentRequested)
        {
            Skip.Test("a profiling environment variable forces both switches on");
        }

        bool wasEnabled = Profiling.Enabled;
        try
        {
            ProfilingSwitches.ResetForTest();
            ProfilingSwitches.Apply(new DiagnosticsSettings());
            LivePlaybackCapture armed = PlaybackProfiling.Start();

            ProfilingSwitches.Apply(new DiagnosticsSettings { CapturePlayback2D = true });

            await Assert.That(PlaybackProfiling.Current).IsSameReferenceAs(armed);
        }
        finally
        {
            Restore(wasEnabled);
        }
    }

    private static void Restore(bool wasEnabled)
    {
        PlaybackProfiling.Stop();
        Profiling.Enabled = wasEnabled;
        ProfilingSwitches.ResetForTest();
    }
}
