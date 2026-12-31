using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Emby.Server.Implementations.Federation;
using MediaBrowser.Controller.Federation;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Xunit;

namespace Jellyfin.Server.Implementations.Tests.Federation;

public sealed class FederationMirrorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "jellyfin-federation-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Theory]
    [InlineData("../../etc/passwd", "etc passwd")]
    [InlineData("..\\..\\Windows", "Windows")]
    [InlineData("C:\\evil", "C evil")]
    [InlineData("What?: Again*", "What Again")]
    [InlineData("..", "Untitled")]
    [InlineData(null, "Untitled")]
    [InlineData("CON", "_CON")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("Amélie", "Amélie")]
    public void SanitizeName_UntrustedName_IsSafe(string? name, string expected)
        => Assert.Equal(expected, FederationMirror.SanitizeName(name));

    [Fact]
    public async Task AddMovie_SameNameAndYear_KeepsBoth()
    {
        var mirror = CreateMirror();
        var first = await mirror.AddMovieAsync(Movie("Twin"), CancellationToken.None);
        var second = await mirror.AddMovieAsync(Movie("Twin"), CancellationToken.None);

        Assert.NotEqual(first, second);
        Assert.Equal(2, Directory.GetFiles(_root, "*.strm", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task AddMovie_InvalidXmlCharacters_WritesReadableNfoWithMarker()
    {
        var movie = Movie("Bad\u0001 <Name> & Co");
        var folder = await CreateMirror().AddMovieAsync(movie, CancellationToken.None);

        var nfo = XDocument.Load(Directory.GetFiles(folder, "*.nfo")[0]);
        Assert.Equal("Bad <Name> & Co", nfo.Root!.Element("title")!.Value);
        Assert.Contains(nfo.Root.Elements("uniqueid"), i => i.Attribute("type")!.Value == FederationMediaSource.ProviderKey);
    }

    [Fact]
    public async Task Sync_Unchanged_ReportsNoChange()
    {
        var movie = Movie("Same");
        var first = CreateMirror();
        await first.AddMovieAsync(movie, CancellationToken.None);
        first.Prune();
        Assert.True(first.Changed);

        var second = CreateMirror();
        await second.AddMovieAsync(movie, CancellationToken.None);
        second.Prune();
        Assert.False(second.Changed);
    }

    [Fact]
    public async Task Prune_RemovedEpisode_KeepsRest()
    {
        var series = new BaseItemDto { Id = Guid.NewGuid(), Name = "Show", ProductionYear = 2010 };
        var first = CreateMirror();
        await first.AddSeriesAsync(series, CancellationToken.None);
        Assert.True(await first.AddEpisodeAsync(Episode(series, 1), CancellationToken.None));
        Assert.True(await first.AddEpisodeAsync(Episode(series, 2), CancellationToken.None));
        await first.AddMovieAsync(Movie("Gone"), CancellationToken.None);

        var second = CreateMirror();
        await second.AddSeriesAsync(series, CancellationToken.None);
        await second.AddEpisodeAsync(Episode(series, 1), CancellationToken.None);
        second.Prune();

        var remaining = Assert.Single(Directory.GetFiles(_root, "*.strm", SearchOption.AllDirectories));
        Assert.Equal("Show S01E01.strm", Path.GetFileName(remaining));
        Assert.Empty(Directory.GetDirectories(second.MoviesPath));
    }

    [Fact]
    public void HideFromClient_OnlyChangesFederatedSources()
    {
        var federated = new MediaSourceInfo { Path = "http://127.0.0.1:8096/Federation/Stream/a/b?signature=c&v=1", Protocol = MediaProtocol.Http, IsRemote = true };
        FederationMediaSource.HideFromClient(federated);
        Assert.Null(federated.Path);
        Assert.False(federated.IsRemote);
        Assert.Equal(MediaProtocol.File, federated.Protocol);

        var other = new MediaSourceInfo { Path = "http://example.com/a.mkv", Protocol = MediaProtocol.Http, IsRemote = true };
        FederationMediaSource.HideFromClient(other);
        Assert.Equal("http://example.com/a.mkv", other.Path);
    }

    [Theory]
    [InlineData("http://a/Federation/Stream/1/2?signature=x&v=1", "http://b/Federation/Stream/1/2?signature=x&v=1", false)]
    [InlineData("http://a/Federation/Stream/1/2?signature=x&v=1", "http://a/Federation/Stream/1/2?signature=x&v=2", true)]
    [InlineData(null, "http://a/Federation/Stream/1/2?signature=x&v=2", false)]
    [InlineData("http://a/1?&v=1", "http://a/1?&v=2", false)]
    public void IsReplaced_ComparesVersionOnly(string? previous, string? current, bool expected)
        => Assert.Equal(expected, FederationMediaSource.IsReplaced(previous, current));

    private static BaseItemDto Movie(string name)
        => new() { Id = Guid.NewGuid(), Name = name, ProductionYear = 2001, ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "1" } };

    private static BaseItemDto Episode(BaseItemDto series, int number)
        => new() { Id = Guid.NewGuid(), Name = "Episode", SeriesId = series.Id, SeriesName = series.Name, ParentIndexNumber = 1, IndexNumber = number };

    private FederationMirror CreateMirror()
        => new(_root, Guid.Empty, "Peer", item => "http://localhost/" + item.Id);
}
