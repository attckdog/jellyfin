using System.Linq;
using System.Text;
using Emby.Server.Implementations.Federation;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Server.Implementations.Tests.Federation;

public static class FederationSubtitlesTests
{
    [Fact]
    public static void GetFiles_NamesLanguageFlagsAndDuplicates()
    {
        MediaStream[] streams =
        [
            new() { Type = MediaStreamType.Video, Codec = "h264" },
            new() { Type = MediaStreamType.Subtitle, Codec = "subrip", Language = "eng" },
            Subtitle("subrip", "eng", null),
            Subtitle("subrip", "eng", null),
            Subtitle("ass", "ger", "../Signs.Songs", forced: true),
            Subtitle("PGSSUB", "eng", null)
        ];

        Assert.Equal(
            ["Movie.eng.srt", "Movie.Track 2.eng.srt", "Movie.Signs Songs.ger.forced.ass"],
            FederationSubtitles.GetFiles("Movie", streams).Select(i => i.FileName));
    }

    [Theory]
    [InlineData("\uFEFF1\r\n00:00:01,000 --> 00:00:02,000\r\nHi", "srt", true)]
    [InlineData("\n\n1\n00:00:01,000 --> 00:00:02,000\nHi", "srt", true)]
    [InlineData("WEBVTT\n", "vtt", true)]
    [InlineData("[Script Info]\n", "ass", true)]
    [InlineData("#EXTM3U\n#EXTINF:1,\nfile:///etc/passwd", "srt", false)]
    [InlineData("ffconcat version 1.0\nfile /etc/passwd", "ass", false)]
    [InlineData("<html>", "vtt", false)]
    [InlineData("", "srt", false)]
    public static void IsValid_OnlyAcceptsSubtitles(string content, string format, bool expected)
        => Assert.Equal(expected, FederationSubtitles.IsValid(Encoding.UTF8.GetBytes(content), format));

    private static MediaStream Subtitle(string codec, string language, string? title, bool forced = false)
        => new() { Type = MediaStreamType.Subtitle, IsExternal = true, Codec = codec, Language = language, Title = title, IsForced = forced };
}
