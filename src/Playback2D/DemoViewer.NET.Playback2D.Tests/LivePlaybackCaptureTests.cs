#region

using System.Diagnostics;
using DemoViewer.NET.Playback2D.Compositing;
using DemoViewer.NET.Playback2D.Pipeline.Benchmarking;

#endregion

namespace DemoViewer.NET.Playback2DTests;

/// <summary>
///     The live 2D playback capture's report: hitch detection, what it charges to a hitch, and the
///     blank-frame counters. Driven by a hand-wound clock, so every duration is exact.
/// </summary>
public class LivePlaybackCaptureTests
{
    private static readonly long TicksPerMs = Stopwatch.Frequency / 1000;
    private static readonly int[] NewestFour = [7, 8, 9, 10];

    [Test]
    public async Task ALongGap_IsAHitch_AndCarriesTheWorkThatRanInsideIt()
    {
        Clock clock = new();
        LivePlaybackCapture capture = new(clock: clock.Read);

        long id = 0;
        for (int i = 0; i < 30; i++)
        {
            Frame(capture, clock, ++id, 7);
        }

        // One stalled frame: 30 ms of decode stepping 3 ticks, then a 5 ms frame build, then the frame.
        long start = clock.Now;
        clock.Ms(30);
        capture.PlayStep(start, 100, 200, 3, 3, false);
        start = clock.Now;
        clock.Ms(5);
        capture.Push(start, 100, 200, 10);
        Frame(capture, clock, ++id, 7);

        LivePlaybackReport report = capture.Snapshot();

        await Assert.That(report.Gaps.Count).IsEqualTo(1);
        LiveGap gap = report.Gaps[0];
        await Assert.That(gap.GapMs).IsEqualTo(42.0).Within(0.01);
        await Assert.That(gap.PlayStepMs).IsEqualTo(30.0).Within(0.01);
        await Assert.That(gap.PushMs).IsEqualTo(5.0).Within(0.01);
        await Assert.That(gap.TicksStepped).IsEqualTo(3);
        await Assert.That(report.RenderInterval.P50Ms).IsEqualTo(7.0).Within(0.01);
        await Assert.That(report.ToText()).Contains("Worst gaps between draws");
    }

    [Test]
    public async Task SteadyFrames_AreNoHitch_EvenAtTwiceTheMedian_UnderTheFloor()
    {
        Clock clock = new();
        LivePlaybackCapture capture = new(clock: clock.Read);

        long id = 0;
        for (int i = 0; i < 30; i++)
        {
            Frame(capture, clock, ++id, 7);
        }

        Frame(capture, clock, ++id, 15); // twice the median, but under the 25 ms floor

        await Assert.That(capture.Snapshot().Gaps.Count).IsEqualTo(0);
    }

    [Test]
    public async Task EveryBlankFrameSuspect_IsCounted()
    {
        Clock clock = new();
        LivePlaybackCapture capture = new(clock: clock.Read);

        capture.Submit(clock.Now, 1, 1, 1, 10, 1, false, false);
        capture.Render(clock.Now, 1, 1, 1, 1, 9, false, false);

        capture.Submit(clock.Now, 2, 2, 2, 0, 1, true, false); // empty frame, markers 10 -> 0
        capture.Submit(clock.Now, 3, 3, 3, 0, 0, false, false); // no panes
        capture.Render(clock.Now, 3, 3, 3, 0, 0, true, false); // no lease
        capture.Render(clock.Now, 3, 3, 3, 1, 0, false, true); // no layer drawn, bitmap fallback

        LivePlaybackReport report = capture.Snapshot();

        await Assert.That(report.EmptyFrameSubmits).IsEqualTo(1);
        await Assert.That(report.NoPaneSubmits).IsEqualTo(1);
        await Assert.That(report.MarkersDroppedToZero).IsEqualTo(1);
        await Assert.That(report.LeaseFailures).IsEqualTo(1);
        await Assert.That(report.EmptyDraws).IsEqualTo(1);
        await Assert.That(report.CpuFallbackDraws).IsEqualTo(1);
        await Assert.That(report.SubmissionsNeverDrawn).IsEqualTo(1); // id 2
    }

    [Test]
    public async Task ADrawOfAnOlderSubmission_IsFlagged()
    {
        Clock clock = new();
        LivePlaybackCapture capture = new(clock: clock.Read);

        capture.Submit(clock.Now, 1, 1, 1, 10, 1, false, false);
        capture.Submit(clock.Now, 2, 2, 2, 10, 1, false, false);
        capture.Submit(clock.Now, 3, 3, 3, 10, 1, false, false);
        capture.Render(clock.Now, 1, 1, 1, 1, 9, false, false);
        capture.Render(clock.Now, 3, 3, 3, 1, 9, false, false);

        LivePlaybackReport report = capture.Snapshot();

        await Assert.That(report.DrawnAfterNewerAdvance).IsEqualTo(1);
        await Assert.That(report.MaxAdvancesAhead).IsEqualTo(2);
    }

    [Test]
    public async Task TheRing_KeepsTheNewestEvents_OldestFirst()
    {
        Clock clock = new();
        LivePlaybackCapture capture = new(4, clock.Read);

        for (int i = 1; i <= 10; i++)
        {
            capture.Push(clock.Now, i, i, 0);
        }

        LivePlaybackReport report = capture.Snapshot();

        await Assert.That(report.Recorded).IsEqualTo(10L);
        await Assert.That(report.Events.Select(e => e.FrameIndex)).IsEquivalentTo(NewestFour);
        await Assert.That(report.ToCsv().Split('\n', StringSplitOptions.RemoveEmptyEntries).Length).IsEqualTo(5);
    }

    // The layer timings are the ScenePerfRecorder's own stopwatch readings, so only the row shape and the
    // sample count are pinned here; the recorder's own tests cover its arithmetic.
    [Test]
    public async Task LayerTimes_AreClosedOncePerDraw()
    {
        Clock clock = new();
        LivePlaybackCapture capture = new(clock: clock.Read);

        for (long id = 1; id <= 3; id++)
        {
            capture.BeginLayer(0, "markers", LayerPhase.Render);
            capture.EndLayer(0, LayerPhase.Render);
            capture.RecordPicture(0, PictureCacheOutcome.Uncached);
            capture.Render(clock.Now, id, 0, 0, 1, 1, false, false);
        }

        LivePlaybackReport report = capture.Snapshot();

        await Assert.That(report.Layers.Layers.Count).IsEqualTo(1);
        PerfRow row = report.Layers.Layers[0];
        await Assert.That(row.Label).IsEqualTo("markers (render)");
        await Assert.That(row.Samples).IsEqualTo(3);
    }

    [Test]
    public async Task Reset_ForgetsEverything()
    {
        Clock clock = new();
        LivePlaybackCapture capture = new(clock: clock.Read);
        Frame(capture, clock, 1, 7);

        capture.Reset();

        LivePlaybackReport report = capture.Snapshot();
        await Assert.That(report.Events.Count).IsEqualTo(0);
        await Assert.That(report.Recorded).IsEqualTo(0L);
        await Assert.That(report.Layers.Layers.Count).IsEqualTo(0);
    }

    /// <summary>The JSON tooling reads: valid, versioned, and carrying the run metadata with its types.</summary>
    [Test]
    public async Task TheJson_IsVersioned_AndKeepsTheRunMetadataTypes()
    {
        Clock clock = new();
        LivePlaybackCapture capture = new(clock: clock.Read);
        long id = 0;
        for (int i = 0; i < 30; i++)
        {
            Frame(capture, clock, ++id, 7);
        }

        Frame(capture, clock, ++id, 60);

        string json = capture.Snapshot().ToJson(new Dictionary<string, object?>
        {
            ["demo"] = "a.dem", ["speed"] = 1.5, ["startTick"] = null, ["seconds"] = 30
        });

        using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(json);
        System.Text.Json.JsonElement root = doc.RootElement;
        await Assert.That(root.GetProperty("schema").GetString()).IsEqualTo("demoviewer.playback2d-capture/1");
        await Assert.That(root.GetProperty("run").GetProperty("speed").GetDouble()).IsEqualTo(1.5);
        await Assert.That(root.GetProperty("run").GetProperty("startTick").ValueKind)
            .IsEqualTo(System.Text.Json.JsonValueKind.Null);
        await Assert.That(root.GetProperty("hitches").GetInt32()).IsEqualTo(1);
        await Assert.That(root.GetProperty("worstGaps")[0].GetProperty("gapMs").GetDouble()).IsEqualTo(60.0);
        await Assert.That(root.GetProperty("timingsMs").GetProperty("drawInterval").GetProperty("p50").GetDouble())
            .IsEqualTo(7.0);
    }

    // A submit then a draw, with the draw starting `ms` after the previous one did.
    private static void Frame(LivePlaybackCapture capture, Clock clock, long id, double ms)
    {
        clock.Ms(ms - 1);
        long start = clock.Now;
        capture.Submit(start, id, (int)id, (int)id, 10, 1, false, false);
        clock.Ms(1);
        start = clock.Now;
        capture.Render(start, id, (int)id, (int)id, 1, 9, false, false);
    }

    private sealed class Clock
    {
        public long Now { get; private set; } = 1_000_000;

        public long Read() => Now;

        public void Ms(double ms) => Now += (long)(ms * TicksPerMs);
    }
}
