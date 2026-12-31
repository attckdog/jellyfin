using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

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
