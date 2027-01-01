using System;
using Jellyfin.Data.Enums;

namespace MediaBrowser.Controller.Federation;

/// <summary>
/// The result of the last sync for one movie or episode of a peer.
/// </summary>
public class FederationSyncItem
{
    /// <summary>
    /// Gets or sets the id on the peer.
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// Gets or sets the id of the show on the peer.
    /// </summary>
    public Guid? SeriesId { get; set; }

    /// <summary>
    /// Gets or sets the type, either a movie or an episode.
    /// </summary>
    public BaseItemKind Type { get; set; }

    /// <summary>
    /// Gets or sets the name.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// Gets or sets the production year.
    /// </summary>
    public int? ProductionYear { get; set; }

    /// <summary>
    /// Gets or sets the name of the show.
    /// </summary>
    public string? SeriesName { get; set; }

    /// <summary>
    /// Gets or sets the season number.
    /// </summary>
    public int? ParentIndexNumber { get; set; }

    /// <summary>
    /// Gets or sets the episode number.
    /// </summary>
    public int? IndexNumber { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the last sync added the item.
    /// </summary>
    public bool IsNew { get; set; }

    /// <summary>
    /// Gets or sets the reason for skipping the item, or <c>null</c> if it is available.
    /// </summary>
    public FederationSkipReason? SkipReason { get; set; }

    /// <summary>
    /// Gets or sets the generated file on this server, if the item is available.
    /// </summary>
    public string? Path { get; set; }

    /// <summary>
    /// Gets or sets the file on this server that made the item unnecessary.
    /// </summary>
    public string? ExistingPath { get; set; }

    /// <summary>
    /// Gets or sets the name of the connected server that already provides the item.
    /// </summary>
    public string? ExistingServer { get; set; }
}
