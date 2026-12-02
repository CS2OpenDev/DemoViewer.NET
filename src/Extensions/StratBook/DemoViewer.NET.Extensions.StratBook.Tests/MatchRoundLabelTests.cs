#region

using DemoViewer.NET.Extensions.StratBook.Services.Strats;
using DemoViewer.NET.Extensions.StratBook.Services.Teams;
using DemoViewer.NET.Extensions.StratBook.ViewModels.ScoutingReport.Layers;
using DemoViewer.NET.Extensions.StratBook.ViewModels.StratBook;

#endregion

namespace DemoViewer.NET.AppTests;

/// <summary>
///     Round labels name the scoreboard's round. A demo that opens with warmup or a knife round counts those as
///     rounds, so its round numbers run ahead of the match; the label asks Round Facts and keeps the round number
///     only where there is no match round.
/// </summary>
public class MatchRoundLabelTests
{
    private const string Demo = "/d/faceit.dem";

    [Test]
    public async Task AScoutingClip_IsTitledByTheMatchRound()
    {
        TendencyRound round = new(Demo, null, 3, 1000, 2000, 64);

        using (Assert.Multiple())
        {
            await Assert.That(ScoutingReviewOpener.ClipFor("smoke at top mid", round, null, new KnifeFirst()).Note)
                .IsEqualTo("smoke at top mid · round 2");
            await Assert.That(ScoutingReviewOpener.ClipFor("smoke at top mid", round, null).Note)
                .IsEqualTo("smoke at top mid · round 3").Because("without Round Facts the round number shows");
        }
    }

    [Test]
    public async Task ADetectedStratMember_ShowsTheMatchRound_WhenItHasOne()
    {
        DetectedMemberRow member = new(Demo, "faceit.dem", 3, "won", null, 0);

        using (Assert.Multiple())
        {
            await Assert.That((member with { ShownRound = 2 }).Line).IsEqualTo("Round 2 · faceit.dem · won");
            await Assert.That(member.Line).IsEqualTo("Round 3 · faceit.dem · won");
        }
    }

    [Test]
    public async Task CreateStrat_NamesTheRoundByTheMatchRound_AndAKnifeRoundByItsNumber()
    {
        StratCaptureRequest request = new("de_nuke", 3, null, null, null, [], StratOwner.Me(), "me", null, z => z);

        using (Assert.Multiple())
        {
            await Assert.That((request with { MatchRound = 2 }).ShownRound).IsEqualTo(2);
            await Assert.That((request with { MatchRound = 0 }).ShownRound).IsEqualTo(3)
                .Because("a knife round has no match round");
            await Assert.That(request.ShownRound).IsEqualTo(3);
        }
    }

    [Test]
    public async Task TheKnifeRound_HasNoMatchRound_AndKeepsItsNumber()
    {
        KnifeFirst facts = new();

        using (Assert.Multiple())
        {
            await Assert.That(facts.ShownRound(Demo, 1)).IsEqualTo(1);
            await Assert.That(facts.ShownRound(Demo, 2)).IsEqualTo(1);
        }
    }

    // Round Facts for a demo whose round 1 was the knife round.
    private sealed class KnifeFirst : IRoundFacts
    {
        public int Schema => RoundFactsRows.CurrentSchema;

        public event Action<string>? Updated
        {
            add { }
            remove { }
        }

        public RoundFactsRows? TryGet(string demoPath) => null;

        public RoundFacts? RoundAt(string demoPath, int frameClockTick) => null;

        public IReadOnlyList<FactLabel> FactsFor(string demoPath, int round, int? atTick = null) => [];

        public int? MatchRound(string demoPath, int round) => round > 1 ? round - 1 : 0;
    }
}
