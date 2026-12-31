using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Federation;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.Tasks;

namespace Emby.Server.Implementations.Federation;

/// <summary>
/// Periodically synchronizes the catalogs of connected servers.
/// </summary>
public class FederationSyncTask : IScheduledTask
{
    private readonly IFederationManager _federationManager;
    private readonly ILocalizationManager _localization;

    /// <summary>
    /// Initializes a new instance of the <see cref="FederationSyncTask"/> class.
    /// </summary>
    /// <param name="federationManager">The federation manager.</param>
    /// <param name="localization">The localization manager.</param>
    public FederationSyncTask(IFederationManager federationManager, ILocalizationManager localization)
    {
        _federationManager = federationManager;
        _localization = localization;
    }

    /// <inheritdoc />
    public string Name => "Sync connected servers";

    /// <inheritdoc />
    public string Description => "Updates the movies and shows shared by connected Jellyfin servers.";

    /// <inheritdoc />
    public string Category => _localization.GetLocalizedString("TasksLibraryCategory");

    /// <inheritdoc />
    public string Key => "FederationSync";

    /// <inheritdoc />
    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        => _federationManager.SyncAsync(progress, cancellationToken);

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.IntervalTrigger,
            IntervalTicks = TimeSpan.FromHours(3).Ticks
        };
    }
}
