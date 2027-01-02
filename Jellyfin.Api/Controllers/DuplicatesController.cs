using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Api.Extensions;
using Jellyfin.Api.Models.DuplicateDtos;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Extensions;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Api.Controllers;

/// <summary>
/// Finds and removes duplicates in the libraries.
/// </summary>
[Authorize(Policy = Policies.RequiresElevation)]
public class DuplicatesController : BaseJellyfinApiController
{
    private readonly IDuplicateMovieManager _duplicateMovieManager;
    private readonly IUserManager _userManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="DuplicatesController"/> class.
    /// </summary>
    /// <param name="duplicateMovieManager">Instance of the <see cref="IDuplicateMovieManager"/> interface.</param>
    /// <param name="userManager">Instance of the <see cref="IUserManager"/> interface.</param>
    public DuplicatesController(IDuplicateMovieManager duplicateMovieManager, IUserManager userManager)
    {
        _duplicateMovieManager = duplicateMovieManager;
        _userManager = userManager;
    }

    /// <summary>
    /// Gets the movies that are in the libraries more than once.
    /// </summary>
    /// <response code="200">Groups returned.</response>
    /// <returns>The groups of copies.</returns>
    [HttpGet("Movies")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<IEnumerable<DuplicateMovieGroup>> GetDuplicateMovies()
        => Ok<DuplicateMovieGroup>(_duplicateMovieManager.GetGroups(GetCurrentUser()));

    /// <summary>
    /// Deletes copies of a movie from the library and the disk. Shared copies of connected servers are hidden instead.
    /// </summary>
    /// <param name="request">The copies to keep and to delete.</param>
    /// <response code="200">The result, which can contain a reason for not deleting everything.</response>
    /// <response code="404">The movies are not copies of each other.</response>
    /// <returns>The result.</returns>
    [HttpPost("Movies/Remove")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<DuplicateRemovalResult>> RemoveDuplicateMovies([FromBody, Required] RemoveDuplicatesDto request)
    {
        // Not the token of the request, because closing the page must not stop this halfway
        var result = await _duplicateMovieManager
            .RemoveAsync(request.KeepIds, request.RemoveIds, GetCurrentUser(), CancellationToken.None)
            .ConfigureAwait(false);
        return result is null ? NotFound() : result;
    }

    /// <summary>
    /// Sets whether movies are different ones although they seem to be the same.
    /// </summary>
    /// <param name="ids">The ids of all movies in the group.</param>
    /// <param name="isIgnored">Whether to ignore the group.</param>
    /// <response code="204">Saved.</response>
    /// <returns>A <see cref="NoContentResult"/>.</returns>
    [HttpPost("Movies/Ignored")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public ActionResult SetDuplicateMoviesIgnored([FromBody, Required] IReadOnlyList<Guid> ids, [FromQuery] bool isIgnored = true)
    {
        _duplicateMovieManager.SetIgnored(ids, isIgnored);
        return NoContent();
    }

    // Api keys have no user and may delete everything
    private User? GetCurrentUser()
    {
        var userId = User.GetUserId();
        return userId.IsEmpty() ? null : _userManager.GetUserById(userId);
    }
}
