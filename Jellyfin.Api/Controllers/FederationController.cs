using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Net.Http;
using System.Net.Mime;
using System.Threading.Tasks;
using Jellyfin.Api.Attributes;
using Jellyfin.Api.Extensions;
using Jellyfin.Api.Models.FederationDtos;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Federation;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Api.Controllers;

/// <summary>
/// Manages connected Jellyfin servers.
/// </summary>
public class FederationController : BaseJellyfinApiController
{
    private readonly IFederationManager _federationManager;
    private readonly ILibraryManager _libraryManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="FederationController"/> class.
    /// </summary>
    /// <param name="federationManager">Instance of the <see cref="IFederationManager"/> interface.</param>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    public FederationController(IFederationManager federationManager, ILibraryManager libraryManager)
    {
        _libraryManager = libraryManager;
        _federationManager = federationManager;
    }

    /// <summary>
    /// Gets the connected servers.
    /// </summary>
    /// <response code="200">Servers returned.</response>
    /// <returns>The connected servers.</returns>
    [HttpGet("Peers")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<IEnumerable<FederationPeerInfo>> GetPeers()
        => Ok<FederationPeerInfo>(_federationManager.GetPeers());

    /// <summary>
    /// Connects another server, or renews the login of a connected one.
    /// </summary>
    /// <param name="request">The server and the user to sign in with.</param>
    /// <response code="200">Server connected.</response>
    /// <response code="400">The request is invalid.</response>
    /// <response code="502">The server could not be reached or refused the login.</response>
    /// <returns>The connected server.</returns>
    [HttpPost("Peers")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public async Task<ActionResult<FederationPeerInfo>> AddPeer([FromBody, Required] AddFederationPeerDto request)
    {
        try
        {
            return await _federationManager.AddPeerAsync(
                request.Name,
                request.Url,
                request.Username,
                request.Password,
                HttpContext.RequestAborted).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }
        catch (HttpRequestException ex)
        {
            return StatusCode(StatusCodes.Status502BadGateway, ex.Message);
        }
    }

    /// <summary>
    /// Disconnects a server.
    /// </summary>
    /// <param name="peerId">The id of the connected server.</param>
    /// <response code="204">Server disconnected.</response>
    /// <response code="404">Server not found.</response>
    /// <returns>A <see cref="NoContentResult"/> or <see cref="NotFoundResult"/>.</returns>
    [HttpDelete("Peers/{peerId}")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> RemovePeer([FromRoute, Required] Guid peerId)
        => await _federationManager.RemovePeerAsync(peerId, HttpContext.RequestAborted).ConfigureAwait(false)
            ? NoContent()
            : NotFound();

    /// <summary>
    /// Gets what the last successful sync did with each movie and episode of a connected server.
    /// </summary>
    /// <param name="peerId">The id of the connected server.</param>
    /// <param name="isSkipped">Optional. Only skipped or only available items.</param>
    /// <param name="isNew">Optional. Only items that were or were not added by the last sync.</param>
    /// <param name="searchTerm">Optional. Text in the name of the item or its show.</param>
    /// <param name="startIndex">Optional. The index of the first item.</param>
    /// <param name="limit">Optional. The maximum number of items.</param>
    /// <response code="200">Items returned.</response>
    /// <response code="404">Server not found.</response>
    /// <returns>The items.</returns>
    [HttpGet("Peers/{peerId}/SyncReport")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<QueryResult<FederationSyncItem>> GetSyncReport(
        [FromRoute, Required] Guid peerId,
        [FromQuery] bool? isSkipped,
        [FromQuery] bool? isNew,
        [FromQuery] string? searchTerm,
        [FromQuery, Range(0, int.MaxValue)] int startIndex = 0,
        [FromQuery, Range(1, 1000)] int limit = 100)
        => _federationManager.GetSyncReport(peerId, isSkipped, isNew, searchTerm, startIndex, limit) is { } report
            ? report
            : NotFound();

    /// <summary>
    /// Gets the movie and show libraries that a connected server shares.
    /// </summary>
    /// <param name="peerId">The id of the connected server.</param>
    /// <response code="200">Libraries returned.</response>
    /// <response code="404">Server not found.</response>
    /// <response code="502">The server could not be reached.</response>
    /// <returns>The libraries.</returns>
    [HttpGet("Peers/{peerId}/Libraries")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public async Task<ActionResult<IEnumerable<FederationLibrary>>> GetLibraries([FromRoute, Required] Guid peerId)
    {
        try
        {
            return await _federationManager.GetLibrariesAsync(peerId, HttpContext.RequestAborted).ConfigureAwait(false) is { } libraries
                ? Ok<FederationLibrary>(libraries)
                : NotFound();
        }
        catch (HttpRequestException ex)
        {
            return StatusCode(StatusCodes.Status502BadGateway, ex.Message);
        }
    }

    /// <summary>
    /// Sets the libraries of a connected server to leave out. The next sync applies the change.
    /// </summary>
    /// <param name="peerId">The id of the connected server.</param>
    /// <param name="libraryIds">The ids of the libraries on that server.</param>
    /// <response code="204">Libraries set.</response>
    /// <response code="404">Server not found.</response>
    /// <returns>A <see cref="NoContentResult"/> or <see cref="NotFoundResult"/>.</returns>
    [HttpPost("Peers/{peerId}/ExcludedLibraries")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult SetExcludedLibraries([FromRoute, Required] Guid peerId, [FromBody, Required] IReadOnlyList<Guid> libraryIds)
        => _federationManager.SetExcludedLibraries(peerId, libraryIds) ? NoContent() : NotFound();

    /// <summary>
    /// Hides a movie, show or episode of a connected server. The next sync applies the change.
    /// </summary>
    /// <param name="peerId">The id of the connected server.</param>
    /// <param name="itemId">The item id on that server.</param>
    /// <response code="204">Item hidden.</response>
    /// <response code="404">Server not found.</response>
    /// <returns>A <see cref="NoContentResult"/> or <see cref="NotFoundResult"/>.</returns>
    [HttpPost("Peers/{peerId}/HiddenItems/{itemId}")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult HideItem([FromRoute, Required] Guid peerId, [FromRoute, Required] Guid itemId)
        => _federationManager.SetHidden(peerId, itemId, true) ? NoContent() : NotFound();

    /// <summary>
    /// Shows a hidden movie, show or episode again. The next sync applies the change.
    /// </summary>
    /// <param name="peerId">The id of the connected server.</param>
    /// <param name="itemId">The item id on that server.</param>
    /// <response code="204">Item no longer hidden.</response>
    /// <response code="404">Server not found.</response>
    /// <returns>A <see cref="NoContentResult"/> or <see cref="NotFoundResult"/>.</returns>
    [HttpDelete("Peers/{peerId}/HiddenItems/{itemId}")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult UnhideItem([FromRoute, Required] Guid peerId, [FromRoute, Required] Guid itemId)
        => _federationManager.SetHidden(peerId, itemId, false) ? NoContent() : NotFound();

    /// <summary>
    /// Gets the connected server that an item comes from, and whether it can be reached.
    /// </summary>
    /// <param name="itemId">The item id on this server.</param>
    /// <response code="200">Source returned.</response>
    /// <response code="404">Item not found, or not from a connected server.</response>
    /// <returns>The source.</returns>
    [HttpGet("Items/{itemId}/Source")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<FederationItemSource>> GetItemSource([FromRoute, Required] Guid itemId)
    {
        var item = _libraryManager.GetItemById<BaseItem>(itemId, User.GetUserId());
        return item is not null && await _federationManager.GetItemSourceAsync(item, HttpContext.RequestAborted).ConfigureAwait(false) is { } source
            ? source
            : NotFound();
    }

    /// <summary>
    /// Streams a file from a connected server. Used by this server and its encoder, authorized by the signature.
    /// </summary>
    /// <param name="peerId">The id of the connected server.</param>
    /// <param name="itemId">The item id on that server.</param>
    /// <param name="signature">The signature.</param>
    /// <response code="200">File returned.</response>
    /// <response code="206">Part of the file returned.</response>
    /// <response code="404">Unknown server or invalid signature.</response>
    /// <response code="502">The server could not be reached.</response>
    /// <returns>The file.</returns>
    [HttpGet("Stream/{peerId}/{itemId}")]
    [HttpHead("Stream/{peerId}/{itemId}", Name = "HeadFederationStream")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status206PartialContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    [ProducesFile(MediaTypeNames.Application.Octet)]
    public async Task<ActionResult> GetStream([FromRoute, Required] Guid peerId, [FromRoute, Required] Guid itemId, [FromQuery, Required] string signature)
    {
        HttpResponseMessage? response;
        try
        {
            response = await _federationManager.OpenStreamAsync(
                peerId,
                itemId,
                signature,
                HttpMethods.IsHead(Request.Method) ? HttpMethod.Head : HttpMethod.Get,
                Request.Headers.Range,
                HttpContext.RequestAborted).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return StatusCode(StatusCodes.Status502BadGateway);
        }

        if (response is null)
        {
            return NotFound();
        }

        HttpContext.Response.RegisterForDispose(response);
        Response.StatusCode = (int)response.StatusCode;
        if (!response.IsSuccessStatusCode)
        {
            return new EmptyResult();
        }

        var headers = response.Content.Headers;
        Response.ContentLength = headers.ContentLength;
        Response.Headers[HeaderNames.AcceptRanges] = "bytes";
        if (headers.ContentRange is not null)
        {
            Response.Headers[HeaderNames.ContentRange] = headers.ContentRange.ToString();
        }

        // The other server must not be able to send a web page that runs with the login of this one
        var contentType = headers.ContentType?.MediaType is { } type
            && (type.StartsWith("video/", StringComparison.OrdinalIgnoreCase) || type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
                ? type
                : MediaTypeNames.Application.Octet;
        if (HttpMethods.IsHead(Request.Method))
        {
            Response.ContentType = contentType;
            return new EmptyResult();
        }

        return new FileStreamResult(await response.Content.ReadAsStreamAsync(HttpContext.RequestAborted).ConfigureAwait(false), contentType);
    }
}
