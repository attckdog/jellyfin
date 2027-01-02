using System;
using System.Linq;
using MediaBrowser.Controller.Federation;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Xunit;

namespace Jellyfin.Server.Implementations.Tests.Federation;

public static class FederationMediaSourceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public static void UseRoute_KeepsNumbersOfTheSameTracks(bool isSameCut)
    {
        var source = new MediaSourceInfo
        {
            Id = "local",
            MediaStreams =
            [
                new MediaStream { Index = 0, Type = MediaStreamType.Subtitle, Language = "eng", IsExternal = true, Path = "/a.srt" },
                new MediaStream { Index = 1, Type = MediaStreamType.Video },
                new MediaStream { Index = 2, Type = MediaStreamType.Audio, Language = "eng" },
                new MediaStream { Index = 3, Type = MediaStreamType.Audio, Language = "jpn" }
            ]
        };
        var info = new MediaInfo
        {
            Container = "mp4",
            MediaStreams =
            [
                new MediaStream { Index = 0, Type = MediaStreamType.Video },
                new MediaStream { Index = 1, Type = MediaStreamType.Audio, Language = "jpn" },
                new MediaStream { Index = 2, Type = MediaStreamType.Audio, Language = "ger" },
                new MediaStream { Index = 3, Type = MediaStreamType.Audio, Language = "eng" }
            ]
        };

        FederationMediaSource.UseRoute(source, new FederationRoute { Url = "http://x", IsSameCut = isSameCut }, info);

        // The order has to be the one in the file, because the encoder counts
        Assert.Equal([1, 3, 4, 2], source.MediaStreams.Where(i => !i.IsExternal).Select(i => i.Index));
        Assert.Equal(isSameCut ? 1 : 0, source.MediaStreams.Count(i => i.IsExternal));
        Assert.Equal([0, 1, 2, 3], info.MediaStreams.Select(i => i.Index));
        Assert.Equal("local", source.Id);
        Assert.Equal("mp4", source.Container);
    }

    [Fact]
    public static void GetCacheId_DependsOnTheFile()
    {
        var file = Guid.NewGuid();
        string Get(Guid peer, string end) => FederationMediaSource.GetCacheId(
            new MediaSourceInfo { Id = "local", Path = $"http://localhost{FederationMediaSource.StreamRoute}{peer:N}/{file:N}?signature=a&v={end}" });

        Assert.Equal("local", FederationMediaSource.GetCacheId(new MediaSourceInfo { Id = "local", Path = "/media/a.mkv" }));
        Assert.Equal("local", Get(Guid.NewGuid(), "b"));

        // Two servers can use the same id for different files
        var peer = Guid.NewGuid();
        var backup = Get(peer, "b" + FederationMediaSource.BackupMarker);
        Assert.True(Guid.TryParse(backup, out var id));
        Assert.NotEqual(file, id);
        Assert.Equal(backup, Get(peer, "b" + FederationMediaSource.BackupMarker));
        Assert.NotEqual(backup, Get(peer, "c" + FederationMediaSource.BackupMarker));
        Assert.NotEqual(backup, Get(Guid.NewGuid(), "b" + FederationMediaSource.BackupMarker));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("/media/a.mkv")]
    [InlineData("http://localhost/Federation/Stream/a/b")]
    public static void TryParseUrl_Other_ReturnsFalse(string? url)
        => Assert.False(FederationMediaSource.TryParseUrl(url, out _, out _));
}
