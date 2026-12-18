#region

using System.Globalization;
using DemoViewer.NET.Services.DemoCache;

#endregion

namespace DemoViewer.NET.Services.Facts;

/// <summary>
///     The Round Facts rows on a demo's cache record (<see cref="DemoCacheRecord.RoundFacts" />) and their
///     stamp, read from the record or its index row with the predicates the backlog is derived from.
/// </summary>
public static class RoundFactsRecords
{
    /// <summary>The stamp's facet: the Round Facts pass id.</summary>
    public const string FacetId = RoundFactsRows.FacetId;

    /// <summary>The rows' shape. Part of the stamp, so a bump re-runs Round Facts alone.</summary>
    public const int Schema = RoundFactsRows.CurrentSchema;

    /// <summary>A demo's round facts rows: a sidecar read served by the store's capacity-1 record cache. Null when none.</summary>
    /// <param name="store">The demo cache.</param>
    /// <param name="demoPath">The demo's path.</param>
    public static RoundFactsRows? RoundFactsOf(this DemoCacheStore store, string demoPath) =>
        store.TryLoadRecord(demoPath)?.RoundFacts;

    /// <summary>
    ///     Writes the rows onto <paramref name="record" /> and stamps them under <paramref name="fingerprint" />
    ///     at the rows' own <see cref="RoundFactsRows.Schema" />, so rows projected at an older shape read as stale.
    /// </summary>
    /// <param name="record">A record the caller is about to save.</param>
    /// <param name="rows">The rows.</param>
    /// <param name="fingerprint">The effective ruleset's identity they were produced under.</param>
    public static void WriteRoundFacts(this DemoCacheRecord record, RoundFactsRows rows, string fingerprint)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(rows);
        record.RoundFacts = rows;
        record.SetStamp(new PackStamp(FacetId, rows.Schema, fingerprint) { ComputedAtTicks = DateTime.UtcNow.Ticks });
    }

    /// <summary>
    ///     The scoreboard round of each round number, for <see cref="DemoCacheIndexEntry.MatchRounds" />: entry
    ///     <c>n - 1</c> holds round <c>n</c>'s match round, 0 when it has none. Rounds without rows (warmup, a knife
    ///     round) are 0. When two rounds claim one match round, the match restarted over the earlier: the later one
    ///     keeps it. Empty when a row has no match round to read, so no round is told apart from the rest. Null when
    ///     there are no rows.
    /// </summary>
    /// <param name="rows">The demo's rows, or null.</param>
    public static int[]? MatchRoundsOf(RoundFactsRows? rows) => rows is null ? null : MatchRoundsOfRounds(rows.Rounds);

    /// <summary>The <see cref="MatchRoundsOf" /> map of a demo's round rows.</summary>
    /// <param name="rounds">The demo's rows.</param>
    public static int[] MatchRoundsOfRounds(IReadOnlyList<RoundFacts> rounds)
    {
        ArgumentNullException.ThrowIfNull(rounds);
        if (rounds.Any(r => r.Number >= 1 && r.MatchRoundNumber is null))
        {
            return [];
        }

        int last = rounds.Count == 0 ? 0 : rounds.Max(r => r.Number);
        int[] map = new int[Math.Max(0, last)];
        HashSet<int> taken = [];
        foreach (RoundFacts round in rounds.OrderByDescending(r => r.Number))
        {
            if (round.Number >= 1 && round.MatchRoundNumber is { } match and > 0 && taken.Add(match))
            {
                map[round.Number - 1] = match;
            }
        }

        return map;
    }

    /// <summary>
    ///     The number to show for a round: its scoreboard round from a <see cref="MatchRoundsOf" /> map, else the
    ///     round number itself.
    /// </summary>
    /// <param name="matchRounds">The demo's map, or null without Round Facts.</param>
    /// <param name="round">The round number.</param>
    public static int ShownRound(this int[]? matchRounds, int round) =>
        MatchRoundIn(matchRounds, round) is > 0 and var match ? match : round;

    /// <summary>
    ///     A highlight title naming the scoreboard round: the highlight rules end their titles with
    ///     <c>(round {round.number})</c>, which the engine fills with the round number.
    /// </summary>
    /// <param name="matchRounds">The demo's map, or null without Round Facts.</param>
    /// <param name="title">The rendered title.</param>
    /// <param name="round">The highlight's round number.</param>
    public static string WithShownRound(this int[]? matchRounds, string title, int round)
    {
        ArgumentNullException.ThrowIfNull(title);
        int shown = matchRounds.ShownRound(round);
        return shown == round
            ? title
            : title.Replace(string.Create(CultureInfo.InvariantCulture, $"(round {round})"),
                string.Create(CultureInfo.InvariantCulture, $"(round {shown})"), StringComparison.Ordinal);
    }

    /// <summary>
    ///     A round's scoreboard round from a <see cref="MatchRoundsOf" /> map: 0 when the map says it is no match
    ///     round, null without a map, for a round below 1 or for one past the map's end, which it says nothing about.
    /// </summary>
    /// <param name="matchRounds">The demo's map, or null without Round Facts.</param>
    /// <param name="round">The round number.</param>
    public static int? MatchRoundIn(int[]? matchRounds, int round) => matchRounds is not { } map || round < 1
        ? null
        : round <= map.Length
            ? map[round - 1]
            : null;

    /// <summary>The round facts stamp, or null when none were written.</summary>
    /// <param name="entry">The index row.</param>
    public static PackStamp? RoundFactsStamp(this DemoCacheIndexEntry entry) => entry.Stamp(FacetId);

    /// <summary>The round facts stamp, or null when none were written.</summary>
    /// <param name="record">The record.</param>
    public static PackStamp? RoundFactsStamp(this DemoCacheRecord record) => record.Stamp(FacetId);

    /// <summary>True when the row carries round facts at any schema: the input the round index and the suggestions need.</summary>
    /// <param name="entry">The index row.</param>
    public static bool HasRoundFacts(this DemoCacheIndexEntry entry) =>
        entry.RoundFactsStamp() is { Schema: > 0, Fingerprint: not null };

    /// <summary>
    ///     Are the round facts current under <paramref name="fingerprint" />? Rows written at another
    ///     schema or another ruleset identity are stale; a null fingerprint means there is no
    ///     <c>round_facts</c> ruleset to run, so nothing can be current.
    /// </summary>
    /// <param name="entry">The index row.</param>
    /// <param name="fingerprint">The effective ruleset's fingerprint, or null when there is none.</param>
    public static bool IsRoundFactsCurrent(this DemoCacheIndexEntry entry, string? fingerprint) =>
        fingerprint is not null && entry.IsPackCurrent(FacetId, Schema, fingerprint);

    /// <summary>As <see cref="IsRoundFactsCurrent(DemoCacheIndexEntry, string?)" />, on the record.</summary>
    /// <param name="record">The record.</param>
    /// <param name="fingerprint">The effective ruleset's fingerprint, or null when there is none.</param>
    public static bool IsRoundFactsCurrent(this DemoCacheRecord record, string? fingerprint) =>
        fingerprint is not null && record.IsPackCurrent(FacetId, Schema, fingerprint);

    /// <summary>
    ///     Does this demo want the round facts evaluator? Derived, and false whenever there is no ruleset to
    ///     run: the rows are an output of that ruleset, so its absence is "nothing to do", never "everything
    ///     is stale".
    /// </summary>
    /// <param name="entry">The index row.</param>
    /// <param name="fingerprint">The effective ruleset's fingerprint, or null when there is none.</param>
    public static bool NeedsRoundFacts(this DemoCacheIndexEntry entry, string? fingerprint) =>
        fingerprint is not null && !entry.IsRoundFactsCurrent(fingerprint);

    /// <summary>As <see cref="NeedsRoundFacts(DemoCacheIndexEntry, string?)" />, on the record.</summary>
    /// <param name="record">The record.</param>
    /// <param name="fingerprint">The effective ruleset's fingerprint, or null when there is none.</param>
    public static bool NeedsRoundFacts(this DemoCacheRecord record, string? fingerprint) =>
        fingerprint is not null && !record.IsRoundFactsCurrent(fingerprint);
}
