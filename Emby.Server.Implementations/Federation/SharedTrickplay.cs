using System;
using System.Collections.Generic;
using MediaBrowser.Model.Dto;

namespace Emby.Server.Implementations.Federation;

/// <summary>
/// The preview thumbnails that a peer has for an item. Only this description is stored, the images stay there.
/// </summary>
/// <param name="SourceId">The id of the media source on the peer.</param>
/// <param name="Widths">The available widths.</param>
internal sealed record SharedTrickplay(Guid SourceId, Dictionary<int, TrickplayInfoDto> Widths);
