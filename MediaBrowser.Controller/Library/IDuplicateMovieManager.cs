using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;

namespace MediaBrowser.Controller.Library;

/// <summary>
/// Finds and removes movies that are in the libraries more than once.
/// </summary>
public interface IDuplicateMovieManager
{
    /// <summary>
    /// Gets the movies that are in the libraries more than once. Copies that are grouped as versions count as one.
    /// </summary>
    /// <param name="user">The user who wants to remove copies, or <c>null</c> to not check permissions.</param>
    /// <returns>The groups.</returns>
    IReadOnlyList<DuplicateMovieGroup> GetGroups(User? user);

    /// <summary>
    /// Deletes copies of a movie. Copies of connected servers are hidden, so that the next sync does not add them again.
    /// Nothing is deleted if one of the copies cannot be deleted safely.
    /// </summary>
    /// <param name="keepIds">The ids of the copies to keep. The first one takes over the watched state and the places in collections and playlists.</param>
    /// <param name="removeIds">The ids of the copies to delete.</param>
    /// <param name="user">The user who deletes them, or <c>null</c> to not check permissions.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The result, or <c>null</c> if these movies are not copies of each other.</returns>
    Task<DuplicateRemovalResult?> RemoveAsync(IReadOnlyList<Guid> keepIds, IReadOnlyList<Guid> removeIds, User? user, CancellationToken cancellationToken);

    /// <summary>
    /// Remembers that movies are not copies of each other, or forgets it.
    /// </summary>
    /// <param name="ids">The ids of all movies in the group.</param>
    /// <param name="isIgnored">Whether to ignore the group.</param>
    void SetIgnored(IReadOnlyList<Guid> ids, bool isIgnored);
}
