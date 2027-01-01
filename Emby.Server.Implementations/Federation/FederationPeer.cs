using System;
using System.Collections.Generic;
using MediaBrowser.Controller.Federation;

namespace Emby.Server.Implementations.Federation;

/// <summary>
/// A persisted peer.
/// </summary>
internal sealed class FederationPeer
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Url { get; set; } = string.Empty;

    public string ServerId { get; set; } = string.Empty;

    public Guid UserId { get; set; }

    public string AccessToken { get; set; } = string.Empty;

    public DateTime? LastSyncUtc { get; set; }

    public string? LastError { get; set; }

    public int ItemCount { get; set; }

    public FederationSyncSummary? LastSyncSummary { get; set; }

    public bool IsLoginExpired { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the last sync found nothing, although there were items before.
    /// </summary>
    public bool WasEmpty { get; set; }

    public IReadOnlyList<FederationHistoryEntry> History { get; set; } = [];

    public IReadOnlyList<Guid> ExcludedLibraryIds { get; set; } = [];

    /// <summary>
    /// Gets or sets the excluded libraries that the last successful sync applied.
    /// </summary>
    public IReadOnlyList<Guid> SyncedExcludedLibraryIds { get; set; } = [];

    public IReadOnlyList<Guid> HiddenItemIds { get; set; } = [];
}
