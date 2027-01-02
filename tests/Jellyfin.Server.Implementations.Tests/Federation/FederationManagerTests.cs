using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Emby.Server.Implementations.Federation;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Extensions.Json;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Federation;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Activity;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaSegments;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Server.Implementations.Tests.Federation;

public sealed class FederationManagerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "jellyfin-federation-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _alice = Guid.NewGuid();
    private readonly Guid _bob = Guid.NewGuid();
    private readonly Dictionary<string, BaseItemDto[]> _catalog = [];
    private readonly Mock<ILibraryManager> _library = new();
    private readonly Mock<IActivityManager> _activity = new();
    private readonly Dictionary<string, Guid> _libraries = [];
    private Action? _onRequest;
    private bool _offline;
    private string? _offlineHost;
    private int _itemRequests;
    private int _peopleRequests;
    private bool _aliceRejectsLogin;

    public FederationManagerTests()
    {
        Directory.CreateDirectory(_root);
        var state = new FederationState
        {
            Peers =
            [
                new FederationPeer { Id = _alice, Name = "Alice", Url = "http://alice" },
                new FederationPeer { Id = _bob, Name = "Bob", Url = "http://bob" }
            ]
        };
        File.WriteAllBytes(Path.Combine(_root, "federation.json"), JsonSerializer.SerializeToUtf8Bytes(state, JsonDefaults.Options));
    }

    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public async Task Sync_ReportsWhereItemsWentAndWhyOthersWereSkipped()
    {
        var show = new BaseItemDto { Id = Guid.NewGuid(), Name = "Show", ProviderIds = Ids("Tvdb", "9") };
        _catalog["alice/Movie"] =
        [
            Movie("Owned", "1"),
            Movie("Fresh", "2"),
            new BaseItemDto { Id = Guid.NewGuid(), Name = "Reshared", ProviderIds = Ids(FederationMediaSource.ProviderKey, "x") }
        ];
        _catalog["alice/Series"] = [show];
        _catalog["alice/Episode"] =
        [
            Episode(show.Id, 1),
            Episode(show.Id, 1),
            Episode(show.Id, null),
            Episode(Guid.NewGuid(), 1)
        ];
        _catalog["bob/Movie"] = [Movie("Fresh", "2")];

        using var manager = CreateManager();
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);

        var items = manager.GetSyncReport(_alice, null, null, null, 0, 100)!.Items;
        Assert.Equal(7, items.Count);

        var owned = Assert.Single(items, i => i.SkipReason == FederationSkipReason.AlreadyOwned);
        Assert.Equal("Owned", owned.Name);
        Assert.Equal("/media/Owned.mkv", owned.ExistingPath);
        Assert.Null(owned.Path);

        var fresh = Assert.Single(items, i => i.Name == "Fresh");
        Assert.Null(fresh.SkipReason);
        Assert.True(fresh.IsNew);
        Assert.True(File.Exists(fresh.Path));

        Assert.Equal("Reshared", Assert.Single(items, i => i.SkipReason == FederationSkipReason.NotOwnedByPeer).Name);
        Assert.Single(items, i => i.SkipReason == FederationSkipReason.DuplicateOnPeer);
        Assert.Single(items, i => i.SkipReason == FederationSkipReason.MissingEpisodeNumber);
        Assert.Single(items, i => i.SkipReason == FederationSkipReason.MissingSeries);

        var other = Assert.Single(manager.GetSyncReport(_bob, true, null, null, 0, 100)!.Items);
        Assert.Equal(FederationSkipReason.OnOtherServer, other.SkipReason);
        Assert.Equal("Alice", other.ExistingServer);

        var summary = manager.GetPeers().Single(i => i.Id.Equals(_alice)).LastSyncSummary!;
        Assert.Equal(1, summary.MovieCount);
        Assert.Equal(1, summary.EpisodeCount);
        Assert.Equal(2, summary.AddedCount);
        Assert.Equal(5, summary.SkippedCounts.Values.Sum());
    }

    [Fact]
    public async Task Sync_Again_OnlyReportsChangesAndKeepsReportWhenOffline()
    {
        _catalog["alice/Movie"] = [Movie("Stays", "2"), Movie("Leaves", "3")];
        using var manager = CreateManager();
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);

        _catalog["alice/Movie"] = _catalog["alice/Movie"][..1];
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
        _offline = true;
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);

        var peer = manager.GetPeers().Single(i => i.Id.Equals(_alice));
        Assert.NotNull(peer.LastError);
        Assert.False(peer.IsSyncing);
        Assert.Equal(0, peer.LastSyncSummary!.AddedCount);
        Assert.Equal(1, peer.LastSyncSummary.RemovedCount);
        Assert.Equal("Stays", Assert.Single(manager.GetSyncReport(_alice, null, null, null, 0, 100)!.Items).Name);
    }

    [Fact]
    public async Task GetSyncReport_FiltersAndPages()
    {
        _catalog["alice/Movie"] = [Movie("Beta", "2"), Movie("Alpha", "3"), Movie("Owned", "1")];
        using var manager = CreateManager();
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);

        var page = manager.GetSyncReport(_alice, false, null, null, 1, 1)!;
        Assert.Equal(2, page.TotalRecordCount);
        Assert.Equal("Beta", Assert.Single(page.Items).Name);
        Assert.Equal("Alpha", Assert.Single(manager.GetSyncReport(_alice, null, true, "alph", 0, 10)!.Items).Name);
        Assert.Null(manager.GetSyncReport(Guid.NewGuid(), null, null, null, 0, 10));
    }

    [Fact]
    public async Task Sync_LoginExpired_IsReportedOnceAndKeepsDuplicatesAway()
    {
        _catalog["alice/Movie"] = [Movie("Shared", "2")];
        _catalog["bob/Movie"] = [Movie("Shared", "2")];
        using var manager = CreateManager();
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);

        _aliceRejectsLogin = true;
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);

        var alice = manager.GetPeers().Single(i => i.Id.Equals(_alice));
        Assert.True(alice.IsLoginExpired);
        Assert.Equal(1, alice.ItemCount);
        Assert.Equal(2, alice.History.Count);
        Assert.NotNull(alice.History[0].Error);
        Assert.Equal(0, manager.GetPeers().Single(i => i.Id.Equals(_bob)).ItemCount);
        _activity.Verify(i => i.CreateAsync(It.IsAny<ActivityLog>()), Times.Once);

        _aliceRejectsLogin = false;
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
        alice = manager.GetPeers().Single(i => i.Id.Equals(_alice));
        Assert.False(alice.IsLoginExpired);
        Assert.Equal(3, alice.History.Count);
        Assert.Null(alice.History[0].Error);
    }

    [Fact]
    public async Task Sync_EmptyCatalog_RemovesItemsOnlyTheSecondTime()
    {
        _catalog["alice/Movie"] = [Movie("Film", "2")];
        using var manager = CreateManager();
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);

        _catalog.Clear();
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
        var alice = manager.GetPeers().Single(i => i.Id.Equals(_alice));
        Assert.Equal(1, alice.ItemCount);
        Assert.NotNull(alice.LastError);

        // Being offline in between does not count as an answer
        _offline = true;
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
        Assert.Equal(1, manager.GetPeers().Single(i => i.Id.Equals(_alice)).ItemCount);

        _offline = false;
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
        alice = manager.GetPeers().Single(i => i.Id.Equals(_alice));
        Assert.Equal(0, alice.ItemCount);
        Assert.Null(alice.LastError);
    }

    [Fact]
    public async Task Sync_OnlyMoviesOrShowsDisappear_KeepsThemTheFirstTime()
    {
        var show = new BaseItemDto { Id = Guid.NewGuid(), Name = "Show", ProviderIds = Ids("Tvdb", "9") };
        _catalog["alice/Movie"] = [Movie("Film", "2")];
        _catalog["alice/Series"] = [show];
        _catalog["alice/Episode"] = [Episode(show.Id, 1)];
        using var manager = CreateManager();
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);

        foreach (var missing in new[] { "alice/Movie", "alice/Series", "alice/Episode" })
        {
            _catalog.Remove(missing, out var items);
            await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
            var alice = manager.GetPeers().Single(i => i.Id.Equals(_alice));
            Assert.Equal(2, alice.ItemCount);
            Assert.NotNull(alice.LastError);

            _catalog[missing] = items!;
            await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
            Assert.Null(manager.GetPeers().Single(i => i.Id.Equals(_alice)).LastError);
        }
    }

    [Theory]
    [InlineData(5, false)]
    [InlineData(20, true)]
    public async Task Sync_PartOfTheMoviesDisappears_OnlyKeepsManyTheFirstTime(int lost, bool isKept)
    {
        var movies = Enumerable.Range(1, 40).Select(i => Movie("Film " + i, i.ToString(CultureInfo.InvariantCulture) + "00")).ToArray();
        _catalog["alice/Movie"] = movies;
        using var manager = CreateManager();
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);

        _catalog["alice/Movie"] = movies[lost..];
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
        var alice = manager.GetPeers().Single(i => i.Id.Equals(_alice));
        Assert.Equal(isKept ? 40 : 40 - lost, alice.ItemCount);
        Assert.Equal(isKept, alice.LastError?.Contains(lost.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal) ?? false);

        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
        alice = manager.GetPeers().Single(i => i.Id.Equals(_alice));
        Assert.Equal(40 - lost, alice.ItemCount);
        Assert.Null(alice.LastError);
    }

    [Fact]
    public async Task Sync_MoviesGetNewIds_UpdatesThemRightAway()
    {
        _catalog["alice/Movie"] = Enumerable.Range(1, 20).Select(i => Movie("Film " + i, i.ToString(CultureInfo.InvariantCulture) + "00")).ToArray();
        using var manager = CreateManager();
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);

        foreach (var movie in _catalog["alice/Movie"])
        {
            movie.Id = Guid.NewGuid();
        }

        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
        var alice = manager.GetPeers().Single(i => i.Id.Equals(_alice));
        Assert.Null(alice.LastError);
        Assert.Equal(20, alice.ItemCount);
        Assert.Contains(_catalog["alice/Movie"][0].Id, manager.GetSyncReport(_alice, null, null, null, 0, 50)!.Items.Select(i => i.Id));
    }

    [Fact]
    public async Task NeedsSegments_OnlyUntilTheServerAnswered()
    {
        var remoteId = Guid.NewGuid();
        var item = new Movie { ProviderIds = Ids(FederationMediaSource.ProviderKey, _alice.ToString("N") + "-" + remoteId.ToString("N")) };
        using (var manager = CreateManager())
        {
            Assert.False(manager.NeedsSegments(new Movie { ProviderIds = Ids("Tmdb", "1") }));
            _offline = true;
            Assert.Null(await manager.GetSegmentsAsync(_alice, remoteId, CancellationToken.None));
            Assert.True(manager.NeedsSegments(item));
        }

        _offline = false;
        using (var manager = CreateManager())
        {
            Assert.Empty((await manager.GetSegmentsAsync(_alice, remoteId, CancellationToken.None))!);
            Assert.False(manager.NeedsSegments(item));
            manager.SaveLoadedSegments();
        }

        using (var manager = CreateManager())
        {
            Assert.False(manager.NeedsSegments(item));
        }
    }

    [Fact]
    public async Task Sync_LibrariesDisappearWhileOneIsExcluded_KeepsItemsTheFirstTime()
    {
        _libraries["Films"] = Guid.NewGuid();
        _libraries["Kids"] = Guid.NewGuid();
        _catalog["alice/Movie"] = [Movie("Film", "2")];
        using var manager = CreateManager();
        manager.SetExcludedLibraries(_alice, [_libraries["Kids"]]);
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
        Assert.Equal(1, manager.GetPeers().Single(i => i.Id.Equals(_alice)).ItemCount);

        var films = _libraries["Films"];
        _libraries.Clear();
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
        Assert.Equal(1, manager.GetPeers().Single(i => i.Id.Equals(_alice)).ItemCount);

        // Leaving out everything on purpose applies right away
        _libraries["Films"] = films;
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
        manager.SetExcludedLibraries(_alice, [films]);
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
        var alice = manager.GetPeers().Single(i => i.Id.Equals(_alice));
        Assert.Equal(0, alice.ItemCount);
        Assert.Null(alice.LastError);
    }

    [Fact]
    public async Task Sync_Cancelled_StillScansWhatWasWritten()
    {
        _catalog["alice/Movie"] = [Movie("Film", "2")];
        using var manager = CreateManager();
        using var cancellation = new CancellationTokenSource();
        _onRequest = () =>
        {
            if (Directory.EnumerateFiles(_root, "*.strm", SearchOption.AllDirectories).Any())
            {
                cancellation.Cancel();
                cancellation.Token.ThrowIfCancellationRequested();
            }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.SyncAsync(new Progress<double>(), cancellation.Token));
        _library.Verify(i => i.QueueLibraryScan(), Times.Once);
    }

    [Fact]
    public async Task Sync_TitleCaseChanges_LeavesOneFile()
    {
        var movie = Movie("the Film", "2");
        _catalog["alice/Movie"] = [movie];
        using var manager = CreateManager();
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
        movie.Name = "The Film";
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
        Assert.Single(Directory.EnumerateFiles(_root, "*.strm", SearchOption.AllDirectories));
        Assert.Single(Directory.EnumerateFiles(_root, "*.nfo", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task SetHidden_RemovesItemAndLetsOtherServersProvideIt()
    {
        var movie = Movie("Film", "2");
        _catalog["alice/Movie"] = [movie];
        _catalog["bob/Movie"] = [Movie("Film", "2")];
        using var manager = CreateManager();
        Assert.True(manager.SetHidden(_alice, movie.Id, true));
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
        Assert.Equal(FederationSkipReason.Hidden, Assert.Single(manager.GetSyncReport(_alice, null, null, null, 0, 10)!.Items).SkipReason);
        Assert.Equal(1, manager.GetPeers().Single(i => i.Id.Equals(_bob)).ItemCount);

        Assert.True(manager.SetHidden(_alice, movie.Id, false));
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
        Assert.Equal(1, manager.GetPeers().Single(i => i.Id.Equals(_alice)).ItemCount);
        Assert.False(manager.SetHidden(Guid.NewGuid(), movie.Id, true));
    }

    [Fact]
    public async Task Sync_RequestsPeopleOnlyForChangedItems()
    {
        var movie = Movie("Film", "2");
        movie.Etag = "1";
        _catalog["alice/Movie"] = [movie];
        using var manager = CreateManager();
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
        Assert.Equal(1, _peopleRequests);

        var path = Path.ChangeExtension(manager.GetSyncReport(_alice, null, null, null, 0, 10)!.Items[0].Path!, ".nfo");
        Assert.Contains("Actor 1", await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken), StringComparison.Ordinal);

        movie.Etag = "2";
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
        Assert.Equal(2, _peopleRequests);
        Assert.Contains("Actor 2", await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Route_ChoosesBetterCopyAndFallsBack()
    {
        var (primary, backup) = AddCopies(1280, 1920, false);
        using var manager = CreateManager();
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
        var url = Url(_alice, primary.Id);

        var route = await manager.RouteAsync(url, true, CancellationToken.None);
        Assert.NotNull(route);
        Assert.Equal("Bob", route.ServerName);
        Assert.True(route.IsSameCut);
        Assert.Contains(backup.Id.ToString("N"), route.Url, StringComparison.Ordinal);

        // Later requests of the same playback get the same answer without asking again
        var requests = _itemRequests;
        Assert.Same(route, await manager.RouteAsync(url, false, CancellationToken.None));
        Assert.Equal(requests, _itemRequests);

        manager.ReportFailure(route);
        Assert.Null(await manager.RouteAsync(url, true, CancellationToken.None));
    }

    [Fact]
    public async Task Route_UsualServerIsOffline_UsesTheOther()
    {
        var (primary, _) = AddCopies(1920, 1280, false);
        using var manager = CreateManager();
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
        Assert.Null(await manager.RouteAsync(Url(_alice, primary.Id), true, CancellationToken.None));

        _offlineHost = "alice";
        await Assert.ThrowsAsync<HttpRequestException>(() => OpenAsync(manager, _alice, primary.Id));
        Assert.Equal("Bob", (await manager.RouteAsync(Url(_alice, primary.Id), true, CancellationToken.None))?.ServerName);

        // An item without a copy is not affected
        Assert.Null(await manager.RouteAsync(Url(_alice, Guid.NewGuid()), true, CancellationToken.None));
    }

    [Fact]
    public async Task Route_SomebodyElseStarts_KeepsServer()
    {
        var (primary, backup) = AddCopies(1280, 1920, false);
        using var manager = CreateManager();
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
        var url = Url(_alice, primary.Id);
        var route = await manager.RouteAsync(url, true, CancellationToken.None);
        Assert.NotNull(route);

        // The other copy is the better one now, but the first viewer is in the middle of this one
        backup.MediaSources[0].MediaStreams[0].Width = 320;
        manager.ReportPlayback(url, false);
        Assert.Same(route, await manager.RouteAsync(url, true, CancellationToken.None));

        // Another title of the same server fails
        await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            _offlineHost = "bob";
            await OpenAsync(manager, _bob, Guid.NewGuid());
        });
        _offlineHost = null;
        Assert.Same(route, await manager.RouteAsync(url, false, CancellationToken.None));
    }

    [Fact]
    public async Task Route_NotAStart_PrefersUsualServer()
    {
        var (primary, _) = AddCopies(1280, 1920, false);
        using var manager = CreateManager();
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
        Assert.Null(await manager.RouteAsync(Url(_alice, primary.Id), false, CancellationToken.None));
    }

    [Fact]
    public async Task Route_BackupAnswersNonsense_UsesUsualServer()
    {
        var (primary, backup) = AddCopies(1280, 1920, false);
        using var manager = CreateManager();
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
        backup.MediaSources = [null!];
        Assert.Null(await manager.RouteAsync(Url(_alice, primary.Id), true, CancellationToken.None));
    }

    [Fact]
    public async Task Route_CopyIsGone_ChoosesAgain()
    {
        var (primary, _) = AddCopies(1280, 1920, false);
        using var manager = CreateManager();
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
        var url = Url(_alice, primary.Id);
        Assert.NotNull(await manager.RouteAsync(url, true, CancellationToken.None));
        _catalog["bob/Movie"] = [Movie("Other", "3")];
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
        Assert.Null(await manager.RouteAsync(url, false, CancellationToken.None));
    }

    [Fact]
    public async Task OpenStream_ServerDropsOut_ContinuesWithIdenticalFile()
    {
        var (primary, _) = AddCopies(1920, 1920, true);
        using var manager = CreateManager();
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
        Assert.Equal("alice", await OpenAsync(manager, _alice, primary.Id));
        _offlineHost = "alice";
        Assert.Equal("bob", await OpenAsync(manager, _alice, primary.Id));
    }

    [Fact]
    public async Task Sync_UsualServerOfflineDuringSync_KeepsBackup()
    {
        var (primary, _) = AddCopies(1920, 1280, false);
        using var manager = CreateManager();
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
        _offlineHost = "alice";
        await manager.SyncAsync(new Progress<double>(), CancellationToken.None);
        Assert.Equal(0, manager.GetPeers().Single(i => i.Id.Equals(_bob)).ItemCount);
        Assert.Equal("Bob", (await manager.RouteAsync(Url(_alice, primary.Id), true, CancellationToken.None))?.ServerName);
    }

    private static string Url(Guid peerId, Guid fileId) => $"http://localhost{FederationMediaSource.StreamRoute}{peerId:N}/{fileId:N}?signature=a&v=b";

    private (BaseItemDto Primary, BaseItemDto Backup) AddCopies(int primaryWidth, int backupWidth, bool isIdentical)
    {
        BaseItemDto Create(int width, long size)
        {
            var movie = Movie("Film", "2");
            movie.MediaSources =
            [
                new MediaSourceInfo
                {
                    Id = movie.Id.ToString("N"),
                    Size = size,
                    RunTimeTicks = TimeSpan.FromHours(1).Ticks,
                    MediaStreams = [new MediaStream { Type = MediaStreamType.Video, Width = width }]
                }
            ];
            return movie;
        }

        var primary = Create(primaryWidth, 1000);
        var backup = Create(backupWidth, isIdentical ? 1000 : 2000);
        _catalog["alice/Movie"] = [primary];
        _catalog["bob/Movie"] = [backup];
        return (primary, backup);
    }

    private async Task<string> OpenAsync(FederationManager manager, Guid peerId, Guid fileId)
    {
        var state = JsonSerializer.Deserialize<FederationState>(await File.ReadAllBytesAsync(Path.Combine(_root, "federation.json")), JsonDefaults.Options)!;
        var signature = Convert.ToHexStringLower(HMACSHA256.HashData(Convert.FromHexString(state.SigningKey), Encoding.UTF8.GetBytes($"{peerId:N}/{fileId:N}")));
        using var response = await manager.OpenStreamAsync(peerId, fileId, signature, HttpMethod.Get, "bytes=5-", CancellationToken.None);
        Assert.NotNull(response);
        return await response.Content.ReadAsStringAsync();
    }

    private static Dictionary<string, string> Ids(string provider, string id) => new() { [provider] = id };

    private static BaseItemDto Movie(string name, string tmdb)
        => new() { Id = Guid.NewGuid(), Name = name, ProviderIds = Ids("Tmdb", tmdb) };

    private static BaseItemDto Episode(Guid seriesId, int? number)
        => new() { Id = Guid.NewGuid(), Name = "Episode", SeriesId = seriesId, SeriesName = "Show", ParentIndexNumber = 1, IndexNumber = number };

    private FederationManager CreateManager()
    {
        var paths = new Mock<IApplicationPaths>();
        paths.Setup(i => i.ConfigurationDirectoryPath).Returns(_root);
        paths.Setup(i => i.DataPath).Returns(_root);

        var host = new Mock<IServerApplicationHost>();
        host.Setup(i => i.GetApiUrlForLocalAccess(It.IsAny<System.Net.IPAddress?>(), It.IsAny<bool>())).Returns("http://localhost");

        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(i => i.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(new PeerHandler(this)));

        var owned = new Movie { Path = "/media/Owned.mkv", ProviderIds = Ids("Tmdb", "1") };
        _library.Setup(i => i.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Movie) ? [owned] : []);

        return new FederationManager(paths.Object, host.Object, factory.Object, _library.Object, _activity.Object, NullLogger<FederationManager>.Instance);
    }

    private sealed class PeerHandler(FederationManagerTests owner) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            owner._onRequest?.Invoke();
            if (request.RequestUri!.AbsolutePath == "/UserViews")
            {
                var views = owner._libraries.Select(i => new BaseItemDto { Id = i.Value, Name = i.Key, CollectionType = CollectionType.movies }).ToArray();
                return Task.FromResult(new HttpResponseMessage { Content = JsonContent.Create(new QueryResult<BaseItemDto>(views), options: JsonDefaults.Options) });
            }

            if (owner._offline || owner._offlineHost == request.RequestUri.Host)
            {
                throw new HttpRequestException("Offline");
            }

            if (request.RequestUri.AbsolutePath.StartsWith("/MediaSegments/", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage { Content = JsonContent.Create(new QueryResult<MediaSegmentDto>([]), options: JsonDefaults.Options) });
            }

            if (request.RequestUri.AbsolutePath.StartsWith("/Videos/", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage { Content = new StringContent(request.RequestUri.Host) });
            }

            if (request.RequestUri.AbsolutePath.StartsWith("/Items/", StringComparison.Ordinal))
            {
                owner._itemRequests++;
                var id = Guid.Parse(request.RequestUri.Segments[^1]);
                var item = owner._catalog.GetValueOrDefault(request.RequestUri.Host + "/Movie", []).First(i => i.Id.Equals(id));
                return Task.FromResult(new HttpResponseMessage { Content = JsonContent.Create(item, options: JsonDefaults.Options) });
            }

            if (owner._aliceRejectsLogin && request.RequestUri!.Host == "alice")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            if (request.RequestUri!.Query.Contains("fields=People", StringComparison.Ordinal))
            {
                owner._peopleRequests++;
                var all = owner._catalog.Where(i => i.Key.StartsWith(request.RequestUri.Host, StringComparison.Ordinal)).SelectMany(i => i.Value)
                    .Where(i => request.RequestUri.Query.Contains(i.Id.ToString("N"), StringComparison.Ordinal))
                    .Select(i => new BaseItemDto { Id = i.Id, People = [new BaseItemPerson { Name = "Actor " + i.Etag, Type = PersonKind.Actor }] })
                    .ToArray();
                return Task.FromResult(new HttpResponseMessage { Content = JsonContent.Create(new QueryResult<BaseItemDto>(all), options: JsonDefaults.Options) });
            }

            var type = new[] { "Movie", "Series", "Season", "Episode" }.First(i => request.RequestUri!.Query.Contains("includeItemTypes=" + i, StringComparison.Ordinal));
            var items = owner._catalog.GetValueOrDefault(request.RequestUri!.Host + "/" + type, []);
            return Task.FromResult(new HttpResponseMessage
            {
                Content = JsonContent.Create(new QueryResult<BaseItemDto>(items), options: JsonDefaults.Options)
            });
        }
    }
}
