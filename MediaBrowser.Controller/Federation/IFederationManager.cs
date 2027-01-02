using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaSegments;
using MediaBrowser.Model.Querying;

namespace MediaBrowser.Controller.Federation;

/// <summary>
/// Makes the content of other Jellyfin servers available on this server.
/// </summary>
public interface IFederationManager
{
    /// <summary>
    /// Gets the connected peers.
    /// </summary>
    /// <returns>The peers.</returns>
    IReadOnlyList<FederationPeerInfo> GetPeers();

    /// <summary>
    /// Signs in to another server and stores the resulting access token. The password is not stored.
    /// If the server is already connected, its login, name and url are updated.
    /// </summary>
    /// <param name="name">The display name.</param>
    /// <param name="url">The base url of the server.</param>
    /// <param name="username">The user name on that server.</param>
    /// <param name="password">The password on that server.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The new peer.</returns>
    Task<FederationPeerInfo> AddPeerAsync(string name, string url, string username, string password, CancellationToken cancellationToken);

    /// <summary>
    /// Removes a peer and its generated mirror folder.
    /// </summary>
    /// <param name="peerId">The peer id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><c>true</c> if the peer existed.</returns>
    Task<bool> RemovePeerAsync(Guid peerId, CancellationToken cancellationToken);

    /// <summary>
    /// Synchronizes the catalogs of all peers.
    /// </summary>
    /// <param name="progress">The progress.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    Task SyncAsync(IProgress<double> progress, CancellationToken cancellationToken);

    /// <summary>
    /// Gets what the last successful sync did with each movie and episode of a peer.
    /// </summary>
    /// <param name="peerId">The peer id.</param>
    /// <param name="isSkipped">Optional. Only skipped or only available items.</param>
    /// <param name="isNew">Optional. Only items that were or were not added by the last sync.</param>
    /// <param name="searchTerm">Optional. Text in the name of the item or its show.</param>
    /// <param name="startIndex">The index of the first item.</param>
    /// <param name="limit">The maximum number of items.</param>
    /// <returns>The items, or <c>null</c> if the peer does not exist.</returns>
    QueryResult<FederationSyncItem>? GetSyncReport(Guid peerId, bool? isSkipped, bool? isNew, string? searchTerm, int startIndex, int limit);

    /// <summary>
    /// Gets the intro, credits and other segments of a remote item.
    /// </summary>
    /// <param name="peerId">The peer id.</param>
    /// <param name="itemId">The item id on the peer.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The segments, or <c>null</c> if the peer could not provide an answer.</returns>
    Task<IReadOnlyList<MediaSegmentDto>?> GetSegmentsAsync(Guid peerId, Guid itemId, CancellationToken cancellationToken);

    /// <summary>
    /// Gets the movie and show libraries that a peer shares.
    /// </summary>
    /// <param name="peerId">The peer id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The libraries, or <c>null</c> if the peer does not exist.</returns>
    Task<IReadOnlyList<FederationLibrary>?> GetLibrariesAsync(Guid peerId, CancellationToken cancellationToken);

    /// <summary>
    /// Sets the libraries to leave out. The next sync applies the change.
    /// </summary>
    /// <param name="peerId">The peer id.</param>
    /// <param name="libraryIds">The ids of the libraries on the peer.</param>
    /// <returns><c>true</c> if the peer exists.</returns>
    bool SetExcludedLibraries(Guid peerId, IReadOnlyList<Guid> libraryIds);

    /// <summary>
    /// Hides a movie, show or episode of a peer, or shows it again. The next sync applies the change.
    /// </summary>
    /// <param name="peerId">The peer id.</param>
    /// <param name="itemId">The item id on the peer.</param>
    /// <param name="isHidden">Whether to hide the item.</param>
    /// <returns><c>true</c> if the peer exists.</returns>
    bool SetHidden(Guid peerId, Guid itemId, bool isHidden);

    /// <summary>
    /// Gets the server of a shared item, and whether it can be reached. The answer can be up to a minute old.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The source, or <c>null</c> if the item does not come from a connected server.</returns>
    Task<FederationItemSource?> GetItemSourceAsync(BaseItem item, CancellationToken cancellationToken);

    /// <summary>
    /// Checks whether the segments of a shared item were never requested from its server.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <returns><c>true</c> if the item is shared and its segments are not known yet.</returns>
    bool NeedsSegments(BaseItem item);

    /// <summary>
    /// Remembers for which items the segments were received, so that they are not requested after every scan.
    /// </summary>
    void SaveLoadedSegments();

    /// <summary>
    /// Gets the preview thumbnails that the connected server has for a shared item.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <returns>The thumbnails by width, or <c>null</c> if there are none.</returns>
    IReadOnlyDictionary<int, TrickplayInfoDto>? GetTrickplay(BaseItem item);

    /// <summary>
    /// Gets an image with preview thumbnails from the connected server.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <param name="width">The width of a thumbnail.</param>
    /// <param name="index">The index of the image.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The JPEG image, or <c>null</c> if it is not available.</returns>
    Task<byte[]?> GetTrickplayTileAsync(BaseItem item, int width, int index, CancellationToken cancellationToken);

    /// <summary>
    /// Chooses the server to play an item from. The choice stays the same while the item is played.
    /// </summary>
    /// <param name="url">The stream url of the item.</param>
    /// <param name="isStart">Whether playback starts now, so that it is fine to choose again.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The other server, or <c>null</c> to play from the usual one.</returns>
    Task<FederationRoute?> RouteAsync(string url, bool isStart, CancellationToken cancellationToken);

    /// <summary>
    /// Reports that a chosen file cannot be played, so that another one is chosen.
    /// </summary>
    /// <param name="route">The route.</param>
    void ReportFailure(FederationRoute route);

    /// <summary>
    /// Reports that an item is being played or was stopped, so that the choice of the server lasts exactly as long.
    /// </summary>
    /// <param name="url">The stream url of the item.</param>
    /// <param name="isEnded">Whether nobody plays it anymore.</param>
    void ReportPlayback(string? url, bool isEnded);

    /// <summary>
    /// Opens the original file of a remote item.
    /// </summary>
    /// <param name="peerId">The peer id.</param>
    /// <param name="itemId">The item id on the peer.</param>
    /// <param name="signature">The signature of the url.</param>
    /// <param name="method">The http method.</param>
    /// <param name="range">The requested range header.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The response of the peer, or <c>null</c> if the signature or the peer is invalid.</returns>
    Task<HttpResponseMessage?> OpenStreamAsync(Guid peerId, Guid itemId, string signature, HttpMethod method, string? range, CancellationToken cancellationToken);
}
