using System.Collections.Generic;
using MediaBrowser.Model.Dto;

namespace Emby.Server.Implementations.Federation;

/// <summary>
/// The cast and crew of an item of a peer. Loading it is by far the slowest part for the peer.
/// </summary>
/// <param name="Etag">The version of the item that it belongs to.</param>
/// <param name="People">The cast and crew.</param>
internal sealed record CachedPeople(string Etag, IReadOnlyList<BaseItemPerson> People);
