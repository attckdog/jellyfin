using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Federation;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaSegments;

namespace Emby.Server.Implementations.Federation;

/// <summary>
/// Takes intro, credits and other segments of shared items from the server that owns them.
/// </summary>
public class FederationSegmentProvider : IMediaSegmentProvider
{
    private readonly IFederationManager _federationManager;
    private readonly ILibraryManager _libraryManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="FederationSegmentProvider"/> class.
    /// </summary>
    /// <param name="federationManager">The federation manager.</param>
    /// <param name="libraryManager">The library manager.</param>
    public FederationSegmentProvider(IFederationManager federationManager, ILibraryManager libraryManager)
    {
        _federationManager = federationManager;
        _libraryManager = libraryManager;
    }

    /// <inheritdoc />
    public string Name => FederationMediaSource.SegmentProviderName;

    /// <inheritdoc />
    public async Task<IReadOnlyList<MediaSegmentDto>> GetMediaSegments(MediaSegmentGenerationRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var item = _libraryManager.GetItemById(request.ItemId);

        // Other versions can have another length, so the times would be wrong
        if (item is null or Video { PrimaryVersionId: not null } || !FederationMediaSource.TryGetRemoteId(item, out var peerId, out var remoteId))
        {
            return [];
        }

        // Keep what is known while the other server is offline
        var segments = await _federationManager.GetSegmentsAsync(peerId, remoteId, cancellationToken).ConfigureAwait(false);
        return segments is null
            ? request.ExistingSegments
            : segments
                .Where(i => i.StartTicks >= 0 && i.EndTicks > i.StartTicks)
                .Select(i => new MediaSegmentDto
                {
                    Id = Guid.NewGuid(),
                    ItemId = request.ItemId,
                    Type = i.Type,
                    StartTicks = i.StartTicks,
                    EndTicks = i.EndTicks
                })
                .ToList();
    }

    /// <inheritdoc />
    public ValueTask<bool> Supports(BaseItem item)
        => ValueTask.FromResult(FederationMediaSource.IsFederated(item));

    /// <inheritdoc />
    public Task CleanupExtractedData(Guid itemId, CancellationToken cancellationToken) => Task.CompletedTask;
}
