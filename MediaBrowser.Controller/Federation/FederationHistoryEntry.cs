using System;

namespace MediaBrowser.Controller.Federation;

/// <summary>
/// A sync that changed something or failed.
/// </summary>
public class FederationHistoryEntry
{
    /// <summary>
    /// Gets or sets the time.
    /// </summary>
    public DateTime DateUtc { get; set; }

    /// <summary>
    /// Gets or sets the number of added items.
    /// </summary>
    public int AddedCount { get; set; }

    /// <summary>
    /// Gets or sets the number of removed items.
    /// </summary>
    public int RemovedCount { get; set; }

    /// <summary>
    /// Gets or sets the error, if the sync failed.
    /// </summary>
    public string? Error { get; set; }
}
