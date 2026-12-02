#region

using System.Diagnostics;
using CS2DemoKit.Parser;
using CS2DemoKit.Parser.EntityTracking;
using DemoViewer.NET.Diagnostics;
using DemoViewer.NET.Playback2D.Pipeline.Benchmarking;
using DemoViewer.NET.TestSupport;
using DemoViewer.NET.ViewModels.Playback;

#endregion

namespace DemoViewer.NET.AppTests;

/// <summary>
///     The play loop steps to where the clock says playback should be, not a fixed count per timer fire.
///     A <c>DispatcherTimer</c> asked for 15.6 ms on Windows fires at ~55 Hz, with a ~30 ms gap on about
///     one fire in seven; stepping one frame per fire played at ~87% speed and hitched on every long gap.
///     Driven by a fake clock and <see cref="PlaybackController.PumpTimer" />, so no test here waits.
/// </summary>
[NotInParallel]
[Category("Integration")]
public class PlaybackPacingTests
{
    private const int TickRate = 64;

    private static readonly long TicksPerMs = Stopwatch.Frequency / 1000;

    private static readonly double[] Speeds = [1.0, 0.5, 2.0, 0.25];

    [Test]
    public async Task AJitteryTimer_StillPlaysAtTheTickRate()
    {
        await HeadlessSession.RunOnUi(async () =>
        {
            (PlaybackController c, FakeClock clock, int start) = await Playing();

            // One second of the fire gaps measured on Windows: mostly ~16 ms, every seventh ~31 ms.
            double elapsed = 0;
            for (int i = 0; elapsed < 1000; i++)
            {
                double gap = i % 7 == 6 ? 31.25 : 15.625;
                clock.Advance(gap);
                elapsed += gap;
                c.PumpTimer();
            }

            int played = c.CurrentFrameIndex - start;
            double expected = elapsed / 1000 * TickRate;
            await Assert.That(Math.Abs(played - expected)).IsLessThanOrEqualTo(1.0);
        });
    }

    [Test]
    public async Task ALateFire_CatchesUpInsteadOfLosingTime()
    {
        await HeadlessSession.RunOnUi(async () =>
        {
            (PlaybackController c, FakeClock clock, int start) = await Playing();

            clock.Advance(31.25); // two frames' worth arrives in one fire
            c.PumpTimer();

            await Assert.That(c.CurrentFrameIndex - start).IsEqualTo(2);
        });
    }

    [Test]
    public async Task ALongStall_StepsAtMostTheCap_ThenResumesAtNormalPace()
    {
        await HeadlessSession.RunOnUi(async () =>
        {
            (PlaybackController c, FakeClock clock, int start) = await Playing();

            clock.Advance(2000);
            c.PumpTimer();
            int afterStall = c.CurrentFrameIndex;
            await Assert.That(afterStall - start).IsEqualTo(c.MaxCatchUpFrames);

            // Re-anchored: the next normal fire steps one frame, not the rest of the two seconds.
            clock.Advance(15.625);
            c.PumpTimer();
            await Assert.That(c.CurrentFrameIndex - afterStall).IsEqualTo(1);
        });
    }

    [Test]
    public async Task ASpeedChange_AppliesFromTheChangeOn()
    {
        await HeadlessSession.RunOnUi(async () =>
        {
            (PlaybackController c, FakeClock clock, int start) = await Playing();

            PlayFor(c, clock, 500);
            int atChange = c.CurrentFrameIndex;
            await Assert.That(atChange - start).IsEqualTo(32);

            c.Speed = 2.0;
            PlayFor(c, clock, 250);
            await Assert.That(c.CurrentFrameIndex - atChange).IsEqualTo(32);
        });
    }

    /// <summary>
    ///     Frames per second is linear in Speed. A prior bug paced the timer at TickRate×Speed and also
    ///     stepped ~Speed frames per fire, so it played at TickRate×Speed²: 0.5× at quarter speed, 2× at
    ///     quadruple. Driven through the real loop, so a change that scales by Speed twice fails here.
    /// </summary>
    [Test]
    public async Task PlaybackRate_IsLinearInSpeed()
    {
        await HeadlessSession.RunOnUi(async () =>
        {
            (PlaybackController c, FakeClock clock, _) = await Playing();
            foreach (double speed in Speeds)
            {
                c.Speed = speed;
                int before = c.CurrentFrameIndex;
                PlayFor(c, clock, 1000);
                double expected = TickRate * speed;
                await Assert.That(Math.Abs(c.CurrentFrameIndex - before - expected)).IsLessThanOrEqualTo(1.0);
            }
        });
    }

    /// <summary>With the Diagnostics capture armed, every stepped tick lands on its timeline.</summary>
    [Test]
    public async Task AnArmedCapture_RecordsEveryStep()
    {
        await HeadlessSession.RunOnUi(async () =>
        {
            (PlaybackController c, FakeClock clock, int start) = await Playing();
            LivePlaybackCapture capture = PlaybackProfiling.Start();
            try
            {
                PlayFor(c, clock, 500);
                clock.Advance(2000);
                c.PumpTimer();
            }
            finally
            {
                PlaybackProfiling.Stop();
            }

            LivePlaybackReport report = capture.Snapshot();
            await Assert.That(report.TicksStepped).IsEqualTo(c.CurrentFrameIndex - start);
            await Assert.That(report.CatchUpCapHits).IsEqualTo(1);
            await Assert.That(report.MaxTicksPerStep).IsEqualTo(c.MaxCatchUpFrames);
        });
    }

    // Timer-sized fires, so the catch-up cap never engages.
    private static void PlayFor(PlaybackController c, FakeClock clock, double ms)
    {
        for (double done = 0; done < ms; done += 15.625)
        {
            clock.Advance(15.625);
            c.PumpTimer();
        }
    }

    private static async Task<(PlaybackController, FakeClock, int)> Playing()
    {
        string path = DemoTestHelper.RequireDemo();
        IReadOnlyList<DemoFrame> frames = DemoTestHelper.GetOrParse(path).Frames;

        PlaybackController c = new();
        FakeClock clock = new();
        c.Clock = clock.Now;
        c.LoadDemo(frames, TickRate);
        c.ApplySeek = idx =>
        {
            EntityTracker t = new();
            t.ReplayToIndex(idx, frames);
            c.PublishTracker(t);
        };

        int start = frames.Count / 3;
        c.SeekToFrame(start);
        await Assert.That(c.AuthoritativeTracker?.CurrentFrameIndex).IsEqualTo(start);

        c.Play();
        await Assert.That(c.IsPlaying).IsTrue();
        return (c, clock, start);
    }

    private sealed class FakeClock
    {
        private long _now = 1_000_000;

        public long Now() => _now;

        public void Advance(double ms) => _now += (long)(ms * TicksPerMs);
    }
}
