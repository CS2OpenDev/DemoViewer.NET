#region

using System.Text.Json.Nodes;
using DemoViewer.NET.Extensions.Sdk;
using DemoViewer.NET.Services;
using DemoViewer.NET.Services.DemoCache;
using DemoViewer.NET.Services.DemoProcessing;
using DemoViewer.NET.Services.Facts;

#endregion

namespace DemoViewer.NET.AppTests;

/// <summary>
///     Round numbers count every freeze end, so a demo that opens with warmup or a knife round runs ahead of the
///     scoreboard. The index row mirrors Round Facts' match rounds so any label can show the scoreboard's number
///     from memory, rows written before it carried them are filled in by the record passes, and the map survives a
///     restart.
/// </summary>
[NotInParallel]
public class MatchRoundsTests
{
    private const string Demo = "/d/faceit.dem";

    // A demo whose round 1 was the knife round: Round Facts has no row for it, and round 2 is match round 1.
    private static RoundFactsRows KnifeFirst(params (int Number, int Match)[] rounds) => new()
    {
        Schema = RoundFactsRecords.Schema,
        Rounds = [.. rounds.Select(r => new RoundFacts { Number = r.Number, MatchRoundNumber = r.Match })]
    };

    private static DemoCacheRecord Record(RoundFactsRows? rows)
    {
        DemoCacheRecord record = new()
        {
            Path = Demo, Size = 1, ModifiedTicks = 2, Parse = new TierStamp { Schema = 1, ComputedAtTicks = 1 }
        };
        record.SetRoundFacts(rows, "rf");
        return record;
    }

    [Test]
    public async Task TheMap_SkipsRoundsWithoutRows_AndAMatchRestartKeepsTheLaterRound()
    {
        // Round 3 was restarted: round 4 replays match round 2.
        int[]? map = RoundFactsRecords.MatchRoundsOf(KnifeFirst((2, 1), (3, 2), (4, 2), (5, 3)));

        using (Assert.Multiple())
        {
            await Assert.That(map).IsEquivalentTo([0, 1, 0, 2, 3]);
            await Assert.That(RoundFactsRecords.MatchRoundsOf(null)).IsNull();
            await Assert.That(RoundFactsRecords.MatchRoundsOf(KnifeFirst())).IsEmpty();
        }
    }

    [Test]
    public async Task MissingData_TellsNoRoundApart_SoEveryRoundShowsItsNumber()
    {
        RoundFactsRows unread = new()
        {
            Schema = RoundFactsRecords.Schema,
            Rounds = [new RoundFacts { Number = 2, MatchRoundNumber = 1 }, new RoundFacts { Number = 3 }]
        };
        DemoCacheStore store = new(null);
        DemoCacheRecord stampedWithoutRows = Record(null);
        stampedWithoutRows.SetStamp(Record(KnifeFirst((2, 1))).RoundFactsStamp()!);
        store.Upsert(stampedWithoutRows);

        using (Assert.Multiple())
        {
            await Assert.That(RoundFactsRecords.MatchRoundsOf(unread)).IsEmpty()
                .Because("a row without a match round makes the whole map unreadable");
            await Assert.That(RoundFactsRecords.MatchRoundIn([], 2)).IsNull();
            await Assert.That(store.TryGetIndex(Demo)?.MatchRounds).IsEmpty()
                .Because("a stamped demo without rows gets a map, so the backfill pass stops asking for it");
            await Assert.That(new MatchRoundsPass().Wants(store.TryGetIndex(Demo)!)).IsFalse();
        }
    }

    [Test]
    public async Task TheSource_AnswersFromTheIndexRow_AndShowsTheRoundNumberWithoutOne()
    {
        DemoCacheStore store = new(null);
        store.Upsert(Record(KnifeFirst((2, 1), (3, 2))));
        RoundFactsSource source = new(store);

        using (Assert.Multiple())
        {
            await Assert.That(store.TryGetIndex(Demo)?.MatchRounds).IsEquivalentTo([0, 1, 2]);
            await Assert.That(source.MatchRound(Demo, 2)).IsEqualTo(1);
            await Assert.That(source.MatchRound(Demo, 1)).IsEqualTo(0).Because("the knife round is no match round");
            await Assert.That(source.MatchRound(Demo, 9)).IsNull().Because("the rows say nothing past their end");
            await Assert.That(source.MatchRound("/d/unknown.dem", 2)).IsNull().Because("no rows, nothing to say");
            await Assert.That(source.ShownRound(Demo, 3)).IsEqualTo(2);
            await Assert.That(source.ShownRound(Demo, 1)).IsEqualTo(1);
            await Assert.That(source.ShownRound("/d/unknown.dem", 4)).IsEqualTo(4);
            await Assert.That(((IRoundFacts?)null).ShownRound(Demo, 3)).IsEqualTo(3);
        }
    }

    [Test]
    public async Task TheMap_SurvivesARestart()
    {
        string root = Path.Combine(Path.GetTempPath(), "dvmatchrounds_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            DemoCacheStore store = new(root);
            store.Upsert(Record(KnifeFirst((2, 1), (3, 2))));
            store.SaveIndex();

            await Assert.That(new DemoCacheStore(root).TryGetIndex(Demo)?.MatchRounds).IsEquivalentTo([0, 1, 2]);
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    [Test]
    public async Task ARowWrittenBeforeTheMap_IsFilledInByTheRecordPasses()
    {
        string root = Path.Combine(Path.GetTempPath(), "dvmatchrounds_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            DemoCacheStore written = new(root);
            written.Upsert(Record(KnifeFirst((2, 1), (3, 2))));
            written.SaveIndex();

            // The index as an older build wrote it: the Round Facts stamp, no map. The record keeps its rows.
            string index = Path.Combine(root, "index.json");
            JsonNode json = JsonNode.Parse(await File.ReadAllTextAsync(index))!;
            int stripped = StripMatchRounds(json);
            await File.WriteAllTextAsync(index, json.ToJsonString());
            await Assert.That(stripped).IsEqualTo(1);

            DemoCacheStore store = new(root);
            await Assert.That(store.TryGetIndex(Demo)?.MatchRounds).IsNull();
            await Assert.That(new MatchRoundsPass().Wants(store.TryGetIndex(Demo)!)).IsTrue();

            using DemoProcessingQueue queue = new(new HeavyJobGate(), a => a(), _ =>
                throw new InvalidOperationException("a record pass never parses"));
            using RecordPassRunner runner = new(() => [new MatchRoundsPass()], store, queue);
            runner.RecheckAll();

            DateTime deadline = DateTime.UtcNow.AddSeconds(30);
            while (store.TryGetIndex(Demo)?.MatchRounds is null && DateTime.UtcNow < deadline)
            {
                await Task.Delay(5);
            }

            await Assert.That(store.TryGetIndex(Demo)?.MatchRounds).IsEquivalentTo([0, 1, 2]);
            await Assert.That(new MatchRoundsPass().Wants(store.TryGetIndex(Demo)!)).IsFalse();
        }
        finally
        {
            DeleteRoot(root);
        }
    }

    // The record pass saves the index just after the row it refreshed goes live, so the cleanup can meet the
    // store's temp file on Windows; give that write a moment to finish.
    private static void DeleteRoot(string root)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            try
            {
                Directory.Delete(root, true);
                return;
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(25);
            }
        }
    }

    // Removes every "matchRounds" property under the node; returns how many it removed.
    private static int StripMatchRounds(JsonNode? node)
    {
        int removed = 0;
        switch (node)
        {
            case JsonObject obj:
                foreach (string key in obj.Select(p => p.Key).ToList())
                {
                    if (string.Equals(key, "matchRounds", StringComparison.OrdinalIgnoreCase))
                    {
                        obj.Remove(key);
                        removed++;
                    }
                    else
                    {
                        removed += StripMatchRounds(obj[key]);
                    }
                }

                break;
            case JsonArray array:
                foreach (JsonNode? item in array)
                {
                    removed += StripMatchRounds(item);
                }

                break;
        }

        return removed;
    }
}
