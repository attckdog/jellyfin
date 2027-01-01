namespace MediaBrowser.Controller.Federation;

/// <summary>
/// Why an item of a peer was not made available.
/// </summary>
public enum FederationSkipReason
{
    /// <summary>
    /// This server has its own copy.
    /// </summary>
    AlreadyOwned = 0,

    /// <summary>
    /// Another connected server already provides it.
    /// </summary>
    OnOtherServer = 1,

    /// <summary>
    /// The peer itself gets it from another server.
    /// </summary>
    NotOwnedByPeer = 2,

    /// <summary>
    /// The peer has a second copy of the same episode.
    /// </summary>
    DuplicateOnPeer = 3,

    /// <summary>
    /// The episode has no episode number.
    /// </summary>
    MissingEpisodeNumber = 4,

    /// <summary>
    /// The show of the episode is unknown or not shared.
    /// </summary>
    MissingSeries = 5,

    /// <summary>
    /// An administrator of this server does not want it.
    /// </summary>
    Hidden = 6
}
