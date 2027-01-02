using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Emby.Server.Implementations.Library;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Federation;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Server.Implementations.Tests.Library;

public sealed class DuplicateMovieManagerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "jellyfin-duplicates-" + Guid.NewGuid().ToString("N"));
    private readonly Mock<ILibraryManager> _library = new();
    private readonly Mock<IFederationManager> _federation = new();
    private readonly List<BaseItem> _items = [];
    private readonly List<Guid> _deleted = [];
    private readonly DuplicateMovieManager _manager;

    public DuplicateMovieManagerTests()
    {
        Directory.CreateDirectory(_root);
        _library.Setup(i => i.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(() => [.. _items]);
        _library.Setup(i => i.GetItemById<Movie>(It.IsAny<Guid>())).Returns((Guid id) => _items.OfType<Movie>().FirstOrDefault(i => i.Id.Equals(id)));
        _library.Setup(i => i.GetVirtualFolders()).Returns([new() { Locations = [Path.Combine(_root, "Movies")] }]);
        _library.Setup(i => i.DeleteItem(It.IsAny<BaseItem>(), It.Is<DeleteOptions>(o => o.DeleteFileLocation), true))
            .Callback((BaseItem item, DeleteOptions _, bool _) => _deleted.Add(item.Id));
        _federation.Setup(i => i.GetPeers()).Returns([]);
        var media = new Mock<IMediaSourceManager>();
        media.Setup(i => i.GetMediaStreams(It.IsAny<Guid>())).Returns([]);
        Video.RecordingsManager = Mock.Of<IRecordingsManager>();
        BaseItem.MediaSourceManager = media.Object;
        var users = new Mock<IUserManager>();
        users.Setup(i => i.GetUsers()).Returns([]);
        var paths = new Mock<IApplicationPaths>();
        paths.Setup(i => i.DataPath).Returns(_root);
        _manager = new DuplicateMovieManager(
            _library.Object,
            media.Object,
            users.Object,
            Mock.Of<IUserDataManager>(),
            _federation.Object,
            paths.Object,
            NullLogger<DuplicateMovieManager>.Instance);
    }

    public void Dispose()
    {
        _manager.Dispose();
        Directory.Delete(_root, true);
    }

    private Movie Add(string path, string name = "Film", int? year = 2001, string? tmdb = "1", string? imdb = null)
    {
        var full = Path.Combine(_root, "Movies", path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, "video");
        var movie = new Movie { Id = Guid.NewGuid(), Name = name, ProductionYear = year, Path = full };
        if (tmdb is not null)
        {
            movie.SetProviderId(MetadataProvider.Tmdb, tmdb);
        }

        if (imdb is not null)
        {
            movie.SetProviderId(MetadataProvider.Imdb, imdb);
        }

        _items.Add(movie);
        return movie;
    }

    private Task<DuplicateRemovalResult?> RemoveAsync(Movie keep, Movie remove)
        => _manager.RemoveAsync([keep.Id], [remove.Id], null, CancellationToken.None);

    [Fact]
    public void GetGroups_SameId_IsMatchedDespiteOtherName()
    {
        Add("a/a.mkv", "Film");
        Add("b/b.mkv", "Der Film", 2002);
        Add("c/c.mkv", "Other", tmdb: "2");

        var group = Assert.Single(_manager.GetGroups(null));
        Assert.False(group.IsMatchedByName);
        Assert.Equal(2, group.Movies.Count);
    }

    [Fact]
    public void GetGroups_DifferentProviders_AreConnected()
    {
        Add("a/a.mkv", "A", tmdb: "1");
        Add("b/b.mkv", "B", tmdb: null, imdb: "tt1");
        Add("c/c.mkv", "C", tmdb: "1", imdb: "tt1");

        Assert.Equal(3, Assert.Single(_manager.GetGroups(null)).Movies.Count);
    }

    [Theory]
    [InlineData("Amélie!", 2001, null, true)]
    [InlineData("Amelie", 2002, null, false)]
    [InlineData("Amelie", null, null, false)]
    [InlineData("Amelie", 2001, "2", false)]
    public void GetGroups_ByName(string name, int? year, string? tmdb, bool isExpected)
    {
        Add("a/a.mkv", "Amelie", 2001, "1");
        Add("b/b.mkv", name, year, tmdb);

        var groups = _manager.GetGroups(null);
        Assert.Equal(isExpected, groups.Count == 1);
        Assert.All(groups, i => Assert.True(i.IsMatchedByName));
    }

    [Fact]
    public void GetGroups_MovieWithoutId_DoesNotConnectDifferentMovies()
    {
        var first = Add("a/a.mkv", tmdb: "1");
        Add("b/b.mkv", tmdb: null);
        var second = Add("c/c.mkv", tmdb: "2");

        var ids = Assert.Single(_manager.GetGroups(null)).Movies.Select(i => i.Id).ToList();
        Assert.Equal(2, ids.Count);
        Assert.False(ids.Contains(first.Id) && ids.Contains(second.Id));
    }

    [Theory]
    [InlineData("Ant Man (2018) 1080p.mp4", 118, "Ant Man (2023) Quantumania 1080p.mp4", 124, true)]
    [InlineData("Civil War (2016).mp4", 148, "War.mp4", 103, true)]
    [InlineData("Ghost (2004 - 1080p).mkv", 100, "Ghost (2004).mkv", 96, false)]
    [InlineData("Film (2001).mkv", 100, "Film (2002).mkv", 100, false)]
    [InlineData("2049 (2017).mkv", 100, "(2001) Film (2017).mkv", null, false)]
    public void GetGroups_WronglyIdentified_IsSuspicious(string firstFile, int firstMinutes, string secondFile, int? secondMinutes, bool isExpected)
    {
        Add("a/" + firstFile).RunTimeTicks = TimeSpan.FromMinutes(firstMinutes).Ticks;
        Add("b/" + secondFile).RunTimeTicks = secondMinutes is { } minutes ? TimeSpan.FromMinutes(minutes).Ticks : null;

        Assert.Equal(isExpected, Assert.Single(_manager.GetGroups(null)).IsSuspicious);
    }

    [Fact]
    public void GetGroups_GroupedVersions_AreNotDuplicates()
    {
        var first = Add("a/a.mkv");
        Add("b/b.mkv").SetPrimaryVersionId(first.Id);

        Assert.Empty(_manager.GetGroups(null));
    }

    [Fact]
    public void SetIgnored_IsRememberedUntilAnotherCopyAppears()
    {
        Guid[] ids = [Add("a/a.mkv").Id, Add("b/b.mkv").Id];
        _manager.SetIgnored(ids, true);
        Assert.True(Assert.Single(_manager.GetGroups(null)).IsIgnored);

        _manager.SetIgnored(ids, false);
        Assert.False(Assert.Single(_manager.GetGroups(null)).IsIgnored);

        _manager.SetIgnored(ids, true);
        Add("c/c.mkv");
        Assert.False(Assert.Single(_manager.GetGroups(null)).IsIgnored);
    }

    [Fact]
    public async Task Remove_DeletesOnlyTheChosenCopy()
    {
        var keep = Add("a/a.mkv");
        var remove = Add("b/b.mkv");

        var result = await RemoveAsync(keep, remove);

        Assert.Null(result!.Blocker);
        Assert.Equal(1, result.RemovedCount);
        Assert.Equal([remove.Id], _deleted);
        _library.Verify(i => i.RerouteLinkedChildReferencesAsync(remove.Id, keep.Id));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(remove.Path)!));
    }

    [Theory]
    [InlineData("a/a.mkv", "a/b.mkv")]
    [InlineData("a/sub/a.mkv", "a/b.mkv")]
    [InlineData("a/a.mkv", "b.mkv")]
    public async Task Remove_FolderWithOtherContent_IsRefused(string keepPath, string removePath)
    {
        var keep = Add(keepPath);
        var remove = Add(removePath);

        var movies = Assert.Single(_manager.GetGroups(null)).Movies;
        Assert.Equal(DuplicateRemovalBlocker.SharedFolder, movies.Single(i => i.Id.Equals(remove.Id)).Blocker);
        Assert.Equal(DuplicateRemovalBlocker.SharedFolder, (await RemoveAsync(keep, remove))!.Blocker);
        Assert.Empty(_deleted);
    }

    [Fact]
    public async Task Remove_KeptFileMissing_IsRefused()
    {
        var keep = Add("a/a.mkv");
        var remove = Add("b/b.mkv");
        File.Delete(keep.Path);

        Assert.Equal(DuplicateRemovalBlocker.KeptFileMissing, (await RemoveAsync(keep, remove))!.Blocker);
        Assert.Empty(_deleted);
    }

    [Fact]
    public async Task Remove_SameFolderUnderAnotherPath_IsRefused()
    {
        var keep = Add("a/a.mkv");
        var remove = Add("b/a.mkv");

        // Another way to write the same folder stands in for a mount, because links need extra rights on Windows
        remove.Path = Path.Combine(_root, "Movies", "b", "..", "a", "a.mkv");

        Assert.Equal(DuplicateRemovalBlocker.SameFile, (await RemoveAsync(keep, remove))!.Blocker);
        Assert.Empty(_deleted);
    }

    [Fact]
    public async Task Remove_OtherMovieOrIncompleteGroup_IsNotFound()
    {
        var first = Add("a/a.mkv");
        var second = Add("b/b.mkv");
        var other = Add("c/c.mkv", "Other", tmdb: "2");

        Assert.Null(await RemoveAsync(first, other));
        Assert.Null(await RemoveAsync(first, first));

        // The page did not show this copy
        Add("d/d.mkv");
        Assert.Null(await RemoveAsync(first, second));
        Assert.Empty(_deleted);
    }

    [Fact]
    public async Task Remove_SharedMovie_IsHidden()
    {
        var keep = Add("a/a.mkv");
        var remove = Add("b/b.strm");
        var peer = Guid.NewGuid();
        var remote = Guid.NewGuid();
        remove.SetProviderId(FederationMediaSource.ProviderKey, $"{peer:N}-{remote:N}");

        Assert.Null((await RemoveAsync(keep, remove))!.Blocker);
        _federation.Verify(i => i.SetHidden(peer, remote, true));
        Assert.Equal([remove.Id], _deleted);
    }
}
