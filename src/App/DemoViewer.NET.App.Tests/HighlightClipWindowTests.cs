#region

using DemoViewer.NET.Services.DemoCache;

#endregion

namespace DemoViewer.NET.AppTests;

/// <summary>
///     Covers <see cref="HighlightClipWindow" />: the lead-in is context before a sequence's FIRST event, not only
///     before its firing tick.
/// </summary>
public class HighlightClipWindowTests
{
    // Little Michael Jackson's round-8 4K in a Dec 2026 de_nuke MM demo: the first kill at 46805, the fourth
    // (the firing tick) at 48526, round start 44989, 64 tick. With a 10s lead-in the reel opened exactly on
    // the first kill (46805), because the lead-in was measured back from the fourth kill.
    [Test]
    public async Task Sequence_GetsTheLeadInBeforeItsFirstEvent()
    {
        (long start, long end) = HighlightClipWindow.Compute(48526, 46805, 44989, 64, 10, 5, 126_910);

        using (Assert.Multiple())
        {
            await Assert.That(start).IsEqualTo(46805 - 640);
            await Assert.That(end).IsEqualTo(48526 + 320);
        }
    }

    // A single-event highlight (no first-event tick) is unchanged: the lead-in runs back from its own tick.
    [Test]
    public async Task SingleEvent_LeadInRunsFromItsTick()
    {
        (long start, _) = HighlightClipWindow.Compute(10_000, null, null, 64, 10, 5, 50_000);
        await Assert.That(start).IsEqualTo(10_000 - 640);
    }

    // A short sequence whose first event sits inside the firing tick's lead-in still starts a full lead-in
    // before that first event, not at the firing tick's lead-in.
    [Test]
    public async Task ShortSequence_StartsALeadInBeforeTheFirstEvent()
    {
        (long start, _) = HighlightClipWindow.Compute(10_000, 9_800, null, 64, 10, 5, 50_000);
        await Assert.That(start).IsEqualTo(9_800 - 640);
    }

    // The round-start floor still wins, so the lead-in never reaches into the previous round.
    [Test]
    public async Task RoundStartFloor_StillBoundsTheLeadIn()
    {
        (long start, _) = HighlightClipWindow.Compute(48526, 45200, 44989, 64, 10, 5, 126_910);
        await Assert.That(start).IsEqualTo(44989);
    }

    // Near the demo start the lead-in clamps at tick 0 rather than going negative.
    [Test]
    public async Task LeadIn_ClampsAtTheDemoStart()
    {
        (long start, _) = HighlightClipWindow.Compute(900, 300, null, 64, 10, 5, 50_000);
        await Assert.That(start).IsEqualTo(0);
    }
}
