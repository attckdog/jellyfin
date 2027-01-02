using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Federation;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Hosting;

namespace Emby.Server.Implementations.Federation;

/// <summary>
/// Tells the federation manager what is being played, so that it does not change the server in the middle of it.
/// </summary>
public sealed class FederationPlaybackNotifier : IHostedService
{
    private readonly ISessionManager _sessionManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IFederationManager _federationManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="FederationPlaybackNotifier"/> class.
    /// </summary>
    /// <param name="sessionManager">The session manager.</param>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="federationManager">The federation manager.</param>
    public FederationPlaybackNotifier(ISessionManager sessionManager, ILibraryManager libraryManager, IFederationManager federationManager)
    {
        _sessionManager = sessionManager;
        _libraryManager = libraryManager;
        _federationManager = federationManager;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackProgress += OnPlaybackProgress;
        _sessionManager.PlaybackStopped += OnPlaybackStopped;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackProgress -= OnPlaybackProgress;
        _sessionManager.PlaybackStopped -= OnPlaybackStopped;
        return Task.CompletedTask;
    }

    private void OnPlaybackProgress(object? sender, PlaybackProgressEventArgs e) => Report(e, false);

    private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
    {
        if (e.Item is not null && !_sessionManager.Sessions.Any(i => i.NowPlayingItem?.Id.Equals(e.Item.Id) == true))
        {
            Report(e, true);
        }
    }

    private void Report(PlaybackProgressEventArgs e, bool isEnded)
    {
        // Another version of a movie is an item of its own
        var video = Guid.TryParse(e.MediaSourceId, out var id) && !id.Equals(e.Item?.Id ?? default)
            ? _libraryManager.GetItemById<Video>(id)
            : e.Item as Video;
        if (video is { IsShortcut: true })
        {
            _federationManager.ReportPlayback(video.ShortcutPath, isEnded);
        }
    }
}
