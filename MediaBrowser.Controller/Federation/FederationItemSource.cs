using System.Collections.Generic;

namespace MediaBrowser.Controller.Federation;

/// <summary>
/// Describes where a shared item comes from.
/// </summary>
public class FederationItemSource
{
    /// <summary>
    /// Gets or sets the name of the connected server.
    /// </summary>
    public string ServerName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether the server can be reached, so that the item can be played.
    /// </summary>
    public bool IsOnline { get; set; }

    /// <summary>
    /// Gets or sets the other servers that have the item and are used if this one is offline or busy.
    /// </summary>
    public IReadOnlyList<FederationItemSource> Backups { get; set; } = [];
}
