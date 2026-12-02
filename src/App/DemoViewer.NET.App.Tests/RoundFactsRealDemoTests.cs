#region

using CS2DemoKit.Analysis.Clips;
using CS2DemoKit.Parser;
using DemoViewer.NET.Modules.Library;
using DemoViewer.NET.Services.DemoCache;
using DemoViewer.NET.Services.Facts;
using DemoViewer.NET.TestSupport;
using TUnit.Assertions.Enums;

#endregion

namespace DemoViewer.NET.AppTests;

/// <summary>
///     Round facts against a real Valve matchmaking demo, through the production wiring: the shipped
///     <c>rules/round_facts.rules.yaml</c> evaluated by the engine row
///     source and projected by the evaluator.
/// </summary>
[NotInParallel]
[Category("RealDemo")]
public class RoundFactsRealDemoTests
{
    private static ParsedDemo Parse()
    {
        string path = DemoTestHelper.RequireDemo();
        return DemoParser.Parse(File.ReadAllBytes(path).AsMemory());
    }

    // The production wiring: the real identity over the shipped-plus-user rules and the engine row source,
    // writing into an in-memory store.
    private static RoundFactsRows RowsFor(ParsedDemo parsed, string path)
    {
        DemoCacheStore store = new(null);
        RoundFactsEvaluator evaluator = new(store, new EngineRoundFactsRowSource(),
            new RulesRoundFactsRulesetIdentity());
        evaluator.Evaluate(path, parsed);
        return store.RoundFactsOf(path)
            ?? throw new InvalidOperationException("the evaluator wrote no rows");
    }

    /// <summary>
    ///     The index row's match rounds count the scoreboard from 1 without a gap, whatever opened the demo: a
    ///     pro or FACEIT demo's warmup and knife round are rounds with no match round, and the scoreboard's round 1
    ///     is the first round that has one.
    /// </summary>
    [Test]
    public async Task TheIndexRow_NamesEveryMatchRound_InOrder_FromOne()
    {
        string path = DemoTestHelper.RequireDemo();
        ParsedDemo parsed = Parse();
        DemoCacheStore store = new(null);
        RoundFactsEvaluator evaluator = new(store, new EngineRoundFactsRowSource(),
            new RulesRoundFactsRulesetIdentity());
        evaluator.Evaluate(path, parsed);
        int[]? map = store.TryGetIndex(path)?.MatchRounds;
        Console.WriteLine($"match rounds: {(map is null ? "none" : string.Join(',', map))}");

        await Assert.That(map).IsNotNull();
        int[] matchRounds = [.. map!.Where(m => m > 0)];
        using (Assert.Multiple())
        {
            await Assert.That(matchRounds).IsNotEmpty();
            await Assert.That(matchRounds).IsEquivalentTo(Enumerable.Range(1, matchRounds.Length),
                CollectionOrdering.Matching);
        }
    }

    [Test]
    public async Task FreezeEndTicks_AgreeWithTheRoundAuthority_ForEveryRound()
    {
        string path = DemoTestHelper.RequireDemo();
        ParsedDemo parsed = Parse();
        IReadOnlyList<ClipRound> rounds = ClipRounds.Derive(parsed);
        RoundFactsRows rows = RowsFor(parsed, path);

        using (Assert.Multiple())
        {
            await Assert.That(rows.Rounds.Count).IsEqualTo(rounds.Count);
            for (int i = 0; i < rounds.Count; i++)
            {
                await Assert.That(rows.Rounds[i].Number).IsEqualTo(rounds[i].Number);
                await Assert.That(rows.Rounds[i].FreezeEndTick).IsEqualTo(rounds[i].StartTickFrameClock);
                await Assert.That(rows.Rounds[i].ProjectionWarnings).IsEmpty();
            }
        }
    }

    [Test]
    public async Task EveryLiveRound_HasAnEnd_AWinner_AReason_AndTheOfficialEndAfterTheWinPanel()
    {
        string path = DemoTestHelper.RequireDemo();
        ParsedDemo parsed = Parse();
        RoundFactsRows rows = RowsFor(parsed, path);
        int[] officiallyEnded =
        [
            .. parsed.AllGameEvents
                .Where(e => string.Equals(e.Name, "round_officially_ended", StringComparison.Ordinal))
                .Select(e => e.GameTick)
        ];

        // The close follows the decision by the 7 s win panel, or 8.5 s at the end of a half, when the
        // break is waited out first; either can land a tick off. The match's last round has no
        // round_officially_ended at all: it closes on cs_win_panel_match.
        double[] panels = [7.0, 8.5];
        List<RoundFacts> live = [.. rows.Rounds.Where(r => r.IsLive)];
        using (Assert.Multiple())
        {
            foreach (RoundFacts round in live)
            {
                // A recording can stop before its last round is decided, or close on the win panel with no
                // round_decided; that one round has no winner, and the row must say so rather than guess.
                if (round == live[^1] && round.WinnerSide is not (2 or 3))
                {
                    await Assert.That(round.WinnerSide).IsEqualTo(0);
                    await Assert.That(round.EndSource).IsNotEqualTo(RoundEndSource.WinStatus)
                        .Because($"round {round.Number}: an end with no winner is not a win-status end");
                    continue;
                }

                await Assert.That(round.EndTick).IsNotNull();
                await Assert.That(round.EndSource).IsEqualTo(RoundEndSource.WinStatus);
                await Assert.That(round.WinnerSide is 2 or 3).IsTrue();
                await Assert.That(round.EndReason).IsNotEqualTo(RoundEndReason.Unknown);
                int decided = round.EndTick!.Value;
                if (!officiallyEnded.Any(t => t > decided))
                {
                    continue;
                }

                await Assert
                    .That(officiallyEnded.Any(t => panels.Any(s => Math.Abs(t - (decided + s * parsed.TickRate)) <= 1)))
                    .IsTrue()
                    .Because($"round {round.Number}: the close is 7 s or 8.5 s after the decision");
            }
        }
    }

    [Test]
    public async Task EveryPlantedRound_HasASite_AndThePlantTickIsTheEventsGameTick()
    {
        string path = DemoTestHelper.RequireDemo();
        ParsedDemo parsed = Parse();
        RoundFactsRows rows = RowsFor(parsed, path);
        HashSet<int> plants =
        [
            .. parsed.AllGameEvents
                .Where(e => string.Equals(e.Name, "bomb_planted", StringComparison.Ordinal))
                .Select(e => e.GameTick)
        ];

        using (Assert.Multiple())
        {
            await Assert.That(rows.Rounds.Count(r => r.PlantTick is not null)).IsEqualTo(plants.Count);
            foreach (RoundFacts round in rows.Rounds.Where(r => r.PlantTick is not null))
            {
                await Assert.That(round.PlantSite).IsNotEqualTo(BombSite.Unknown);
                await Assert.That(plants).Contains(round.PlantTick!.Value);
            }
        }
    }

    [Test]
    public async Task AliveCounts_StartAtTheFreezeEndCount_AndNeverRise()
    {
        string path = DemoTestHelper.RequireDemo();
        ParsedDemo parsed = Parse();
        RoundFactsRows rows = RowsFor(parsed, path);

        using (Assert.Multiple())
        {
            foreach (RoundFacts round in rows.Rounds.Where(r => r.IsLive))
            {
                int ct = round.Ct.PlayersAtFreezeEnd;
                int t = round.T.PlayersAtFreezeEnd;
                foreach (KillStep kill in round.Kills)
                {
                    await Assert.That(kill.CtAlive).IsLessThanOrEqualTo(ct);
                    await Assert.That(kill.TAlive).IsLessThanOrEqualTo(t);
                    ct = kill.CtAlive;
                    t = kill.TAlive;
                }
            }
        }
    }

    // The last round plus its winner is the final score. A last round with no winner on the recording
    // either closed on the win panel alone (stake-pulse-beat-ii 100t-vs-eac mirage: the final score is one
    // round ahead) or was never decided before the recording stopped (thunderpick-2025 furia-vs-navi nuke:
    // the final score is the score before it).
    private static async Task AssertEndsAtTheFinalScore(RoundFacts last, int ct, int t)
    {
        if (last.WinnerSide is 2 or 3)
        {
            await Assert.That(last.Ct.ScoreBefore + (last.WinnerSide == 3 ? 1 : 0)).IsEqualTo(ct);
            await Assert.That(last.T.ScoreBefore + (last.WinnerSide == 2 ? 1 : 0)).IsEqualTo(t);
            return;
        }

        int ctWon = ct - last.Ct.ScoreBefore, tWon = t - last.T.ScoreBefore;
        await Assert.That((ctWon, tWon) is (0, 0) or (1, 0) or (0, 1)).IsTrue()
            .Because($"round {last.Number} has no winner: CT {last.Ct.ScoreBefore} T {last.T.ScoreBefore}, final {ct}-{t}");
    }

    [Test]
    public async Task ScoreBefore_FollowsTheWinner_AndEndsAtTheLibrarysFinalScore()
    {
        string path = DemoTestHelper.RequireDemo();
        ParsedDemo parsed = Parse();
        RoundFactsRows rows = RowsFor(parsed, path);
        (int? ct, int? t, _, _) = DemoLibraryService.ExtractFinalScore(parsed);
        List<RoundFacts> live = [.. rows.Rounds.Where(r => r.IsLive)];

        using (Assert.Multiple())
        {
            for (int i = 1; i < live.Count; i++)
            {
                RoundFacts previous = live[i - 1];
                RoundFacts current = live[i];
                // The halftime swap moves the score with the teams; a per-side score therefore swaps too.
                bool swapped = current.Half != previous.Half;
                int expectedCt = (swapped ? previous.T.ScoreBefore : previous.Ct.ScoreBefore)
                    + (previous.WinnerSide == (swapped ? 2 : 3) ? 1 : 0);
                int expectedT = (swapped ? previous.Ct.ScoreBefore : previous.T.ScoreBefore)
                    + (previous.WinnerSide == (swapped ? 3 : 2) ? 1 : 0);
                await Assert.That(current.Ct.ScoreBefore).IsEqualTo(expectedCt).Because($"round {current.Number} CT");
                await Assert.That(current.T.ScoreBefore).IsEqualTo(expectedT).Because($"round {current.Number} T");
            }

            await AssertEndsAtTheFinalScore(live[^1], ct!.Value, t!.Value);
        }
    }

    // The server's score: both sides' scores sum to the rounds played before this one (m_totalRoundsPlayed,
    // which MatchRoundNumber is one past), and the last round's score plus its winner is the final score. A
    // tally from 0-0 breaks the sum on a demo that starts mid-match (thunderpick-2025 furia-vs-navi nuke,
    // hyperx-retake bcgame-vs-og cache) and after a round a backup restore took back (stake-pulse-beat-ii
    // 100t-vs-eac mirage).
    [Test]
    public async Task ScoreBefore_IsTheServersScore_OnEveryRound()
    {
        string path = DemoTestHelper.RequireDemo();
        ParsedDemo parsed = Parse();
        RoundFactsRows rows = RowsFor(parsed, path);
        (int? ct, int? t, _, _) = DemoLibraryService.ExtractFinalScore(parsed);
        List<RoundFacts> live = [.. rows.Rounds.Where(r => r.IsLive)];

        using (Assert.Multiple())
        {
            await Assert.That(live).IsNotEmpty();
            foreach (RoundFacts round in rows.Rounds.Where(r => r.MatchRoundNumber is not null))
            {
                await Assert.That(round.Ct.ScoreBefore + round.T.ScoreBefore)
                    .IsEqualTo(round.MatchRoundNumber!.Value - 1)
                    .Because($"round {round.Number}: CT {round.Ct.ScoreBefore} T {round.T.ScoreBefore}");
            }

            await AssertEndsAtTheFinalScore(live[^1], ct!.Value, t!.Value);
        }
    }

    [Test]
    public async Task TheWorkedChecks_HoldAtTheDefaults()
    {
        // Dust2 build 10896: round 2 CT eco / T semi, round 3 CT force / T full, round 5 T eco. Equipment
        // alone reads round 3 CT as semi; the money read makes it force: the CT
        // side lost round 2 and holds $600 across five players at freeze end, under the $2,000 line.
        string path = DemoTestHelper.RequireDemo("match730_003844252717140672725_0377894676_389.dem");
        ParsedDemo parsed = DemoParser.Parse((await File.ReadAllBytesAsync(path)).AsMemory());
        RoundFactsRows rows = RowsFor(parsed, path);
        RoundFacts Round(int n) => rows.Rounds.Single(r => r.Number == n);

        using (Assert.Multiple())
        {
            await Assert.That(Round(2).Ct.BuyType).IsEqualTo(BuyType.Eco);
            await Assert.That(Round(2).T.BuyType).IsEqualTo(BuyType.Semi);
            await Assert.That(Round(3).Ct.BuyType).IsEqualTo(BuyType.Force);
            await Assert.That(Round(3).Ct.MoneyAtFreezeEnd).IsEqualTo(600);
            await Assert.That(Round(3).T.BuyType).IsEqualTo(BuyType.Full);
            await Assert.That(Round(5).T.BuyType).IsEqualTo(BuyType.Eco);
            await Assert.That(Round(5).T.EquipmentFreezeEnd).IsEqualTo(5000);
        }
    }
}
