using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Federation;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;

namespace Emby.Server.Implementations.Federation;

/// <summary>
/// Gets intro and credits markers of new shared items right after the scan that added them.
/// Later changes are picked up by the regular media segment task.
/// </summary>
public class FederationSegmentPostScanTask : ILibraryPostScanTask
{
    private readonly IFederationManager _federationManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IMediaSegmentManager _mediaSegmentManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="FederationSegmentPostScanTask"/> class.
    /// </summary>
    /// <param name="federationManager">The federation manager.</param>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="mediaSegmentManager">The media segment manager.</param>
    public FederationSegmentPostScanTask(IFederationManager federationManager, ILibraryManager libraryManager, IMediaSegmentManager mediaSegmentManager)
    {
        _federationManager = federationManager;
        _libraryManager = libraryManager;
        _mediaSegmentManager = mediaSegmentManager;
    }

    /// <inheritdoc />
    public async Task Run(IProgress<double> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);
        if (_federationManager.GetPeers().Count == 0)
        {
            return;
        }

        var items = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode],
                IsVirtualItem = false,
                Recursive = true
            })
            .Where(_federationManager.NeedsSegments)
            .ToList();
        try
        {
            for (var i = 0; i < items.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (File.Exists(items[i].Path))
                {
                    await _mediaSegmentManager.RunSegmentPluginProviders(items[i], _libraryManager.GetLibraryOptions(items[i]), false, cancellationToken).ConfigureAwait(false);
                }

                progress.Report(100d * (i + 1) / items.Count);
            }
        }
        finally
        {
            _federationManager.SaveLoadedSegments();
        }
    }
}
