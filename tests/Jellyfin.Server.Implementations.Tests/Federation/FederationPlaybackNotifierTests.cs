using System;
using System.Threading;
using System.Threading.Tasks;
using Emby.Server.Implementations.Federation;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Federation;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Server.Implementations.Tests.Federation;

public static class FederationPlaybackNotifierTests
{
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public static async Task Stopped_OnlyEndsIfNobodyElseWatches(bool isWatchedByOthers, int expected)
    {
        const string Url = "http://localhost/stream";
        var movie = new Movie { Id = Guid.NewGuid(), IsShortcut = true, ShortcutPath = Url };
        var sessions = new Mock<ISessionManager>();
        var federation = new Mock<IFederationManager>();
        var session = new SessionInfo(sessions.Object, NullLogger.Instance)
        {
            NowPlayingItem = new BaseItemDto { Id = isWatchedByOthers ? movie.Id : Guid.NewGuid() }
        };
        sessions.Setup(i => i.Sessions).Returns([session]);
        var notifier = new FederationPlaybackNotifier(sessions.Object, Mock.Of<ILibraryManager>(), federation.Object);
        await notifier.StartAsync(CancellationToken.None);

        sessions.Raise(i => i.PlaybackProgress += null, new PlaybackProgressEventArgs { Item = movie, MediaSourceId = movie.Id.ToString("N") });
        federation.Verify(i => i.ReportPlayback(Url, false), Times.Once);

        sessions.Raise(i => i.PlaybackStopped += null, new PlaybackStopEventArgs { Item = movie, MediaSourceId = movie.Id.ToString("N") });
        federation.Verify(i => i.ReportPlayback(Url, true), Times.Exactly(expected));

        await notifier.StopAsync(CancellationToken.None);
        await session.DisposeAsync();
    }
}
