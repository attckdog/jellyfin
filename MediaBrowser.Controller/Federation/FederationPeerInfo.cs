using System;
using System.Collections.Generic;

namespace MediaBrowser.Controller.Federation;

/// <summary>
/// Describes a connected server. Never contains credentials.
/// </summary>
public class FederationPeerInfo
{
    /// <summary>
    /// Gets or sets the local identifier of the peer.
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// Gets or sets the display name.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the base url of the peer.
    /// </summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the folder to add to a movie library.
    /// </summary>
    public string MoviesPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the folder to add to a show library.
    /// </summary>
    public string ShowsPath { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the time of the last successful sync.
    /// </summary>
    public DateTime? LastSyncUtc { get; set; }

    /// <summary>
    /// Gets or sets the error of the last sync, if it failed.
    /// </summary>
    public string? LastError { get; set; }

    /// <summary>
    /// Gets or sets the number of movies and episodes available from the peer.
    /// </summary>
    public int ItemCount { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the peer is being synchronized right now.
    /// </summary>
    public bool IsSyncing { get; set; }

    /// <summary>
    /// Gets or sets the totals of the last successful sync.
    /// </summary>
    public FederationSyncSummary? LastSyncSummary { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the peer no longer accepts the stored login.
    /// </summary>
    public bool IsLoginExpired { get; set; }

    /// <summary>
    /// Gets or sets the last syncs that changed something or failed, newest first.
    /// </summary>
    public IReadOnlyList<FederationHistoryEntry> History { get; set; } = [];
}
