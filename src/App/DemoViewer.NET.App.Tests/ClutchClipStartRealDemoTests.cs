#region

using System.Globalization;
using CS2DemoKit.Analysis;
using CS2DemoKit.Analysis.Abstractions;
using CS2DemoKit.Analysis.Clips;
using CS2DemoKit.Analysis.Yaml;
using CS2DemoKit.Parser;
using DemoViewer.NET.Modules.Highlights;
using DemoViewer.NET.Services.DemoProcessing;

#endregion

namespace DemoViewer.NET.AppTests;

/// <summary>
///     The clutch highlights fire at round end, so without a start tick a clutch clip showed only the end of the
///     round. The clutch rules read a count of kills made in the clutch for its first-event tick: a clutch with a
///     kill must start at a tick inside its own round and no later than the firing. Read in place from the demos
///     named in <c>CLUTCH_DEMOS</c> (separated by <c>;</c>), since a clutch is not guaranteed in any given demo.
/// </summary>
[NotInParallel]
[Category("RealDemo")]
public class ClutchClipStartRealDemoTests
{
    [Test]
    public async Task ClutchHighlights_StartAtTheFirstClutchKill()
    {
        string[] paths = (Environment.GetEnvironmentVariable("CLUTCH_DEMOS") ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (paths.Length == 0)
        {
            throw new TUnit.Core.Exceptions.SkipTestException("CLUTCH_DEMOS names no demos");
        }

        MergedRulesBuild merged =
            new(() => YamlConfigLoader.LoadWithOverlay(RuleSetLocator.ResolveShippedRulesDirectory(), null));
        int clutches = 0;
        int withStart = 0;

        foreach (string path in paths)
        {
            ParsedDemo parsed = MemoryMappedDemoSource.ParseFile(path, new ParseOptions());
            AnalysisRun run = merged.BareRun(parsed, path);
            await Assert.That(run.Build.ExcludedRulesets.Select(r => r.Id)).DoesNotContain("highlights_clutch")
                .Because("a where: the engine cannot compile drops the whole clutch ruleset");

            IReadOnlyList<ClipRound> rounds = ClipRounds.Derive(parsed);
            foreach (HighlightFired h in run.Highlights.Where(h =>
                         h.RulesetId == "highlights_clutch" && h.HighlightId.StartsWith("clutch_", StringComparison.Ordinal)))
            {
                clutches++;
                int? roundStart = ClipWindows.RoundStartFor(rounds, h.Tick);
                Console.WriteLine($"{Path.GetFileName(path)} {h.HighlightId} r{h.RoundNumber} slot {h.PlayerSlot}: "
                    + $"fires {h.Tick}, starts {h.ClipStartTick?.ToString(CultureInfo.InvariantCulture) ?? "-"}, round start {roundStart}");
                if (h.ClipStartTick is not int start)
                {
                    continue;
                }

                withStart++;
                await Assert.That(start).IsLessThanOrEqualTo(h.Tick);
                if (roundStart is int floor)
                {
                    await Assert.That(start).IsGreaterThanOrEqualTo(floor).Because("the clutch kill is in its round");
                }
            }
        }

        await Assert.That(clutches).IsGreaterThan(0).Because("CLUTCH_DEMOS should name demos with a clutch");
        await Assert.That(withStart).IsGreaterThan(0).Because("a clutch won with a kill carries its first kill's tick");
    }
}
