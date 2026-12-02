#region

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using DemoViewer.NET.Playback2D.Compositing;

#endregion

namespace DemoViewer.NET.Playback2D.Pipeline.Benchmarking;

/// <summary>What one entry on a <see cref="LivePlaybackCapture" /> timeline measured.</summary>
internal enum LiveEventKind : byte
{
    /// <summary>One play-loop timer fire that stepped the tracker: decode only.</summary>
    PlayStep = 0,

    /// <summary>The 2D view-model's handling of one coalesced Advanced push: the frame build.</summary>
    Push = 1,

    /// <summary>The host's UI-thread advance and submission, inside the render gate.</summary>
    Submit = 2,

    /// <summary>The render-thread draw of one submission, inside the render gate.</summary>
    Render = 3
}

/// <summary>Per-event conditions worth flagging. Combined per event.</summary>
[Flags]
internal enum LiveEventFlags : byte
{
    None = 0,

    /// <summary>PlayStep: the loop fell further behind than its catch-up cap and re-anchored.</summary>
    GaveUp = 1,

    /// <summary>Submit: the host had no frame and submitted <c>Scene2DFrame.Empty</c>.</summary>
    EmptyFrame = 2,

    /// <summary>Submit: a seek, so every marker snapped.</summary>
    Discontinuity = 4,

    /// <summary>Render: the backend handed out no Skia canvas, so nothing was drawn this time.</summary>
    LeaseFailed = 8,

    /// <summary>Render: drawn through the host's WriteableBitmap fallback, on the UI thread.</summary>
    CpuFallback = 16,

    /// <summary>Submit: this advance rebuilt the map's level set.</summary>
    LevelsRebuilt = 32
}

/// <summary>
///     One timeline entry. The meaning of <see cref="A" />, <see cref="B" /> and <see cref="C" /> depends
///     on <see cref="Kind" />:
///     <list type="bullet">
///         <item>PlayStep: A ticks stepped, B ticks the clock said were due.</item>
///         <item>Push: A markers in the built frame.</item>
///         <item>Submit: A markers, B panes.</item>
///         <item>
///             Render: A panes drawn, B layer draws issued, C how many submissions the UI thread had
///             made past this one by the time it was drawn, <see cref="D" /> markers that passed the floor
///             filter and <see cref="E" /> markers that landed inside the pane (both -1 when not counted).
///         </item>
///     </list>
/// </summary>
internal readonly record struct LiveEvent(
    LiveEventKind Kind,
    long Start,
    long End,
    long Id,
    int FrameIndex,
    int Tick,
    int A,
    int B,
    int C,
    LiveEventFlags Flags,
    int Gen0,
    int Gen1,
    int Gen2)
{
    /// <summary>Render: markers that passed the floor filter, or -1 when not counted.</summary>
    public int D { get; init; } = -1;

    /// <summary>Render: markers drawn inside the pane, or -1 when not counted.</summary>
    public int E { get; init; } = -1;
}

/// <summary>
///     Live capture for the on-screen 2D playback: where each frame's time went, across the play loop,
///     the view-model's frame build, the host's advance on the UI thread, and the draw on the render
///     thread.
///     <para>
///         It extends the export and bench profiling rather than replacing it. It is the compositor's
///         <see cref="ISceneProfiler" />, and the per-layer numbers come from the same
///         <see cref="ScenePerfRecorder" />, closed once per render-thread draw. What it adds is a
///         time-ordered event ring: a hitch is one slow frame, and a percentile table cannot say which
///         one or what ran during it. Like the recorder it owns a stopwatch, which is why it lives in
///         this namespace.
///     </para>
///     <para>
///         <b>Thread-safe, unlike the recorder.</b> Events arrive on the UI thread and the render thread.
///         Every call takes one uncontended lock; nothing is allocated per event once the ring exists.
///         Only an armed capture costs anything: hosts read a null field otherwise.
///     </para>
/// </summary>
internal sealed class LivePlaybackCapture : ISceneProfiler
{
    /// <summary>Default ring size: a couple of minutes of playback at a 144 Hz display.</summary>
    public const int DefaultCapacity = 65536;

    private readonly int _capacity;
    private readonly Func<long> _clock;
    private readonly LiveEvent[] _events;
    private readonly Lock _gate = new();
    private readonly ScenePerfRecorder _layers = new();
    private int _count;
    private int _head;
    private long _latestSubmission;

    /// <summary>Creates a capture.</summary>
    /// <param name="capacity">Events kept. Older events are overwritten.</param>
    /// <param name="clock">Stopwatch-tick source. Tests inject one; everything else takes the default.</param>
    public LivePlaybackCapture(int capacity = DefaultCapacity, Func<long>? clock = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _capacity = capacity;
        _events = new LiveEvent[capacity];
        _clock = clock ?? Stopwatch.GetTimestamp;
        StartedAt = _clock();
    }

    /// <summary>When the capture started or was last reset.</summary>
    public long StartedAt { get; private set; }

    /// <summary>Events recorded since the start or the last reset, including any overwritten.</summary>
    public long Recorded { get; private set; }

    /// <inheritdoc />
    public void BeginLayer(int index, string layerId, LayerPhase phase)
    {
        lock (_gate)
        {
            _layers.BeginLayer(index, layerId, phase);
        }
    }

    /// <inheritdoc />
    public void EndLayer(int index, LayerPhase phase)
    {
        lock (_gate)
        {
            _layers.EndLayer(index, phase);
        }
    }

    /// <inheritdoc />
    public void RecordPicture(int index, PictureCacheOutcome outcome)
    {
        lock (_gate)
        {
            _layers.RecordPicture(index, outcome);
        }
    }

    /// <summary>A timestamp for a caller to hand back as an event's start.</summary>
    public long Now() => _clock();

    /// <summary>One play-loop fire that stepped the tracker.</summary>
    /// <param name="start">From <see cref="Now" />, before the first step.</param>
    /// <param name="frameIndex">The frame the loop stepped to.</param>
    /// <param name="tick">That frame's tick.</param>
    /// <param name="stepped">Frames stepped.</param>
    /// <param name="due">Frames the clock said were due.</param>
    /// <param name="gaveUp">Whether the loop hit its catch-up cap and re-anchored.</param>
    public void PlayStep(long start, int frameIndex, int tick, int stepped, long due, bool gaveUp) =>
        Add(new LiveEvent(LiveEventKind.PlayStep, start, Now(), 0, frameIndex, tick, stepped,
            (int)Math.Min(due, int.MaxValue), 0, gaveUp ? LiveEventFlags.GaveUp : LiveEventFlags.None, 0, 0,
            0));

    /// <summary>The view-model handled one Advanced push.</summary>
    /// <param name="start">From <see cref="Now" />, on entry to the handler.</param>
    /// <param name="frameIndex">The pushed frame.</param>
    /// <param name="tick">The pushed tick.</param>
    /// <param name="markers">Markers in the frame it built.</param>
    public void Push(long start, int frameIndex, int tick, int markers) =>
        Add(new LiveEvent(LiveEventKind.Push, start, Now(), 0, frameIndex, tick, markers, 0, 0,
            LiveEventFlags.None, 0, 0, 0));

    /// <summary>The host advanced the scene and built a submission.</summary>
    /// <param name="start">From <see cref="Now" />, before the advance.</param>
    /// <param name="id">The submission id.</param>
    /// <param name="frameIndex">The submitted frame.</param>
    /// <param name="tick">The submitted tick.</param>
    /// <param name="markers">Markers in the submitted frame.</param>
    /// <param name="panes">Panes in the submission.</param>
    /// <param name="emptyFrame">Whether the host had no frame and submitted the empty one.</param>
    /// <param name="discontinuity">Whether the submission was a seek.</param>
    /// <param name="levelsRebuilt">Whether this advance rebuilt the map's level set.</param>
    public void Submit(long start, long id, int frameIndex, int tick, int markers, int panes, bool emptyFrame,
        bool discontinuity, bool levelsRebuilt = false)
    {
        LiveEventFlags flags = (emptyFrame ? LiveEventFlags.EmptyFrame : LiveEventFlags.None) |
            (discontinuity ? LiveEventFlags.Discontinuity : LiveEventFlags.None) |
            (levelsRebuilt ? LiveEventFlags.LevelsRebuilt : LiveEventFlags.None);
        lock (_gate)
        {
            _latestSubmission = Math.Max(_latestSubmission, id);
        }

        Add(new LiveEvent(LiveEventKind.Submit, start, Now(), id, frameIndex, tick, markers, panes, 0, flags, 0,
            0, 0));
    }

    /// <summary>A submission was drawn (or the draw was abandoned).</summary>
    /// <param name="start">From <see cref="Now" />, on entry to the draw.</param>
    /// <param name="id">The drawn submission's id.</param>
    /// <param name="frameIndex">The drawn frame.</param>
    /// <param name="tick">The drawn tick.</param>
    /// <param name="panesDrawn">Panes the compositor drew.</param>
    /// <param name="layerDraws">Layer draws the compositor issued.</param>
    /// <param name="leaseFailed">Whether no canvas was available, so nothing was drawn.</param>
    /// <param name="cpuFallback">Whether this went through the host's bitmap fallback.</param>
    /// <param name="markersPlaced">Markers that passed the floor filter, or -1 when not counted.</param>
    /// <param name="markersOnScreen">Markers drawn inside the pane, or -1 when not counted.</param>
    public void Render(long start, long id, int frameIndex, int tick, int panesDrawn, int layerDraws,
        bool leaseFailed, bool cpuFallback, int markersPlaced = -1, int markersOnScreen = -1)
    {
        LiveEventFlags flags = (leaseFailed ? LiveEventFlags.LeaseFailed : LiveEventFlags.None) |
            (cpuFallback ? LiveEventFlags.CpuFallback : LiveEventFlags.None);
        long end = Now();
        lock (_gate)
        {
            int ahead = (int)Math.Clamp(_latestSubmission - id, 0, int.MaxValue);
            _layers.EndFrame();
            AddLocked(new LiveEvent(LiveEventKind.Render, start, end, id, frameIndex, tick, panesDrawn,
                layerDraws, ahead, flags, 0, 0, 0) { D = markersPlaced, E = markersOnScreen });
        }
    }

    /// <summary>Drops every event and layer sample and restarts the clock.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            Array.Clear(_events);
            _count = 0;
            _head = 0;
            Recorded = 0;
            _layers.Reset();
            StartedAt = _clock();
        }
    }

    /// <summary>Copies the retained events out, oldest first, plus the per-layer report.</summary>
    public LivePlaybackReport Snapshot()
    {
        lock (_gate)
        {
            LiveEvent[] copy = new LiveEvent[_count];
            int start = _count == _capacity ? _head : 0;
            for (int i = 0; i < _count; i++)
            {
                copy[i] = _events[(start + i) % _capacity];
            }

            return new LivePlaybackReport(StartedAt, Recorded, copy, _layers.Snapshot());
        }
    }

    private void Add(in LiveEvent e)
    {
        lock (_gate)
        {
            AddLocked(in e);
        }
    }

    // The collection counts are read here, once, rather than at every call site: a hitch that lines up
    // with a collection is the first thing anyone will ask about.
    private void AddLocked(in LiveEvent e)
    {
        _events[_head] = e with
        {
            Gen0 = GC.CollectionCount(0),
            Gen1 = GC.CollectionCount(1),
            Gen2 = GC.CollectionCount(2)
        };
        _head = (_head + 1) % _capacity;
        if (_count < _capacity)
        {
            _count++;
        }

        Recorded++;
    }
}

/// <summary>A worst-case gap between two render-thread draws, and the work that ran during it.</summary>
/// <param name="AtSeconds">When the gap ended, in seconds from the capture's start.</param>
/// <param name="GapMs">Time between the two draws' starts.</param>
/// <param name="Tick">The tick drawn at the end of the gap.</param>
/// <param name="PlayStepMs">Play-loop decode that started inside the gap.</param>
/// <param name="PushMs">View-model frame builds that started inside the gap.</param>
/// <param name="SubmitMs">Host advances that started inside the gap.</param>
/// <param name="RenderMs">The draw that opened the gap, which is part of it.</param>
/// <param name="TicksStepped">Ticks the play loop stepped inside the gap.</param>
/// <param name="Gen0">Gen0 collections inside the gap.</param>
/// <param name="Gen1">Gen1 collections inside the gap.</param>
/// <param name="Gen2">Gen2 collections inside the gap.</param>
internal sealed record LiveGap(
    double AtSeconds,
    double GapMs,
    int Tick,
    double PlayStepMs,
    double PushMs,
    double SubmitMs,
    double RenderMs,
    int TicksStepped,
    int Gen0,
    int Gen1,
    int Gen2)
{
    /// <summary>Gap time not accounted for by any measured work: the UI thread doing something else, or the compositor.</summary>
    public double UnaccountedMs => Math.Max(0, GapMs - PlayStepMs - PushMs - SubmitMs - RenderMs);
}

/// <summary>
///     A projection of a <see cref="LivePlaybackCapture" />: the timeline, its summary statistics, and the
///     events most likely to explain a hitch or a blank frame. Computed once, outside the capture's
///     lock.
/// </summary>
internal sealed class LivePlaybackReport
{
    /// <summary>A gap this many times the median draw interval is a hitch...</summary>
    public const double HitchFactor = 2.0;

    /// <summary>...as long as it is also at least this long, so a 3 ms jitter on a 144 Hz display is not one.</summary>
    public const double HitchFloorMs = 25.0;

    private static readonly double s_msPerTick = 1000.0 / Stopwatch.Frequency;

    internal LivePlaybackReport(long startedAt, long recorded, LiveEvent[] events, PerfReport layers)
    {
        StartedAt = startedAt;
        Recorded = recorded;
        Events = events;
        Layers = layers;

        List<double> interval = [];
        List<double> playStep = [];
        List<double> push = [];
        List<double> submit = [];
        List<double> render = [];
        List<double> lag = [];
        Dictionary<long, long> submittedAt = [];
        Dictionary<long, int> submittedMarkers = [];
        int prevOnScreen = -1;
        HashSet<long> drawn = [];
        long prevRender = 0;
        int prevMarkers = -1;

        foreach (LiveEvent e in events)
        {
            double ms = (e.End - e.Start) * s_msPerTick;
            switch (e.Kind)
            {
                case LiveEventKind.PlayStep:
                    playStep.Add(ms);
                    TicksStepped += e.A;
                    MaxTicksPerStep = Math.Max(MaxTicksPerStep, e.A);
                    if ((e.Flags & LiveEventFlags.GaveUp) != 0)
                    {
                        CatchUpCapHits++;
                    }

                    break;

                case LiveEventKind.Push:
                    push.Add(ms);
                    break;

                case LiveEventKind.Submit:
                    submit.Add(ms);
                    Submissions++;
                    submittedAt[e.Id] = e.End;
                    submittedMarkers[e.Id] = e.A;
                    if ((e.Flags & LiveEventFlags.EmptyFrame) != 0)
                    {
                        EmptyFrameSubmits++;
                    }

                    if (e.B == 0)
                    {
                        NoPaneSubmits++;
                    }

                    if ((e.Flags & LiveEventFlags.LevelsRebuilt) != 0)
                    {
                        LevelRebuilds++;
                    }

                    if (prevMarkers > 0 && e.A == 0)
                    {
                        MarkersDroppedToZero++;
                    }

                    prevMarkers = e.A;
                    break;

                case LiveEventKind.Render:
                    render.Add(ms);
                    Renders++;
                    drawn.Add(e.Id);
                    if (prevRender != 0)
                    {
                        interval.Add((e.Start - prevRender) * s_msPerTick);
                    }

                    prevRender = e.Start;
                    if (submittedAt.TryGetValue(e.Id, out long at))
                    {
                        lag.Add((e.Start - at) * s_msPerTick);
                    }

                    if ((e.Flags & LiveEventFlags.LeaseFailed) != 0)
                    {
                        LeaseFailures++;
                    }
                    else if (e.A == 0 || e.B == 0)
                    {
                        EmptyDraws++;
                    }

                    if ((e.Flags & LiveEventFlags.CpuFallback) != 0)
                    {
                        CpuFallbackDraws++;
                    }

                    if (e.C > 0)
                    {
                        DrawnAfterNewerAdvance++;
                        MaxAdvancesAhead = Math.Max(MaxAdvancesAhead, e.C);
                    }

                    if (e.E >= 0 && submittedMarkers.TryGetValue(e.Id, out int carried) && carried > 0)
                    {
                        if (e.D == 0)
                        {
                            MarkersAllFilteredByFloor++;
                        }
                        else if (e.E == 0)
                        {
                            MarkersAllOffScreen++;
                        }

                        if (prevOnScreen > 1 && e.E * 2 <= prevOnScreen)
                        {
                            MarkersOnScreenHalved++;
                        }
                    }

                    if (e.E >= 0)
                    {
                        prevOnScreen = e.E;
                    }

                    break;
            }
        }

        foreach (long id in submittedAt.Keys)
        {
            if (!drawn.Contains(id))
            {
                SubmissionsNeverDrawn++;
            }
        }

        if (events.Length > 0)
        {
            DurationSeconds = (events[^1].End - events[0].Start) * s_msPerTick / 1000.0;
            Gen0 = events[^1].Gen0 - events[0].Gen0;
            Gen1 = events[^1].Gen1 - events[0].Gen1;
            Gen2 = events[^1].Gen2 - events[0].Gen2;
        }

        RenderInterval = Stats(interval);
        PlayStepTimes = Stats(playStep);
        PushTimes = Stats(push);
        SubmitTimes = Stats(submit);
        RenderTimes = Stats(render);
        RenderLag = Stats(lag);

        double hitchMs = Math.Max(HitchFloorMs, RenderInterval.P50Ms * HitchFactor);
        HitchThresholdMs = hitchMs;
        Gaps = FindGaps(events, hitchMs);
    }

    /// <summary>Stopwatch timestamp the capture started at.</summary>
    public long StartedAt { get; }

    /// <summary>Events recorded, including any the ring overwrote.</summary>
    public long Recorded { get; }

    /// <summary>The retained events, oldest first.</summary>
    public IReadOnlyList<LiveEvent> Events { get; }

    /// <summary>Per-layer advance and render times, from the shared <see cref="ScenePerfRecorder" />.</summary>
    public PerfReport Layers { get; }

    /// <summary>Wall time the retained events span.</summary>
    public double DurationSeconds { get; }

    /// <summary>Render-thread draws.</summary>
    public int Renders { get; }

    /// <summary>UI-thread submissions.</summary>
    public int Submissions { get; }

    /// <summary>Submissions no draw ever picked up: Avalonia merged them. Harmless on its own.</summary>
    public int SubmissionsNeverDrawn { get; }

    /// <summary>Ticks the play loop stepped.</summary>
    public int TicksStepped { get; }

    /// <summary>The most ticks one play-loop fire stepped.</summary>
    public int MaxTicksPerStep { get; }

    /// <summary>Play-loop fires that fell past the catch-up cap and re-anchored.</summary>
    public int CatchUpCapHits { get; }

    /// <summary>Submissions of <c>Scene2DFrame.Empty</c>: the host had no frame.</summary>
    public int EmptyFrameSubmits { get; }

    /// <summary>Submissions with no panes: only the background is drawn.</summary>
    public int NoPaneSubmits { get; }

    /// <summary>Submissions with no markers right after one that had some.</summary>
    public int MarkersDroppedToZero { get; }

    /// <summary>Draws with no Skia canvas: nothing reached the screen from this control.</summary>
    public int LeaseFailures { get; }

    /// <summary>Draws that issued no pane or no layer draw: the background only.</summary>
    public int EmptyDraws { get; }

    /// <summary>Draws through the bitmap fallback.</summary>
    public int CpuFallbackDraws { get; }

    /// <summary>
    ///     Draws of a submission after the UI thread had already advanced the shared layer state for a
    ///     newer one: the frame mixes two submissions' state.
    /// </summary>
    public int DrawnAfterNewerAdvance { get; }

    /// <summary>The most submissions the UI thread was ahead of a draw.</summary>
    public int MaxAdvancesAhead { get; }

    /// <summary>Advances that rebuilt the map's level set.</summary>
    public int LevelRebuilds { get; }

    /// <summary>Draws whose frame carried markers, none of which passed the floor filter.</summary>
    public int MarkersAllFilteredByFloor { get; }

    /// <summary>Draws whose frame carried markers that passed the filter, none of which landed inside the pane.</summary>
    public int MarkersAllOffScreen { get; }

    /// <summary>Draws that put half or fewer of the previous draw's on-screen markers on screen.</summary>
    public int MarkersOnScreenHalved { get; }

    /// <summary>Collections during the retained window.</summary>
    public int Gen0 { get; }

    /// <summary>Gen1 collections during the retained window.</summary>
    public int Gen1 { get; }

    /// <summary>Gen2 collections during the retained window.</summary>
    public int Gen2 { get; }

    /// <summary>Time between successive render-thread draws.</summary>
    public FrameTimeStats RenderInterval { get; }

    /// <summary>Play-loop decode per fire.</summary>
    public FrameTimeStats PlayStepTimes { get; }

    /// <summary>View-model frame build per push.</summary>
    public FrameTimeStats PushTimes { get; }

    /// <summary>Host advance per submission.</summary>
    public FrameTimeStats SubmitTimes { get; }

    /// <summary>Render-thread draw per submission. Command recording only: the GPU flush is Avalonia's.</summary>
    public FrameTimeStats RenderTimes { get; }

    /// <summary>From the end of a submission to the start of its draw.</summary>
    public FrameTimeStats RenderLag { get; }

    /// <summary>The interval above which a gap counts as a hitch.</summary>
    public double HitchThresholdMs { get; }

    /// <summary>Every gap over <see cref="HitchThresholdMs" />, worst first.</summary>
    public IReadOnlyList<LiveGap> Gaps { get; }

    /// <summary>The plain-text report: summary, worst gaps, per-layer table.</summary>
    public string ToText(int worstGaps = 20)
    {
        CultureInfo c = CultureInfo.InvariantCulture;
        StringBuilder sb = new();
        sb.AppendLine(c, $"2D playback capture: {DurationSeconds:F1} s, {Renders} draws, {Submissions} submissions, {Recorded} events");
        sb.AppendLine();
        sb.AppendLine("Timing (ms)                p50     p95     p99     max");
        Line(sb, "draw interval", RenderInterval);
        Line(sb, "play-loop decode", PlayStepTimes);
        Line(sb, "frame build (VM)", PushTimes);
        Line(sb, "host advance (UI)", SubmitTimes);
        Line(sb, "draw (render thread)", RenderTimes);
        Line(sb, "submit-to-draw lag", RenderLag);
        sb.AppendLine();
        sb.AppendLine(c, $"Hitches over {HitchThresholdMs:F1} ms: {Gaps.Count}");
        sb.AppendLine(c, $"Play loop: {TicksStepped} ticks stepped, at most {MaxTicksPerStep} per fire, catch-up cap hit {CatchUpCapHits}x");
        sb.AppendLine(c, $"GC during capture: gen0 {Gen0}, gen1 {Gen1}, gen2 {Gen2}");
        sb.AppendLine();
        sb.AppendLine("Blank-frame suspects");
        sb.AppendLine(c, $"  empty frame submitted        {EmptyFrameSubmits}");
        sb.AppendLine(c, $"  submitted with no panes      {NoPaneSubmits}");
        sb.AppendLine(c, $"  markers dropped to zero      {MarkersDroppedToZero}");
        sb.AppendLine(c, $"  draw with no canvas lease    {LeaseFailures}");
        sb.AppendLine(c, $"  draw with no pane or layer   {EmptyDraws}");
        sb.AppendLine(c, $"  drawn after a newer advance  {DrawnAfterNewerAdvance} (at most {MaxAdvancesAhead} ahead)");
        sb.AppendLine(c, $"  bitmap fallback draws        {CpuFallbackDraws}");
        sb.AppendLine(c, $"  level set rebuilt            {LevelRebuilds}");
        sb.AppendLine(c, $"  markers all off floor        {MarkersAllFilteredByFloor}");
        sb.AppendLine(c, $"  markers all off screen       {MarkersAllOffScreen}");
        sb.AppendLine(c, $"  on-screen markers halved     {MarkersOnScreenHalved}");
        sb.AppendLine(c, $"  submissions never drawn      {SubmissionsNeverDrawn}");
        sb.AppendLine();

        if (Gaps.Count > 0)
        {
            sb.AppendLine("Worst gaps between draws (ms)");
            sb.AppendLine("      at s     gap   decode   build  advance    draw  unacc.  ticks  gc0/1/2");
            for (int i = 0; i < Math.Min(worstGaps, Gaps.Count); i++)
            {
                LiveGap g = Gaps[i];
                sb.AppendLine(c,
                    $"  {g.AtSeconds,8:F3} {g.GapMs,7:F1} {g.PlayStepMs,8:F1} {g.PushMs,7:F1} {g.SubmitMs,8:F1} {g.RenderMs,7:F1} {g.UnaccountedMs,7:F1} {g.TicksStepped,6} {g.Gen0}/{g.Gen1}/{g.Gen2}");
            }

            sb.AppendLine();
        }

        if (Layers.Layers.Count > 0)
        {
            sb.AppendLine("Layers (ms)                            p50     p99     max   cache hit");
            foreach (PerfRow row in Layers.Layers)
            {
                string hit = row.CacheHitRate is { } r ? (r * 100).ToString("F0", c) + "%" : "-";
                sb.AppendLine(c,
                    $"  {row.Label,-34} {row.Times.P50Ms,7:F3} {row.Times.P99Ms,7:F3} {row.Times.MaxMs,7:F3}   {hit}");
            }
        }

        return sb.ToString();
    }

    /// <summary>
    ///     The report as JSON, for tooling: every summary figure, every hitch, every layer row. The
    ///     timeline itself stays in the CSV. Property names are stable; add, never rename.
    /// </summary>
    /// <param name="extra">
    ///     Run metadata written first under <c>run</c> (demo, speed, ...), or null. Strings, numbers and
    ///     booleans keep their JSON type; anything else is written as its invariant string.
    /// </param>
    public string ToJson(IReadOnlyDictionary<string, object?>? extra = null)
    {
        using MemoryStream buffer = new();
        using (Utf8JsonWriter w = new(buffer, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("schema", "demoviewer.playback2d-capture/1");

            if (extra is not null)
            {
                w.WriteStartObject("run");
                foreach ((string key, object? value) in extra)
                {
                    switch (value)
                    {
                        case null:
                            w.WriteNull(key);
                            break;
                        case bool b:
                            w.WriteBoolean(key, b);
                            break;
                        case int i:
                            w.WriteNumber(key, i);
                            break;
                        case long l:
                            w.WriteNumber(key, l);
                            break;
                        case double d:
                            w.WriteNumber(key, Round(d));
                            break;
                        default:
                            w.WriteString(key, Convert.ToString(value, CultureInfo.InvariantCulture));
                            break;
                    }
                }

                w.WriteEndObject();
            }

            w.WriteNumber("durationSeconds", Round(DurationSeconds));
            w.WriteNumber("events", Recorded);
            w.WriteNumber("draws", Renders);
            w.WriteNumber("submissions", Submissions);
            w.WriteNumber("hitchThresholdMs", Round(HitchThresholdMs));
            w.WriteNumber("hitches", Gaps.Count);

            w.WriteStartObject("timingsMs");
            Stats(w, "drawInterval", RenderInterval);
            Stats(w, "playLoopDecode", PlayStepTimes);
            Stats(w, "frameBuild", PushTimes);
            Stats(w, "hostAdvance", SubmitTimes);
            Stats(w, "draw", RenderTimes);
            Stats(w, "submitToDrawLag", RenderLag);
            w.WriteEndObject();

            w.WriteStartObject("playLoop");
            w.WriteNumber("ticksStepped", TicksStepped);
            w.WriteNumber("maxTicksPerFire", MaxTicksPerStep);
            w.WriteNumber("catchUpCapHits", CatchUpCapHits);
            w.WriteEndObject();

            w.WriteStartObject("gc");
            w.WriteNumber("gen0", Gen0);
            w.WriteNumber("gen1", Gen1);
            w.WriteNumber("gen2", Gen2);
            w.WriteEndObject();

            w.WriteStartObject("blankFrameSuspects");
            w.WriteNumber("emptyFrameSubmitted", EmptyFrameSubmits);
            w.WriteNumber("submittedWithNoPanes", NoPaneSubmits);
            w.WriteNumber("markersDroppedToZero", MarkersDroppedToZero);
            w.WriteNumber("drawWithNoCanvasLease", LeaseFailures);
            w.WriteNumber("drawWithNoPaneOrLayer", EmptyDraws);
            w.WriteNumber("drawnAfterNewerAdvance", DrawnAfterNewerAdvance);
            w.WriteNumber("maxAdvancesAhead", MaxAdvancesAhead);
            w.WriteNumber("bitmapFallbackDraws", CpuFallbackDraws);
            w.WriteNumber("levelSetRebuilds", LevelRebuilds);
            w.WriteNumber("markersAllFilteredByFloor", MarkersAllFilteredByFloor);
            w.WriteNumber("markersAllOffScreen", MarkersAllOffScreen);
            w.WriteNumber("markersOnScreenHalved", MarkersOnScreenHalved);
            w.WriteNumber("submissionsNeverDrawn", SubmissionsNeverDrawn);
            w.WriteEndObject();

            w.WriteStartArray("worstGaps");
            foreach (LiveGap g in Gaps.Take(50))
            {
                w.WriteStartObject();
                w.WriteNumber("atSeconds", Round(g.AtSeconds));
                w.WriteNumber("tick", g.Tick);
                w.WriteNumber("gapMs", Round(g.GapMs));
                w.WriteNumber("decodeMs", Round(g.PlayStepMs));
                w.WriteNumber("ticksStepped", g.TicksStepped);
                w.WriteNumber("frameBuildMs", Round(g.PushMs));
                w.WriteNumber("hostAdvanceMs", Round(g.SubmitMs));
                w.WriteNumber("drawMs", Round(g.RenderMs));
                w.WriteNumber("unaccountedMs", Round(g.UnaccountedMs));
                w.WriteNumber("gen0", g.Gen0);
                w.WriteNumber("gen1", g.Gen1);
                w.WriteNumber("gen2", g.Gen2);
                w.WriteEndObject();
            }

            w.WriteEndArray();

            w.WriteStartArray("layers");
            foreach (PerfRow row in Layers.Layers)
            {
                w.WriteStartObject();
                w.WriteString("layer", row.Name);
                w.WriteString("phase", row.Phase == LayerPhase.Advance ? "advance" : "render");
                w.WriteNumber("samples", row.Samples);
                w.WriteNumber("p50Ms", Round(row.Times.P50Ms));
                w.WriteNumber("p99Ms", Round(row.Times.P99Ms));
                w.WriteNumber("maxMs", Round(row.Times.MaxMs));
                if (row.CacheHitRate is { } rate)
                {
                    w.WriteNumber("cacheHitRate", Round(rate));
                }

                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());

        static double Round(double v) => Math.Round(v, 3);

        static void Stats(Utf8JsonWriter w, string name, FrameTimeStats s)
        {
            w.WriteStartObject(name);
            w.WriteNumber("p50", Round(s.P50Ms));
            w.WriteNumber("p95", Round(s.P95Ms));
            w.WriteNumber("p99", Round(s.P99Ms));
            w.WriteNumber("max", Round(s.MaxMs));
            w.WriteNumber("mean", Round(s.MeanMs));
            w.WriteEndObject();
        }
    }

    /// <summary>The timeline as CSV: one row per event, times in ms from the capture's start.</summary>
    public string ToCsv()
    {
        CultureInfo c = CultureInfo.InvariantCulture;
        StringBuilder sb = new();
        sb.AppendLine("kind,start_ms,duration_ms,id,frame,tick,a,b,c,flags,gen0,gen1,gen2,d,e");
        foreach (LiveEvent e in Events)
        {
            sb.AppendLine(c,
                $"{KindName(e.Kind)},{(e.Start - StartedAt) * s_msPerTick:F3},{(e.End - e.Start) * s_msPerTick:F3},{e.Id},{e.FrameIndex},{e.Tick},{e.A},{e.B},{e.C},{FlagNames(e.Flags)},{e.Gen0},{e.Gen1},{e.Gen2},{e.D},{e.E}");
        }

        return sb.ToString();
    }

    private static string KindName(LiveEventKind kind) => kind switch
    {
        LiveEventKind.PlayStep => "play_step",
        LiveEventKind.Push => "push",
        LiveEventKind.Submit => "submit",
        _ => "render"
    };

    private static string FlagNames(LiveEventFlags flags) =>
        flags == LiveEventFlags.None ? "" : flags.ToString().Replace(", ", "|", StringComparison.Ordinal);

    private static void Line(StringBuilder sb, string name, FrameTimeStats s) =>
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"  {name,-22} {s.P50Ms,7:F2} {s.P95Ms,7:F2} {s.P99Ms,7:F2} {s.MaxMs,7:F2}");

    private static FrameTimeStats Stats(List<double> samples) =>
        FrameTimeStats.From(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(samples));

    // For every render-to-render gap over the threshold, add up the work that STARTED inside it. Work
    // that started inside but ran past the end is still charged to it: that is the work that held the
    // next draw up.
    private List<LiveGap> FindGaps(LiveEvent[] events, double thresholdMs)
    {
        List<LiveGap> gaps = [];
        int prev = -1;
        for (int i = 0; i < events.Length; i++)
        {
            if (events[i].Kind != LiveEventKind.Render)
            {
                continue;
            }

            if (prev >= 0)
            {
                LiveEvent a = events[prev], b = events[i];
                double gap = (b.Start - a.Start) * s_msPerTick;
                if (gap >= thresholdMs)
                {
                    double step = 0, push = 0, submit = 0;
                    int ticks = 0;
                    for (int j = prev + 1; j < i; j++)
                    {
                        LiveEvent e = events[j];
                        double ms = (e.End - e.Start) * s_msPerTick;
                        switch (e.Kind)
                        {
                            case LiveEventKind.PlayStep:
                                step += ms;
                                ticks += e.A;
                                break;
                            case LiveEventKind.Push:
                                push += ms;
                                break;
                            case LiveEventKind.Submit:
                                submit += ms;
                                break;
                        }
                    }

                    gaps.Add(new LiveGap(
                        (b.Start - StartedAt) * s_msPerTick / 1000.0,
                        gap,
                        b.Tick,
                        step,
                        push,
                        submit,
                        (a.End - a.Start) * s_msPerTick,
                        ticks,
                        b.Gen0 - a.Gen0,
                        b.Gen1 - a.Gen1,
                        b.Gen2 - a.Gen2));
                }
            }

            prev = i;
        }

        gaps.Sort(static (x, y) => y.GapMs.CompareTo(x.GapMs));
        return gaps;
    }
}
