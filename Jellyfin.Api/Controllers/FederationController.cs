using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Net.Http;
using System.Net.Mime;
using System.Threading.Tasks;
using Jellyfin.Api.Attributes;
using Jellyfin.Api.Models.FederationDtos;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Federation;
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

    /// <summary>
    /// Initializes a new instance of the <see cref="FederationController"/> class.
    /// </summary>
    /// <param name="federationManager">Instance of the <see cref="IFederationManager"/> interface.</param>
    public FederationController(IFederationManager federationManager)
    {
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

        var contentType = headers.ContentType?.ToString() ?? MediaTypeNames.Application.Octet;
        if (HttpMethods.IsHead(Request.Method))
        {
            Response.ContentType = contentType;
            return new EmptyResult();
        }

        return new FileStreamResult(await response.Content.ReadAsStreamAsync(HttpContext.RequestAborted).ConfigureAwait(false), contentType);
    }
}
