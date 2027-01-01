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
    public void SanitizeName_LongJapaneseTitle_FitsFileSystem()
    {
        var name = FederationMirror.SanitizeName(new string('\u540d', 300));
        Assert.Equal(60, name.Length);
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(name + " (2001) - " + FederationMirror.SanitizeLabel(new string('\u7248', 99)) + ".strm"), 1, 255);
    }

    [Fact]
    public async Task AddMovie_SameNameAndYear_KeepsBoth()
    {
        var mirror = CreateMirror();
        var first = await mirror.AddMovieAsync(Movie("Twin"), CancellationToken.None);
        var second = await mirror.AddMovieAsync(Movie("Twin"), CancellationToken.None);

        Assert.NotEqual(first.Path, second.Path);
        Assert.Equal(2, Directory.GetFiles(_root, "*.strm", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public async Task AddMovie_InvalidXmlCharacters_WritesReadableNfoWithMarker()
    {
        var movie = Movie("Bad\u0001 <Name> & Co");
        var file = await CreateMirror().AddMovieAsync(movie, CancellationToken.None);

        var nfo = XDocument.Load(Path.ChangeExtension(file.Path, ".nfo"));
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
        Assert.NotNull(await first.AddEpisodeAsync(Episode(series, 1), CancellationToken.None));
        Assert.NotNull(await first.AddEpisodeAsync(Episode(series, 2), CancellationToken.None));
        await first.AddMovieAsync(Movie("Gone"), CancellationToken.None);

        var second = CreateMirror();
        await second.AddSeriesAsync(series, CancellationToken.None);
        await second.AddEpisodeAsync(Episode(series, 1), CancellationToken.None);
        second.Prune();

        var remaining = Assert.Single(Directory.GetFiles(_root, "*.strm", SearchOption.AllDirectories));
        Assert.Equal("Show S01E01.strm", Path.GetFileName(remaining));
        Assert.Empty(Directory.GetDirectories(second.MoviesPath));
        Assert.Equal(2, second.RemovedCount);
    }

    [Fact]
    public async Task DownloadFiles_UpdatesRetriesAndRemovesOnlyItsOwn()
    {
        var movie = Movie("Film");
        var downloads = 0;
        async Task<FederationMirror> Sync(string? tag, byte[]? content, bool offline = false)
        {
            var mirror = CreateMirror();
            var file = await mirror.AddMovieAsync(movie, CancellationToken.None);
            if (tag is not null)
            {
                mirror.AddFile(Path.Combine(Path.GetDirectoryName(file.Path)!, "poster.jpg"), tag, _ =>
                {
                    downloads++;
                    return offline ? throw new System.Net.Http.HttpRequestException() : Task.FromResult(content);
                });
            }

            await mirror.DownloadFilesAsync(CancellationToken.None);
            mirror.Prune();
            return mirror;
        }

        await Sync("a", [1]);
        var poster = Path.Combine(_root, "Movies", "Film (2001)", "poster.jpg");
        var own = Path.Combine(_root, "Movies", "Film (2001)", "own.srt");
        await File.WriteAllTextAsync(own, "mine", TestContext.Current.CancellationToken);

        Assert.False((await Sync("a", [9])).Changed);
        Assert.Equal(1, downloads);

        Assert.False((await Sync("b", null, offline: true)).Changed);
        Assert.Equal([1], await File.ReadAllBytesAsync(poster, TestContext.Current.CancellationToken));

        Assert.True((await Sync("b", [2])).Changed);
        Assert.Equal([2], await File.ReadAllBytesAsync(poster, TestContext.Current.CancellationToken));

        Assert.True((await Sync(null, null)).Changed);
        Assert.False(File.Exists(poster));
        Assert.True(File.Exists(own));
    }

    [Fact]
    public void AddFile_OutsideOfMirror_Throws()
        => Assert.Throws<InvalidOperationException>(() => CreateMirror().AddFile(Path.Combine(_root, "..", "x.srt"), "a", _ => Task.FromResult<byte[]?>([1])));

    [Fact]
    public void TryGetRemoteId_ReadsMarker()
    {
        var peer = Guid.NewGuid();
        var remote = Guid.NewGuid();
        var item = new BaseItemDto { ProviderIds = new Dictionary<string, string> { [FederationMediaSource.ProviderKey] = $"{peer:N}-{remote:N}" } };
        Assert.True(FederationMediaSource.TryGetRemoteId(item, out var actualPeer, out var actualRemote));
        Assert.Equal((peer, remote), (actualPeer, actualRemote));

        item.ProviderIds[FederationMediaSource.ProviderKey] = "x";
        Assert.False(FederationMediaSource.TryGetRemoteId(item, out _, out _));
    }

    [Fact]
    public async Task AddVersions_NamesOtherVersionsAfterTheFolder()
    {
        var movie = Movie("Film");
        var other = Guid.NewGuid().ToString("N");
        movie.MediaSources =
        [
            new MediaSourceInfo { Id = other, Name = "4K: HDR" },
            new MediaSourceInfo { Id = movie.Id.ToString("N"), Name = "1080p" }
        ];
        var mirror = CreateMirror();
        var file = await mirror.AddMovieAsync(movie, CancellationToken.None);
        var version = Assert.Single(await mirror.AddVersionsAsync(movie, file.Path, CancellationToken.None));
        mirror.Prune();

        Assert.Equal("Film (2001) - 4K HDR.strm", Path.GetFileName(version.Path));
        Assert.EndsWith(other, await File.ReadAllTextAsync(version.Path, TestContext.Current.CancellationToken), StringComparison.Ordinal);
        Assert.EndsWith(movie.Id.ToString("N"), await File.ReadAllTextAsync(file.Path, TestContext.Current.CancellationToken), StringComparison.Ordinal);
        Assert.Equal(1, mirror.Count);
    }

    [Fact]
    public async Task AddMovie_WritesPeopleAndStudios()
    {
        var movie = Movie("Film");
        movie.People = [new BaseItemPerson { Name = "Dee", Type = Jellyfin.Data.Enums.PersonKind.Director }, new BaseItemPerson { Name = " " }];
        movie.Studios = [new NameGuidPair { Name = "Studio" }];
        var file = await CreateMirror().AddMovieAsync(movie, CancellationToken.None);

        var nfo = XDocument.Load(Path.ChangeExtension(file.Path, ".nfo")).Root!;
        Assert.Equal("Studio", nfo.Element("studio")!.Value);
        Assert.Equal("Director", Assert.Single(nfo.Elements("actor")).Element("type")!.Value);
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
        => new(_root, Guid.Empty, "Peer", (item, source) => "http://localhost/" + (source?.Id ?? item.Id.ToString()));
}
