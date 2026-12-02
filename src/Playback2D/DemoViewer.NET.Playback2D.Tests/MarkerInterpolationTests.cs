#region

using DemoViewer.NET.Playback2D;

#endregion

namespace DemoViewer.NET.Playback2DTests;

/// <summary>
///     <see cref="MarkerSmoothing.Interpolate" />, the live viewport's model: the sampled path drawn a
///     couple of ticks behind the newest sample on a clock that runs at the measured sample rate.
///     <para>
///         The feed these tests simulate is the app's: a 64-tick demo stepped by a timer that fires
///         every ~16 ms with a ~31 ms gap on one fire in seven (measured on Windows), catching up to the
///         clock on each fire, and the newest tick picked up by a 144 Hz render.
///     </para>
/// </summary>
public class MarkerInterpolationTests
{
    private const int TickRate = 64;
    private const double RenderDt = 1.0 / 144;
    private const float UnitsPerTick = 250f / TickRate; // walking speed

    [Test]
    public async Task SteadyWalking_IsDrawnAtASteadySpeed_FromAJitteryFeed()
    {
        double interpolated = SpeedSpread(MarkerSmoothing.Interpolate, out double lagTicks);
        double chased = SpeedSpread(MarkerSmoothing.Exponential, out double chaseLagTicks);
        Console.WriteLine($"speed CV: interpolate {interpolated:F3} (lag {lagTicks:F1} ticks), " +
                          $"chase {chased:F3} (lag {chaseLagTicks:F1} ticks)");

        await Assert.That(interpolated).IsLessThan(0.05);
        await Assert.That(interpolated).IsLessThan(chased / 2);
        await Assert.That(lagTicks).IsLessThan(chaseLagTicks);
    }

    [Test]
    public async Task WhenSamplesStop_TheDotSettlesOnTheNewestSample()
    {
        MarkerSmoother s = new() { Mode = MarkerSmoothing.Interpolate };
        int tick = 0;
        for (int frame = 0; frame < 144; frame++)
        {
            tick = (int)(frame * RenderDt * TickRate);
            s.AdvanceAt([Marker(0, tick * UnitsPerTick, 0f)], RenderDt, false, tick);
        }

        await Assert.That(s.Position(0)!.Value.X).IsLessThan(tick * UnitsPerTick); // trailing while playing

        bool moving = true;
        for (int frame = 0; frame < 72 && moving; frame++)
        {
            moving = s.AdvanceAt([Marker(0, tick * UnitsPerTick, 0f)], RenderDt, false, tick);
        }

        await Assert.That(moving).IsFalse();
        await Assert.That(s.Position(0)!.Value.X).IsEqualTo(tick * UnitsPerTick);
    }

    [Test]
    public async Task SlowSamples_AreNotMistakenForAPause()
    {
        // Samples ~100 ms apart. The old fixed 0.1 s stall threshold read gaps like these as a pause,
        // steered the clock up to the newest sample, then dropped it back a delay when the next one came,
        // so the dot pulsed (CV 0.27 at this rate). The app's slowest speed, 0.25x, samples every ~62 ms
        // and reaches 0.1 s whenever a timer fire runs ~40 ms late.
        double spread = SpeedSpread(MarkerSmoothing.Interpolate, out double lagTicks, 0.15);
        Console.WriteLine($"speed CV at 0.15x: {spread:F3} (lag {lagTicks:F1} ticks)");

        await Assert.That(spread).IsLessThan(0.15);
        await Assert.That(lagTicks).IsGreaterThan(1.5); // still trailing by its delay, not sat on the newest
    }

    [Test]
    public async Task APausedDot_LandsExactlyOnItsSample_AndStopsRedrawing()
    {
        // Samples that straddle zero: interpolating between them with a factor of 1 does not round back to
        // the newest one, so a clock that only ever approached it left the dot a hair short, forever.
        float[] xs = [-40.7f, -20.3f, -0.3f, 0.9f];
        MarkerSmoother s = new() { Mode = MarkerSmoothing.Interpolate };
        for (int tick = 0; tick < xs.Length; tick++)
        {
            s.AdvanceAt([Marker(0, xs[tick], 0f)], RenderDt, false, tick);
            s.AdvanceAt([Marker(0, xs[tick], 0f)], RenderDt, false, tick);
        }

        bool moving = true;
        int frames = 0;
        for (; frames < 288 && moving; frames++)
        {
            moving = s.AdvanceAt([Marker(0, xs[^1], 0f)], RenderDt, false, xs.Length - 1);
        }

        await Assert.That(moving).IsFalse();
        await Assert.That(s.Position(0)!.Value.X).IsEqualTo(xs[^1]);
    }

    [Test]
    public async Task AStillPlayer_StaysPut_WhileAnotherMoves()
    {
        MarkerSmoother s = new() { Mode = MarkerSmoothing.Interpolate };
        for (int tick = 0; tick < 32; tick++)
        {
            s.AdvanceAt([Marker(0, 100f, 0f), Marker(1, tick * UnitsPerTick, 0f)], 1.0 / TickRate, false, tick);
            await Assert.That(s.Position(0)!.Value.X).IsEqualTo(100f);
        }
    }

    [Test]
    public async Task ASeek_ATeleport_AndAFirstAppearance_AllSnap()
    {
        MarkerSmoother s = new() { Mode = MarkerSmoothing.Interpolate };
        for (int tick = 0; tick < 16; tick++)
        {
            s.AdvanceAt([Marker(0, tick * UnitsPerTick, 0f)], 1.0 / TickRate, false, tick);
        }

        s.AdvanceAt([Marker(0, 900f, 0f)], 1.0 / TickRate, true, 5000);
        await Assert.That(s.Position(0)!.Value.X).IsEqualTo(900f);

        s.AdvanceAt([Marker(0, 2000f, 0f)], 1.0 / TickRate, false, 5001); // further than a stride: teleport
        await Assert.That(s.Position(0)!.Value.X).IsEqualTo(2000f);

        s.AdvanceAt([Marker(0, 2000f, 0f), Marker(1, -400f, 0f)], 1.0 / TickRate, false, 5002);
        await Assert.That(s.Position(1)!.Value.X).IsEqualTo(-400f);
    }

    [Test]
    public async Task ADepartedSlot_IsForgotten_SoARejoinSnaps()
    {
        MarkerSmoother s = new() { Mode = MarkerSmoothing.Interpolate };
        s.AdvanceAt([Marker(0, 0f, 0f), Marker(1, 50f, 0f)], 1.0 / TickRate, false, 1);
        s.AdvanceAt([Marker(0, 0f, 0f)], 1.0 / TickRate, false, 2);
        await Assert.That(s.Position(1)).IsNull();

        s.AdvanceAt([Marker(0, 0f, 0f), Marker(1, 90f, 0f)], 1.0 / TickRate, false, 3);
        await Assert.That(s.Position(1)!.Value.X).IsEqualTo(90f);
    }

    [Test]
    public async Task AMoveAtTheSameTick_IsAnEdit_AndGlidesThere()
    {
        // The strat canvas republishes a frame at the same tick with a token moved.
        MarkerSmoother s = new() { Mode = MarkerSmoothing.Interpolate };
        s.AdvanceAt([Marker(0, 200f, 0f)], RenderDt, false, 20);
        bool moving = s.AdvanceAt([Marker(0, 240f, 0f)], RenderDt, false, 20);
        float x = s.Position(0)!.Value.X;

        await Assert.That(moving).IsTrue();
        await Assert.That(x).IsGreaterThan(200f);
        await Assert.That(x).IsLessThan(240f);

        for (int i = 0; i < 144 && moving; i++)
        {
            moving = s.AdvanceAt([Marker(0, 240f, 0f)], RenderDt, false, 20);
        }

        await Assert.That(moving).IsFalse();
        await Assert.That(s.Position(0)!.Value.X).IsEqualTo(240f);
    }

    [Test]
    public async Task TheDefault_IsStillTheChase()
    {
        MarkerSmoother s = new();
        await Assert.That(s.Mode).IsEqualTo(MarkerSmoothing.Exponential);
    }

    // Coefficient of variation of the drawn per-render speed, and the mean lag behind the newest tick
    // the render has seen, over three seconds of steady walking after a one-second warm-up.
    private static double SpeedSpread(MarkerSmoothing mode, out double lagTicks, double speed = 1.0)
    {
        MarkerSmoother s = new() { Mode = mode };
        List<double> speeds = [];
        List<double> lags = [];
        double t = 0, nextFire = 0;
        int fire = 0, deliveredTick = 0;
        float lastDrawn = 0;

        for (int frame = 0; frame < 576; frame++)
        {
            t += RenderDt;
            while (nextFire <= t)
            {
                deliveredTick = (int)Math.Floor(nextFire * TickRate * speed); // the fire catches up to the clock
                nextFire += fire++ % 7 == 6 ? 0.03125 : 0.015625;
            }

            float sampleX = deliveredTick * UnitsPerTick;
            s.AdvanceAt([Marker(0, sampleX, 0f)], RenderDt, false, deliveredTick);
            float drawn = s.Position(0)!.Value.X;
            if (frame >= 144)
            {
                speeds.Add((drawn - lastDrawn) / RenderDt);
                lags.Add((sampleX - drawn) / UnitsPerTick);
            }

            lastDrawn = drawn;
        }

        double mean = speeds.Average();
        double sd = Math.Sqrt(speeds.Average(v => (v - mean) * (v - mean)));
        lagTicks = lags.Average();
        return sd / mean;
    }

    private static PlayerMarker Marker(int slot, float x, float y) =>
        new(slot, 2, x, y, 64f, 0f, RingState.Team, 1.0, "X", true);
}
