using System.Collections.Generic;

namespace MediaBrowser.Controller.Federation;

/// <summary>
/// The totals of the last successful sync of a peer.
/// </summary>
public class FederationSyncSummary
{
    /// <summary>
    /// Gets or sets the number of available movies.
    /// </summary>
    public int MovieCount { get; set; }

    /// <summary>
    /// Gets or sets the number of available episodes.
    /// </summary>
    public int EpisodeCount { get; set; }

    /// <summary>
    /// Gets or sets the number of items that were added.
    /// </summary>
    public int AddedCount { get; set; }

    /// <summary>
    /// Gets or sets the number of items that were removed.
    /// </summary>
    public int RemovedCount { get; set; }

    /// <summary>
    /// Gets or sets the number of skipped items by <see cref="FederationSkipReason"/>.
    /// </summary>
    public IReadOnlyDictionary<string, int> SkippedCounts { get; set; } = new Dictionary<string, int>();
}
