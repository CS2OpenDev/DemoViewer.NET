#region

using DemoViewer.NET.Services.DemoCache;
using DemoViewer.NET.Services.Facts;

#endregion

namespace DemoViewer.NET.Services.DemoProcessing;

/// <summary>
///     Fills in <see cref="DemoCacheIndexEntry.MatchRounds" /> on rows written before the index carried it. The pass
///     itself does nothing: wanting a demo makes the runner read its record, and the runner refreshes a row that
///     lacks the map from the record it read. Rows written since carry the map from their first write.
/// </summary>
public sealed class MatchRoundsPass : IRecordPass
{
    /// <summary>The pass id.</summary>
    public const string PassId = "match-rounds";

    public string Id => PassId;

    public bool Wants(DemoCacheIndexEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.MatchRounds is null && entry.HasRoundFacts();
    }

    public void Run(DemoCacheRecord record, CancellationToken cancellationToken)
    {
    }
}
