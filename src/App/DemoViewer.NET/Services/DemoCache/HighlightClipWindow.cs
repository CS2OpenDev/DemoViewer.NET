#region

using CS2DemoKit.Analysis.Clips;

#endregion

namespace DemoViewer.NET.Services.DemoCache;

/// <summary>
///     The clip window for one cached highlight, the single copy shared by the reel plan, the add-clips picker's
///     durations and the Review tab's clip ranges, so the three can never disagree.
///     <para>
///         The lead-in is context before the FIRST event. The engine's <see cref="ClipWindows.Compute" /> measures
///         it back from the firing tick (the last kill of a 4K) and then only reaches the start back to the first
///         event, with no lead-in before it. So any sequence longer than the lead-in opened exactly on its first
///         kill. Handing the engine the first event's tick already moved back by the lead-in gives that event the
///         same lead-in a single kill gets. The round-start floor still applies after it, and the lead-out still
///         runs from the firing tick.
///     </para>
/// </summary>
public static class HighlightClipWindow
{
    /// <summary>The highlight's clip window in frame-clock ticks.</summary>
    /// <param name="record">The demo's cache row: tick rate, tick count and rounds.</param>
    /// <param name="highlight">The highlight: its firing tick and, for a sequence, its first event's tick.</param>
    /// <param name="leadInSeconds">Context before the first event.</param>
    /// <param name="leadOutSeconds">Follow-through after the firing tick.</param>
    /// <param name="dontCrossRoundStart">Floor the start at the highlight's round start.</param>
    public static (long StartTick, long EndTick) Compute(DemoCacheRecord record, CachedHighlightEvent highlight,
        double leadInSeconds, double leadOutSeconds, bool dontCrossRoundStart)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(highlight);

        int rate = record.TickRate > 0 ? record.TickRate : 64;
        int? roundStart = dontCrossRoundStart
            ? ClipWindows.RoundStartFor(record.Rounds.ToClipRounds(), highlight.Tick)
            : null;
        return Compute(highlight.Tick, highlight.ClipStartTick, roundStart, rate, leadInSeconds, leadOutSeconds,
            record.TickCount);
    }

    /// <summary>The same window from bare ticks (frame clock), for callers and tests without a cache row.</summary>
    public static (long StartTick, long EndTick) Compute(int eventTick, int? firstEventTick, int? roundStart,
        int tickRate, double leadInSeconds, double leadOutSeconds, int tickCount)
    {
        int rate = tickRate > 0 ? tickRate : 64;
        long leadInTicks = (long)Math.Round(leadInSeconds * rate);
        int? firstEventLeadIn = firstEventTick is int first
            ? (int)Math.Clamp(first - leadInTicks, 0, int.MaxValue)
            : null;
        return ClipWindows.Compute(eventTick, roundStart, rate, leadInSeconds, leadOutSeconds, tickCount, 0,
            firstEventLeadIn);
    }
}
