using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Mime;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Extensions.Json;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Federation;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Activity;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaSegments;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Logging;

namespace Emby.Server.Implementations.Federation;

/// <summary>
/// Default implementation of <see cref="IFederationManager"/>.
/// </summary>
public sealed class FederationManager : IFederationManager, IDisposable
{
    private const int PageSize = 500;
    private const int PeoplePageSize = 100;
    private const string DetailFields = "ProviderIds,Overview,Genres,OriginalTitle,Taglines,Studios,Etag";
    private const int MaxHistory = 20;
    private const int MinSuspiciousLoss = 10;
    private const int SubtitleCheckDays = 7;
    private const int MaxDownloadBytes = 10 * 1024 * 1024;
    private static readonly TimeSpan _downloadTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _statusTimeout = TimeSpan.FromSeconds(5);
    // One start asks several times
    private static readonly TimeSpan _routeCheckLifetime = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan _endedRouteLifetime = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan _unreachableLifetime = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan _routeLifetime = TimeSpan.FromHours(6);
    private static readonly TimeSpan _failedFileDelay = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan _statusLifetime = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan _offlineDelay = TimeSpan.FromMinutes(5);
    private static readonly string[] _matchProviders = ["Imdb", "Tmdb", "Tvdb", "AniDB", "AniList"];

    private readonly IApplicationPaths _appPaths;
    private readonly IServerApplicationHost _appHost;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILibraryManager _libraryManager;
    private readonly IActivityManager _activityManager;
    private readonly ILogger<FederationManager> _logger;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly Lock _stateLock = new();
    private readonly Lock _reportLock = new();
    private readonly ConcurrentDictionary<Guid, Dictionary<Guid, SharedTrickplay>> _trickplay = new();
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Guid, bool>> _loadedSegments = new();
    private readonly ConcurrentDictionary<Guid, PeerLoad> _loads = new();
    private readonly ConcurrentDictionary<(Guid PeerId, Guid FileId), ActiveRoute> _routes = new();
    private readonly ConcurrentDictionary<(Guid PeerId, Guid FileId), DateTime> _failedFiles = new();
    private readonly ConcurrentDictionary<(Guid PeerId, Guid FileId), SemaphoreSlim> _routeLocks = new();
    private readonly Lock _copiesLock = new();
    private readonly ConcurrentDictionary<Guid, DateTime> _offlineUntil = new();
    private readonly ConcurrentDictionary<Guid, (bool IsOnline, DateTime Expires)> _status = new();
    private FederationState? _state;
    private volatile CopyIndex? _copies;
    private Guid? _syncingPeerId;

    /// <summary>
    /// Initializes a new instance of the <see cref="FederationManager"/> class.
    /// </summary>
    /// <param name="appPaths">The application paths.</param>
    /// <param name="appHost">The application host.</param>
    /// <param name="httpClientFactory">The http client factory.</param>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="activityManager">The activity manager.</param>
    /// <param name="logger">The logger.</param>
    public FederationManager(
        IApplicationPaths appPaths,
        IServerApplicationHost appHost,
        IHttpClientFactory httpClientFactory,
        ILibraryManager libraryManager,
        IActivityManager activityManager,
        ILogger<FederationManager> logger)
    {
        _appPaths = appPaths;
        _appHost = appHost;
        _httpClientFactory = httpClientFactory;
        _libraryManager = libraryManager;
        _activityManager = activityManager;
        _logger = logger;
    }

    private string StatePath => Path.Combine(_appPaths.ConfigurationDirectoryPath, "federation.json");

    private string MirrorRoot => Path.Combine(_appPaths.DataPath, "federation");

    /// <inheritdoc />
    public IReadOnlyList<FederationPeerInfo> GetPeers()
    {
        lock (_stateLock)
        {
            return LoadState().Peers.ConvertAll(ToInfo);
        }
    }

    /// <inheritdoc />
    public async Task<FederationPeerInfo> AddPeerAsync(string name, string url, string username, string password, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(username);

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new ArgumentException("The url must be an http or https address without credentials.", nameof(url));
        }

        var peer = new FederationPeer
        {
            Id = Guid.NewGuid(),
            Name = name.Trim(),
            Url = uri.GetLeftPart(UriPartial.Path).TrimEnd('/')
        };

        using var request = CreateRequest(peer, HttpMethod.Post, "/Users/AuthenticateByName");
        request.Content = JsonContent.Create(new { Username = username, Pw = password });
        using var response = await CreateClient().SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var login = await response.Content.ReadFromJsonAsync<LoginResult>(JsonDefaults.Options, cancellationToken).ConfigureAwait(false);
        if (login?.User is null || string.IsNullOrEmpty(login.AccessToken))
        {
            throw new HttpRequestException("The server did not return a valid login.");
        }

        if (string.Equals(login.ServerId, _appHost.SystemId, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("A server cannot be connected to itself.", nameof(url));
        }

        peer.AccessToken = login.AccessToken;
        peer.UserId = login.User.Id;
        peer.ServerId = login.ServerId ?? string.Empty;

        lock (_stateLock)
        {
            var state = LoadState();
            var existing = state.Peers.Find(i => i.ServerId.Length > 0 && string.Equals(i.ServerId, peer.ServerId, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                state.Peers.Add(peer);
            }
            else
            {
                // The login above replaced the previous token of this server, so the stored one has to be updated
                existing.Name = peer.Name;
                existing.Url = peer.Url;
                existing.UserId = peer.UserId;
                existing.AccessToken = peer.AccessToken;
                existing.LastError = null;
                existing.IsLoginExpired = false;
                peer = existing;
            }

            SaveState(state);
        }

        // Lets the folders be added to a library before the first sync
        Directory.CreateDirectory(Path.Combine(GetPeerRoot(peer.Id), "Movies"));
        Directory.CreateDirectory(Path.Combine(GetPeerRoot(peer.Id), "Shows"));

        return ToInfo(peer);
    }

    /// <inheritdoc />
    public async Task<bool> RemovePeerAsync(Guid peerId, CancellationToken cancellationToken)
    {
        await _syncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_stateLock)
            {
                var state = LoadState();
                if (state.Peers.RemoveAll(i => i.Id.Equals(peerId)) == 0)
                {
                    return false;
                }

                SaveState(state);
            }

            var root = GetPeerRoot(peerId);
            foreach (var library in _libraryManager.GetVirtualFolders())
            {
                foreach (var location in library.Locations.Where(i => IsBelow(i, root)))
                {
                    _libraryManager.RemoveMediaPath(library.Name, location);
                }
            }

            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }

            _loadedSegments.TryRemove(peerId, out _);
            _trickplay.TryRemove(peerId, out _);
            MarkOffline(peerId);
            ClearCopies();
            RemoveStaleItems(root);
        }
        finally
        {
            _syncLock.Release();
        }

        _libraryManager.QueueLibraryScan();
        return true;
    }

    /// <inheritdoc />
    public async Task SyncAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);

        await _syncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        var mirrors = new List<FederationMirror>();
        try
        {
            List<FederationPeer> peers;
            lock (_stateLock)
            {
                peers = [.. LoadState().Peers];
            }

            if (peers.Count == 0)
            {
                return;
            }

            var known = GetLocalKeys();
            for (var i = 0; i < peers.Count; i++)
            {
                var peer = peers[i];
                string? error = null;
                var accessToken = peer.AccessToken;
                var excludedLibraries = peer.ExcludedLibraryIds;
                var isLoginExpired = false;
                var wasEmpty = false;
                var count = peer.ItemCount;
                var summary = peer.LastSyncSummary;
                lock (_stateLock)
                {
                    _syncingPeerId = peer.Id;
                }

                try
                {
                    wasEmpty = peer.WasEmpty;
                    var (mirror, report) = await SyncPeerAsync(peer, excludedLibraries, known, mirrors, cancellationToken).ConfigureAwait(false);
                    if (mirror.Changed)
                    {
                        RemoveStaleItems(GetPeerRoot(peer.Id));
                    }

                    wasEmpty = false;
                    SaveReport(peer.Id, report);
                    count = mirror.Count;
                    summary = Summarize(report, mirror.RemovedCount);
                    _logger.LogInformation(
                        "Synchronized {Count} items from {Peer}: {Added} added, {Removed} removed, {Skipped} skipped",
                        count,
                        peer.Name,
                        summary.AddedCount,
                        summary.RemovedCount,
                        report.Count - count);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    // Keep what is there, the peer may just be offline. Whatever it sent must not stop the other peers.
                    _logger.LogError(ex, "Could not synchronize {Peer}", peer.Name);
                    isLoginExpired = ex is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized };
                    wasEmpty |= ex is CatalogShrunkException;
                    error = isLoginExpired ? "The login is no longer valid." : ex.Message;

                    // Otherwise the next peers would add what this one still provides
                    AddKnown(known, LoadKnown(peer.Id), peer);
                }

                if (error is not null && !string.Equals(accessToken, peer.AccessToken, StringComparison.Ordinal))
                {
                    // The login was renewed in the meantime, so the error is about the old one
                    continue;
                }

                if (isLoginExpired && !peer.IsLoginExpired)
                {
                    await _activityManager.CreateAsync(new ActivityLog("Renew the login of the connected server " + peer.Name, "FederationLoginExpired", Guid.Empty)
                    {
                        LogSeverity = LogLevel.Error,
                        ShortOverview = "Its movies and shows cannot be played or updated until then."
                    }).ConfigureAwait(false);
                }

                lock (_stateLock)
                {
                    var added = error is null ? summary?.AddedCount ?? 0 : 0;
                    var removed = error is null ? summary?.RemovedCount ?? 0 : 0;
                    if (added > 0 || removed > 0 || !string.Equals(error, peer.History.FirstOrDefault()?.Error, StringComparison.Ordinal))
                    {
                        var entry = new FederationHistoryEntry { DateUtc = DateTime.UtcNow, AddedCount = added, RemovedCount = removed, Error = error };
                        peer.History = [entry, .. peer.History.Take(MaxHistory - 1)];
                    }

                    peer.IsLoginExpired = isLoginExpired;
                    peer.WasEmpty = wasEmpty;
                    peer.LastError = error;
                    peer.SyncedExcludedLibraryIds = error is null ? excludedLibraries : peer.SyncedExcludedLibraryIds;
                    peer.ItemCount = count;
                    peer.LastSyncSummary = summary;
                    peer.LastSyncUtc = error is null ? DateTime.UtcNow : peer.LastSyncUtc;
                    SaveState(LoadState());
                }

                progress.Report(100d * (i + 1) / peers.Count);
            }
        }
        finally
        {
            lock (_stateLock)
            {
                _syncingPeerId = null;
            }

            // Also after a failure or cancellation, because the next sync does not see what was already written as a change
            if (mirrors.Exists(i => i.Changed))
            {
                _libraryManager.QueueLibraryScan();
            }

            _syncLock.Release();
        }
    }

    /// <inheritdoc />
    public QueryResult<FederationSyncItem>? GetSyncReport(Guid peerId, bool? isSkipped, bool? isNew, string? searchTerm, int startIndex, int limit)
    {
        if (FindPeer(peerId) is null)
        {
            return null;
        }

        var items = LoadReport(peerId)
            .Where(i => isSkipped is null || i.SkipReason.HasValue == isSkipped)
            .Where(i => isNew is null || i.IsNew == isNew)
            .Where(i => string.IsNullOrWhiteSpace(searchTerm)
                || (i.Name?.Contains(searchTerm, StringComparison.CurrentCultureIgnoreCase) ?? false)
                || (i.SeriesName?.Contains(searchTerm, StringComparison.CurrentCultureIgnoreCase) ?? false))
            .ToList();

        return new QueryResult<FederationSyncItem>(startIndex, items.Count, items.Skip(startIndex).Take(limit).ToList());
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MediaSegmentDto>?> GetSegmentsAsync(Guid peerId, Guid itemId, CancellationToken cancellationToken)
    {
        var peer = FindPeer(peerId);

        // This is called for every item, so do not wait for a timeout each time
        if (peer is null || (_offlineUntil.TryGetValue(peerId, out var offlineUntil) && offlineUntil > DateTime.UtcNow))
        {
            return null;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_downloadTimeout);
        try
        {
            using var request = CreateRequest(peer, HttpMethod.Get, string.Format(CultureInfo.InvariantCulture, "/MediaSegments/{0:N}", itemId));
            using var response = await CreateClient().SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var result = await response.Content.ReadFromJsonAsync<QueryResult<MediaSegmentDto>>(JsonDefaults.Options, timeout.Token).ConfigureAwait(false);
            GetLoadedSegments(peerId)[itemId] = true;
            return result?.Items;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Could not get the segments of {Item} from {Peer}", itemId, peer.Name);
            if (ex is not JsonException)
            {
                _offlineUntil[peerId] = DateTime.UtcNow + _offlineDelay;
            }

            return null;
        }
    }

    /// <inheritdoc />
    public bool NeedsSegments(BaseItem item)
        => item is not Video { PrimaryVersionId: not null }
            && FederationMediaSource.TryGetRemoteId(item, out var peerId, out var remoteId)
            && FindPeer(peerId) is not null
            && !GetLoadedSegments(peerId).ContainsKey(remoteId);

    /// <inheritdoc />
    public void SaveLoadedSegments()
    {
        foreach (var (peerId, items) in _loadedSegments)
        {
            if (FindPeer(peerId) is not null)
            {
                SaveJson(GetSegmentsPath(peerId), items.Keys.ToList());
            }
        }
    }

    private string GetSegmentsPath(Guid peerId) => Path.Combine(GetPeerRoot(peerId), "segments.json");

    private ConcurrentDictionary<Guid, bool> GetLoadedSegments(Guid peerId)
        => _loadedSegments.GetOrAdd(
            peerId,
            id => new ConcurrentDictionary<Guid, bool>((LoadJson<List<Guid>>(GetSegmentsPath(id)) ?? []).Distinct().Select(i => KeyValuePair.Create(i, true))));

    /// <inheritdoc />
    public async Task<IReadOnlyList<FederationLibrary>?> GetLibrariesAsync(Guid peerId, CancellationToken cancellationToken)
        => FindPeer(peerId) is { } peer ? await FetchLibrariesAsync(peer, cancellationToken).ConfigureAwait(false) : null;

    /// <inheritdoc />
    public bool SetExcludedLibraries(Guid peerId, IReadOnlyList<Guid> libraryIds)
        => UpdatePeer(peerId, peer => peer.ExcludedLibraryIds = [.. libraryIds.Distinct()]);

    /// <inheritdoc />
    public bool SetHidden(Guid peerId, Guid itemId, bool isHidden)
        => UpdatePeer(peerId, peer =>
        {
            var others = peer.HiddenItemIds.Where(i => !i.Equals(itemId));
            peer.HiddenItemIds = isHidden ? [.. others, itemId] : [.. others];
        });

    /// <inheritdoc />
    public IReadOnlyDictionary<int, TrickplayInfoDto>? GetTrickplay(BaseItem item) => FindTrickplay(item, out _)?.Widths;

    /// <inheritdoc />
    public async Task<byte[]?> GetTrickplayTileAsync(BaseItem item, int width, int index, CancellationToken cancellationToken)
    {
        if (FindTrickplay(item, out var peer) is not { } trickplay || index < 0 || !trickplay.Widths.ContainsKey(width))
        {
            return null;
        }

        var path = string.Format(CultureInfo.InvariantCulture, "/Videos/{0:N}/Trickplay/{1}/{2}.jpg", trickplay.SourceId, width, index);
        try
        {
            return await DownloadAsync(peer!, path, i => i == MediaTypeNames.Image.Jpeg, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            // Playback works without thumbnails
            return null;
        }
    }

    private SharedTrickplay? FindTrickplay(BaseItem item, out FederationPeer? peer)
    {
        peer = null;

        // Other versions carry the same id, but can have another length
        if (item is Video { PrimaryVersionId: not null }
            || !FederationMediaSource.TryGetRemoteId(item, out var peerId, out var remoteId)
            || (peer = FindPeer(peerId)) is null)
        {
            return null;
        }

        return _trickplay.GetOrAdd(peerId, id => LoadJson<Dictionary<Guid, SharedTrickplay>>(GetTrickplayPath(id)) ?? []).GetValueOrDefault(remoteId);
    }

    private string GetTrickplayPath(Guid peerId) => Path.Combine(GetPeerRoot(peerId), "trickplay.json");

    private void SaveTrickplay(Guid peerId, List<BaseItemDto> items)
    {
        var all = new Dictionary<Guid, SharedTrickplay>();
        foreach (var item in items)
        {
            if (FederationMirror.GetMainSource(item)?.Id is not { } sourceId
                || !Guid.TryParse(sourceId, out var id)
                || item.Trickplay is null
                || !item.Trickplay.TryGetValue(sourceId, out var widths))
            {
                continue;
            }

            // Clients divide by these
            var valid = widths
                .Where(i => i.Key > 0 && i.Value is { Width: > 0, Height: > 0, TileWidth: > 0, TileHeight: > 0, Interval: > 0, ThumbnailCount: > 0 })
                .ToDictionary();
            if (valid.Count > 0)
            {
                all[item.Id] = new SharedTrickplay(id, valid);
            }
        }

        SaveJson(GetTrickplayPath(peerId), all);
        _trickplay[peerId] = all;
    }

    /// <inheritdoc />
    public async Task<FederationItemSource?> GetItemSourceAsync(BaseItem item, CancellationToken cancellationToken)
    {
        if (!FederationMediaSource.TryGetRemoteId(item, out var peerId, out var remoteId) || FindPeer(peerId) is not { } peer)
        {
            return null;
        }

        // The file has another id than the item if the peer has several versions
        var fileId = item is Video video && FederationMediaSource.TryParseUrl(video.ShortcutPath, out _, out var id) ? id : remoteId;
        var backups = GetCopies().ByPrimary.GetValueOrDefault((peerId, fileId))?.Select(i => FindPeer(i.PeerId)).OfType<FederationPeer>().DistinctBy(i => i.Id) ?? [];
        var sources = await Task.WhenAll(backups.Prepend(peer).Select(i => GetSourceAsync(i, cancellationToken))).ConfigureAwait(false);
        sources[0].Backups = sources[1..];
        return sources[0];
    }

    private async Task<FederationItemSource> GetSourceAsync(FederationPeer peer, CancellationToken cancellationToken)
    {
        if (!_status.TryGetValue(peer.Id, out var status) || status.Expires < DateTime.UtcNow)
        {
            status = (await PingAsync(peer, cancellationToken).ConfigureAwait(false), DateTime.UtcNow + _statusLifetime);
            _status[peer.Id] = status;
        }

        return new FederationItemSource { ServerName = peer.Name, IsOnline = status.IsOnline };
    }

    private async Task<bool> PingAsync(FederationPeer peer, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_statusTimeout);
        try
        {
            using var request = CreateRequest(peer, HttpMethod.Get, "/System/Info/Public");
            using var response = await CreateClient().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return false;
        }
    }

    private FederationPeer? FindPeer(Guid peerId)
    {
        lock (_stateLock)
        {
            return LoadState().Peers.Find(i => i.Id.Equals(peerId));
        }
    }

    private bool UpdatePeer(Guid peerId, Action<FederationPeer> update)
    {
        lock (_stateLock)
        {
            var state = LoadState();
            var peer = state.Peers.Find(i => i.Id.Equals(peerId));
            if (peer is null)
            {
                return false;
            }

            update(peer);
            SaveState(state);
            return true;
        }
    }

    /// <inheritdoc />
    public async Task<HttpResponseMessage?> OpenStreamAsync(Guid peerId, Guid itemId, string signature, HttpMethod method, string? range, CancellationToken cancellationToken)
    {
        string expected;
        lock (_stateLock)
        {
            expected = Sign(LoadState(), peerId, itemId);
        }

        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(signature ?? string.Empty)))
        {
            return null;
        }

        // The same file of another peer can take over at any time, even in the middle of a video
        var targets = new[] { (PeerId: peerId, FileId: itemId) }
            .Concat(GetIdenticalFiles(peerId, itemId))
            .Select(i => (Peer: FindPeer(i.PeerId), i.FileId))
            .Where(i => i.Peer is not null)
            .OrderBy(i => IsKnownOffline(i.Peer!.Id))
            .ToList();
        for (var i = 0; i < targets.Count; i++)
        {
            var isLast = i == targets.Count - 1;
            var (peer, fileId) = targets[i];
            try
            {
                var response = await OpenFileAsync(peer!, fileId, method, range, isLast, cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode || response.StatusCode is HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    return response;
                }

                if (isLast)
                {
                    RemoveRoutes(peerId, itemId);
                    return response;
                }

                response.Dispose();
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                MarkOffline(peer!.Id);
                if (isLast)
                {
                    RemoveRoutes(peerId, itemId);
                    throw ex as HttpRequestException ?? new HttpRequestException("The server did not answer.", ex);
                }

                _logger.LogInformation(ex, "{Peer} does not answer, trying the same file of another server", peer.Name);
            }
        }

        return null;
    }

    private async Task<HttpResponseMessage> OpenFileAsync(FederationPeer peer, Guid fileId, HttpMethod method, string? range, bool isLast, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(peer, method, string.Format(CultureInfo.InvariantCulture, "/Videos/{0:N}/stream?static=true", fileId));
        if (!string.IsNullOrEmpty(range) && RangeHeaderValue.TryParse(range, out var parsedRange))
        {
            request.Headers.Range = parsedRange;
        }

        // Only limits the time until the headers arrive
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (!isLast)
        {
            timeout.CancelAfter(_statusTimeout);
        }

        var response = await CreateClient().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (response.IsSuccessStatusCode && method == HttpMethod.Get)
        {
            var headers = response.Content.Headers;
            var content = new StreamContent(new MeasuredStream(
                await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false),
                _loads.GetOrAdd(peer.Id, _ => new PeerLoad())));
            foreach (var (name, values) in headers)
            {
                content.Headers.TryAddWithoutValidation(name, values);
            }

            response.Content = content;
        }

        return response;
    }

    /// <inheritdoc />
    public async Task<FederationRoute?> RouteAsync(string url, bool isStart, CancellationToken cancellationToken)
    {
        if (!FederationMediaSource.TryParseUrl(url, out var peerId, out var fileId)
            || !GetCopies().ByPrimary.TryGetValue((peerId, fileId), out var copies))
        {
            return null;
        }

        var key = (peerId, fileId);
        if (GetCurrentRoute(key, copies) is { } current && !NeedsCheck(current, isStart))
        {
            return current.Route;
        }

        // Only for this item, so that a slow server does not delay the others
        var routeLock = _routeLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await routeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var primary = copies[0].Copy.Primary;
            if (GetCurrentRoute(key, copies) is { } existing)
            {
                if (!NeedsCheck(existing, isStart))
                {
                    return existing.Route;
                }

                // Somebody else may be watching, so only choose again if the server is gone
                if (!IsKnownOffline(existing.PeerId)
                    && await GetCandidateAsync(existing.PeerId, existing.File, false, false, cancellationToken).ConfigureAwait(false) is not null)
                {
                    existing.CheckedUtc = DateTime.UtcNow;
                    return existing.Route;
                }
            }

            var files = copies
                .Select(i => (i.PeerId, i.Copy.File, IsPrimary: false))
                .Prepend((PeerId: peerId, File: primary, IsPrimary: true))
                .Where(i => !_failedFiles.TryGetValue((i.PeerId, i.File.Id), out var until) || until < DateTime.UtcNow)
                .ToList();

            // Waiting for a server that was offline a moment ago is only useful if there is no other
            var online = files.Where(i => !IsKnownOffline(i.PeerId)).ToList();
            var results = await Task.WhenAll((online.Count > 0 ? online : files)
                .Select(i => GetCandidateAsync(i.PeerId, i.File, i.IsPrimary, i.IsPrimary || i.File.IsSameCut(primary), cancellationToken))).ConfigureAwait(false);
            var candidates = results.OfType<RouteCandidate>().ToList();

            // Without a start the player may already be in the middle of the usual file
            var best = (isStart ? null : candidates.Find(i => i.IsPrimary)) ?? RouteCandidate.Pick(candidates);
            if (best is null || FindPeer(best.PeerId) is not { } peer)
            {
                _routes[key] = new ActiveRoute(peerId, primary, null, true) { ExpiresUtc = DateTime.UtcNow + _unreachableLifetime };
                return null;
            }

            var route = best.IsPrimary
                ? null
                : new FederationRoute
                {
                    ServerName = peer.Name,
                    Url = CreateStreamUrl(best.PeerId, best.FileId, best.Version) + FederationMediaSource.BackupMarker,
                    IsSameCut = best.IsSameCut,
                    IsUsualServerOnline = candidates.Exists(i => i.IsPrimary)
                };
            var file = files.Find(i => i.PeerId.Equals(best.PeerId) && i.File.Id.Equals(best.FileId)).File;
            _routes[key] = new ActiveRoute(best.PeerId, file, route, false);
            _logger.LogInformation("Playing {File} of {Count} available copies from {Peer}", best.FileId, candidates.Count, peer.Name);
            return route;
        }
        finally
        {
            routeLock.Release();
        }
    }

    /// <inheritdoc />
    public void ReportFailure(FederationRoute route)
    {
        ArgumentNullException.ThrowIfNull(route);
        if (FederationMediaSource.TryParseUrl(route.Url, out var peerId, out var fileId))
        {
            _failedFiles[(peerId, fileId)] = DateTime.UtcNow + _failedFileDelay;
            RemoveRoutes(peerId, fileId);
        }
    }

    /// <inheritdoc />
    public void ReportPlayback(string? url, bool isEnded)
    {
        if (FederationMediaSource.TryParseUrl(url, out var peerId, out var fileId)
            && _routes.TryGetValue((peerId, fileId), out var route)
            && !route.IsUnreachable)
        {
            // Some players stop and start again to change the track
            route.ExpiresUtc = DateTime.UtcNow + (isEnded ? _endedRouteLifetime : _routeLifetime);
        }
    }

    private ActiveRoute? GetCurrentRoute((Guid PeerId, Guid FileId) key, List<(Guid PeerId, BackupCopy Copy)> copies)
    {
        // The copy may have been hidden or removed in the meantime
        if (!_routes.TryGetValue(key, out var route)
            || route.ExpiresUtc < DateTime.UtcNow
            || (route.Route is not null && !copies.Exists(i => i.PeerId.Equals(route.PeerId) && i.Copy.File.Id.Equals(route.File.Id))))
        {
            return null;
        }

        if (!route.IsUnreachable)
        {
            route.ExpiresUtc = DateTime.UtcNow + _routeLifetime;
        }

        return route;
    }

    private bool NeedsCheck(ActiveRoute route, bool isStart)
        => isStart
            && !route.IsUnreachable
            && (IsKnownOffline(route.PeerId) || DateTime.UtcNow - route.CheckedUtc > _routeCheckLifetime)
            && _loads.GetValueOrDefault(route.PeerId)?.IsDelivering != true;

    private void RemoveRoutes(Guid peerId, Guid fileId)
    {
        foreach (var entry in _routes.Where(i => i.Value.PeerId.Equals(peerId) && i.Value.File.Id.Equals(fileId)))
        {
            _routes.TryRemove(entry);
        }
    }

    private async Task<RouteCandidate?> GetCandidateAsync(Guid peerId, SharedFile file, bool isPrimary, bool isSameCut, CancellationToken cancellationToken)
    {
        if (FindPeer(peerId) is not { } peer)
        {
            return null;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_statusTimeout);
        var start = Stopwatch.GetTimestamp();
        try
        {
            // This also checks that the login is valid and that the file still exists
            using var request = CreateRequest(
                peer,
                HttpMethod.Get,
                string.Format(CultureInfo.InvariantCulture, "/Items/{0:N}?userId={1:N}&fields=MediaSources", file.Id, peer.UserId));
            using var response = await CreateClient().SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var item = await response.Content.ReadFromJsonAsync<BaseItemDto>(JsonDefaults.Options, timeout.Token).ConfigureAwait(false);
            var source = item?.MediaSources?.FirstOrDefault(i => Guid.TryParse(i?.Id, out var id) && id.Equals(file.Id));
            if (source is null)
            {
                return null;
            }

            var load = _loads.GetValueOrDefault(peerId);
            return new RouteCandidate
            {
                PeerId = peerId,
                FileId = file.Id,
                Version = source.ETag,
                IsPrimary = isPrimary,
                IsSameCut = isSameCut,
                Width = source.MediaStreams?.FirstOrDefault(i => i?.Type == MediaStreamType.Video)?.Width ?? 0,
                BitsPerSecond = source.Bitrate ?? 0,
                ActiveStreams = load?.ActiveStreams ?? 0,
                BytesPerSecond = load?.BytesPerSecond,
                Latency = Stopwatch.GetElapsedTime(start)
            };
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Whatever a server answers, it must not prevent playing from another one
            _logger.LogDebug(ex, "{Peer} cannot be used to play {File}", peer.Name, file.Id);
            if (ex is HttpRequestException or OperationCanceledException)
            {
                MarkOffline(peerId);
            }

            return null;
        }
    }

    private bool IsKnownOffline(Guid peerId) => _status.TryGetValue(peerId, out var status) && !status.IsOnline && status.Expires > DateTime.UtcNow;

    private void MarkOffline(Guid peerId) => _status[peerId] = (false, DateTime.UtcNow + _statusLifetime);

    private IEnumerable<(Guid PeerId, Guid FileId)> GetIdenticalFiles(Guid peerId, Guid fileId)
    {
        var copies = GetCopies();
        if (!copies.ByPrimary.TryGetValue(copies.PrimaryByFile.GetValueOrDefault((peerId, fileId), (peerId, fileId)), out var group))
        {
            return [];
        }

        var files = group
            .Select(i => (i.PeerId, i.Copy.File))
            .Prepend((PeerId: group[0].Copy.PrimaryPeerId, File: group[0].Copy.Primary))
            .ToList();
        var current = files.Find(i => i.PeerId.Equals(peerId) && i.File.Id.Equals(fileId)).File;
        return current is null
            ? []
            : files.Where(i => !i.PeerId.Equals(peerId) && i.File.IsIdentical(current)).Select(i => (i.PeerId, i.File.Id));
    }

    private CopyIndex GetCopies()
    {
        if (_copies is { } existing)
        {
            return existing;
        }

        lock (_copiesLock)
        {
            if (_copies is { } other)
            {
                return other;
            }

            List<Guid> peers;
            lock (_stateLock)
            {
                peers = LoadState().Peers.ConvertAll(i => i.Id);
            }

            var index = new CopyIndex([], []);
            foreach (var peerId in peers)
            {
                foreach (var copy in LoadJson<List<BackupCopy>>(GetCopiesPath(peerId)) ?? [])
                {
                    var key = (copy.PrimaryPeerId, copy.Primary.Id);
                    if (!index.ByPrimary.TryGetValue(key, out var group))
                    {
                        index.ByPrimary[key] = group = [];
                    }

                    group.Add((peerId, copy));
                    index.PrimaryByFile[(peerId, copy.File.Id)] = key;
                }
            }

            _copies = index;
            return index;
        }
    }

    private void ClearCopies()
    {
        lock (_copiesLock)
        {
            _copies = null;
        }
    }

    private string GetCopiesPath(Guid peerId) => Path.Combine(GetPeerRoot(peerId), "copies.json");

    private string CreateStreamUrl(Guid peerId, Guid fileId, string? version)
    {
        string signature;
        lock (_stateLock)
        {
            signature = Sign(LoadState(), peerId, fileId);
        }

        // The version makes the scanner notice when the file was replaced on the peer
        return string.Format(
            CultureInfo.InvariantCulture,
            "{0}{1}{2:N}/{3:N}?signature={4}&v={5}",
            _appHost.GetApiUrlForLocalAccess(allowHttps: false),
            FederationMediaSource.StreamRoute,
            peerId,
            fileId,
            signature,
            Uri.EscapeDataString(version ?? string.Empty));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _syncLock.Dispose();
        foreach (var routeLock in _routeLocks.Values)
        {
            routeLock.Dispose();
        }
    }

    private static bool IsBelow(string? path, string root)
        => path is not null && Path.GetFullPath(path).StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static string Sign(FederationState state, Guid peerId, Guid itemId)
        => Convert.ToHexStringLower(HMACSHA256.HashData(
            Convert.FromHexString(state.SigningKey),
            Encoding.UTF8.GetBytes(string.Format(CultureInfo.InvariantCulture, "{0:N}/{1:N}", peerId, itemId))));

    private static IEnumerable<string> GetKeys(string prefix, IReadOnlyDictionary<string, string>? providerIds, string suffix = "")
    {
        foreach (var provider in _matchProviders)
        {
            if (providerIds is not null && providerIds.TryGetValue(provider, out var id) && !string.IsNullOrEmpty(id))
            {
                yield return string.Join('/', prefix, provider, id, suffix);
            }
        }
    }

    private static string EpisodeSuffix(int? season, int? episode)
        => string.Format(CultureInfo.InvariantCulture, "{0}x{1}", season ?? 0, episode);

    private static bool IsFromAnotherServer(BaseItemDto item)
        => item.ProviderIds is not null && item.ProviderIds.ContainsKey(FederationMediaSource.ProviderKey);

    private static KnownCopy? FindKnown(Dictionary<string, KnownCopy> known, List<string> keys)
    {
        foreach (var key in keys)
        {
            if (known.TryGetValue(key, out var copy))
            {
                return copy;
            }
        }

        return null;
    }

    private static void AddKnown(Dictionary<string, KnownCopy> known, Dictionary<string, SharedFile> files, FederationPeer peer)
    {
        foreach (var (key, file) in files)
        {
            known.TryAdd(key, new KnownCopy(null, peer.Name, peer.Id, file));
        }
    }

    private static FederationSyncItem CreateReportItem(BaseItemDto item, BaseItemKind type) => new()
    {
        Id = item.Id,
        SeriesId = item.SeriesId,
        Type = type,
        Name = item.Name,
        ProductionYear = item.ProductionYear,
        SeriesName = item.SeriesName,
        ParentIndexNumber = item.ParentIndexNumber,
        IndexNumber = item.IndexNumber
    };

    private static Guid GetFileId(BaseItemDto item, MediaSourceInfo? source) => Guid.TryParse(source?.Id, out var id) ? id : item.Id;

    private static SharedFile GetFile(BaseItemDto item)
    {
        var source = FederationMirror.GetMainSource(item);
        return new SharedFile(GetFileId(item, source), source?.Size ?? 0, source?.RunTimeTicks ?? item.RunTimeTicks ?? 0);
    }

    private static void AddFile(Dictionary<string, SharedFile> files, List<string> keys, BaseItemDto item)
    {
        var file = GetFile(item);
        foreach (var key in keys)
        {
            files.TryAdd(key, file);
        }
    }

    private static void AddBackup(List<BackupCopy> backups, KnownCopy copy, BaseItemDto item)
    {
        if (copy.File is not null && !copy.File.Id.Equals(default))
        {
            backups.Add(new BackupCopy(copy.PeerId, copy.File, GetFile(item)));
        }
    }

    private static void SetKnown(FederationSyncItem entry, KnownCopy copy)
    {
        entry.SkipReason = copy.Server is null ? FederationSkipReason.AlreadyOwned : FederationSkipReason.OnOtherServer;
        entry.ExistingPath = copy.Path;
        entry.ExistingServer = copy.Server;
    }

    private static FederationSyncSummary Summarize(List<FederationSyncItem> report, int removedCount) => new()
    {
        MovieCount = report.Count(i => i.SkipReason is null && i.Type == BaseItemKind.Movie),
        EpisodeCount = report.Count(i => i.SkipReason is null && i.Type == BaseItemKind.Episode),
        AddedCount = report.Count(i => i.IsNew),
        RemovedCount = removedCount,
        SkippedCounts = report
            .Where(i => i.SkipReason is not null)
            .GroupBy(i => i.SkipReason!.Value)
            .ToDictionary(i => i.Key.ToString(), i => i.Count())
    };

    private async Task<(FederationMirror Mirror, List<FederationSyncItem> Report)> SyncPeerAsync(
        FederationPeer peer,
        IReadOnlyList<Guid> excludedLibraries,
        Dictionary<string, KnownCopy> known,
        List<FederationMirror> mirrors,
        CancellationToken cancellationToken)
    {
        var libraries = excludedLibraries.Count == 0
            ? null
            : (await FetchLibrariesAsync(peer, cancellationToken).ConfigureAwait(false)).Select(i => i.Id).Except(excludedLibraries).ToList();

        // Receive everything before touching the mirror, so that a failure never leaves it half updated
        var movies = await GetItemsAsync(peer, libraries, "Movie", DetailFields + ",MediaSources,Trickplay", cancellationToken).ConfigureAwait(false);
        var series = await GetItemsAsync(peer, libraries, "Series", DetailFields, cancellationToken).ConfigureAwait(false);
        var seasons = await GetItemsAsync(peer, libraries, "Season", "ProviderIds", cancellationToken).ConfigureAwait(false);
        var episodes = await GetItemsAsync(peer, libraries, "Episode", DetailFields + ",MediaSources,Trickplay", cancellationToken).ConfigureAwait(false);

        // A broken database or drive looks the same as no longer sharing something, so do not remove a lot right away
        var isSameSelection = excludedLibraries.ToHashSet().SetEquals(peer.SyncedExcludedLibraryIds);
        if (isSameSelection && !peer.WasEmpty)
        {
            var available = LoadReport(peer.Id).Where(i => i.SkipReason is null).ToList();
            var seriesIds = series.Select(i => i.Id).ToHashSet();
            var lostMovies = GetSuspiciousLoss(available, BaseItemKind.Movie, movies);
            var lostEpisodes = GetSuspiciousLoss(available, BaseItemKind.Episode, episodes.Where(i => i.SeriesId is Guid id && seriesIds.Contains(id)));
            if (lostMovies + lostEpisodes > 0)
            {
                throw new CatalogShrunkException(lostMovies + lostEpisodes);
            }
        }

        await AddPeopleAsync(peer, [.. movies, .. series, .. episodes], cancellationToken).ConfigureAwait(false);
        SaveTrickplay(peer.Id, [.. movies, .. episodes]);
        var hidden = peer.HiddenItemIds.ToHashSet();

        string GetStreamUrl(BaseItemDto item, MediaSourceInfo? source) => CreateStreamUrl(peer.Id, GetFileId(item, source), source?.ETag);

        var mirror = new FederationMirror(GetPeerRoot(peer.Id), peer.Id, peer.Name, GetStreamUrl);
        mirrors.Add(mirror);
        var added = new Dictionary<string, SharedFile>();
        var backups = new List<BackupCopy>();
        var report = new List<FederationSyncItem>(movies.Count + episodes.Count);

        foreach (var movie in movies)
        {
            var entry = CreateReportItem(movie, BaseItemKind.Movie);
            report.Add(entry);
            if (IsFromAnotherServer(movie))
            {
                entry.SkipReason = FederationSkipReason.NotOwnedByPeer;
                continue;
            }

            if (hidden.Contains(movie.Id))
            {
                entry.SkipReason = FederationSkipReason.Hidden;
                continue;
            }

            var keys = GetKeys("movie", movie.ProviderIds).ToList();
            if (FindKnown(known, keys) is { } copy)
            {
                SetKnown(entry, copy);
                AddBackup(backups, copy, movie);
                continue;
            }

            AddFile(added, keys, movie);
            var file = await mirror.AddMovieAsync(movie, cancellationToken).ConfigureAwait(false);
            entry.Path = file.Path;
            entry.IsNew = file.IsNew;
            AddImages(mirror, peer, movie, Path.GetDirectoryName(file.Path)!);
            AddSubtitles(mirror, peer, movie, FederationMirror.GetMainSource(movie), file.Path);
            foreach (var (path, source) in await mirror.AddVersionsAsync(movie, file.Path, cancellationToken).ConfigureAwait(false))
            {
                AddSubtitles(mirror, peer, movie, source, path);
            }
        }

        var seriesById = series.Where(i => !IsFromAnotherServer(i)).ToDictionary(i => i.Id);
        var usedSeries = new HashSet<Guid>();
        foreach (var episode in episodes)
        {
            var entry = CreateReportItem(episode, BaseItemKind.Episode);
            report.Add(entry);
            if (IsFromAnotherServer(episode))
            {
                entry.SkipReason = FederationSkipReason.NotOwnedByPeer;
                continue;
            }

            if (episode.SeriesId is not Guid seriesId || !seriesById.TryGetValue(seriesId, out var show))
            {
                entry.SkipReason = FederationSkipReason.MissingSeries;
                continue;
            }

            if (hidden.Contains(episode.Id) || hidden.Contains(seriesId))
            {
                entry.SkipReason = FederationSkipReason.Hidden;
                continue;
            }

            if (episode.IndexNumber is null)
            {
                entry.SkipReason = FederationSkipReason.MissingEpisodeNumber;
                continue;
            }

            var keys = GetKeys("episode", show.ProviderIds, EpisodeSuffix(episode.ParentIndexNumber, episode.IndexNumber)).ToList();
            if (FindKnown(known, keys) is { } copy)
            {
                SetKnown(entry, copy);
                AddBackup(backups, copy, episode);
                continue;
            }

            if (usedSeries.Add(seriesId))
            {
                var folder = await mirror.AddSeriesAsync(show, cancellationToken).ConfigureAwait(false);
                AddImages(mirror, peer, show, folder);
            }

            if (await mirror.AddEpisodeAsync(episode, cancellationToken).ConfigureAwait(false) is { } file)
            {
                entry.Path = file.Path;
                entry.IsNew = file.IsNew;
                AddFile(added, keys, episode);
                AddImage(mirror, peer, episode, ImageType.Primary, Path.ChangeExtension(file.Path, null) + "-thumb.jpg", "format=Jpg&maxWidth=640&quality=85");
                AddSubtitles(mirror, peer, episode, FederationMirror.GetMainSource(episode), file.Path);
            }
            else
            {
                entry.SkipReason = FederationSkipReason.DuplicateOnPeer;
            }
        }

        // A show can have the same season twice, for example in two folders
        var seasonFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var season in seasons)
        {
            if (season.SeriesId is Guid seriesId
                && season.IndexNumber is int number
                && mirror.GetSeasonFolder(seriesId, number) is { } folder
                && seasonFolders.Add(folder))
            {
                await mirror.AddSeasonAsync(folder, season, cancellationToken).ConfigureAwait(false);
                AddImage(mirror, peer, season, ImageType.Primary, Path.Combine(folder, "poster.jpg"), "format=Jpg&maxHeight=900&quality=90");
            }
        }

        await mirror.DownloadFilesAsync(cancellationToken).ConfigureAwait(false);
        mirror.Prune();

        // Later peers skip what this one provides
        AddKnown(known, added, peer);
        SaveJson(GetKnownPath(peer.Id), added);
        SaveJson(GetCopiesPath(peer.Id), backups);
        ClearCopies();

        return (mirror, report);
    }

    /// <summary>
    /// Counts the available items that are gone, if these are all or so many that it does not look intended.
    /// </summary>
    private static int GetSuspiciousLoss(List<FederationSyncItem> available, BaseItemKind type, IEnumerable<BaseItemDto> current)
    {
        // Moving files changes the ids, but the title stays
        static (string?, int?, int?) GetTitle(FederationSyncItem item)
            => item.Type == BaseItemKind.Movie
                ? (item.Name, item.ProductionYear, null)
                : (item.SeriesName, item.ParentIndexNumber, item.IndexNumber);

        var previous = available.Where(i => i.Type == type).ToList();
        var items = current.Select(i => CreateReportItem(i, type)).ToList();
        var ids = items.Select(i => i.Id).ToHashSet();
        var titles = items.Select(GetTitle).ToHashSet();
        var lost = previous.Count(i => !ids.Contains(i.Id) && !titles.Contains(GetTitle(i)));
        return lost == previous.Count || (lost >= MinSuspiciousLoss && lost * 4 >= previous.Count) ? lost : 0;
    }

    private async Task<List<FederationLibrary>> FetchLibrariesAsync(FederationPeer peer, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(peer, HttpMethod.Get, string.Format(CultureInfo.InvariantCulture, "/UserViews?userId={0:N}", peer.UserId));
        using var response = await CreateClient().SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var views = await response.Content.ReadFromJsonAsync<QueryResult<BaseItemDto>>(JsonDefaults.Options, cancellationToken).ConfigureAwait(false)
            ?? throw new JsonException("The server returned an empty response.");

        // Libraries without a type have mixed content
        return views.Items
            .Where(i => i.CollectionType is null or CollectionType.movies or CollectionType.tvshows)
            .Select(i => new FederationLibrary { Id = i.Id, Name = i.Name ?? string.Empty, IsExcluded = peer.ExcludedLibraryIds.Contains(i.Id) })
            .ToList();
    }

    private async Task<List<BaseItemDto>> GetItemsAsync(FederationPeer peer, List<Guid>? libraries, string type, string fields, CancellationToken cancellationToken)
    {
        var items = new Dictionary<Guid, BaseItemDto>();
        if (libraries is null)
        {
            await AddItemsAsync(items, peer, null, type, fields, cancellationToken).ConfigureAwait(false);
        }

        foreach (var library in libraries ?? [])
        {
            await AddItemsAsync(items, peer, library, type, fields, cancellationToken).ConfigureAwait(false);
        }

        // Ordering by id keeps generated names stable
        return items.Values
            .OrderBy(i => i.Id)
            .ToList();
    }

    /// <summary>
    /// Adds the cast and crew, which is only requested for items that changed on the peer.
    /// </summary>
    private async Task AddPeopleAsync(FederationPeer peer, List<BaseItemDto> items, CancellationToken cancellationToken)
    {
        var path = Path.Combine(GetPeerRoot(peer.Id), "people.json");
        var previous = LoadJson<Dictionary<Guid, CachedPeople>>(path) ?? [];
        var current = new Dictionary<Guid, CachedPeople>(items.Count);
        var missing = new Dictionary<Guid, BaseItemDto>();
        foreach (var item in items.Where(i => !IsFromAnotherServer(i)))
        {
            if (item.Etag is not null && previous.TryGetValue(item.Id, out var cached) && string.Equals(cached.Etag, item.Etag, StringComparison.Ordinal))
            {
                current[item.Id] = cached;
                item.People = [.. cached.People];
            }
            else
            {
                missing[item.Id] = item;
            }
        }

        foreach (var chunk in missing.Values.Chunk(PeoplePageSize))
        {
            using var request = CreateRequest(
                peer,
                HttpMethod.Get,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "/Items?userId={0:N}&enableUserData=false&enableImages=false&fields=People&ids={1}",
                    peer.UserId,
                    string.Join(',', chunk.Select(i => i.Id.ToString("N", CultureInfo.InvariantCulture)))));
            using var response = await CreateClient().SendAsync(request, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var page = await response.Content.ReadFromJsonAsync<QueryResult<BaseItemDto>>(JsonDefaults.Options, cancellationToken).ConfigureAwait(false);
            foreach (var result in page?.Items ?? [])
            {
                if (missing.TryGetValue(result.Id, out var item))
                {
                    var people = (result.People ?? []).Select(i => new BaseItemPerson { Name = i.Name, Role = i.Role, Type = i.Type }).ToArray();
                    item.People = people;
                    current[item.Id] = new CachedPeople(item.Etag ?? string.Empty, people);
                }
            }
        }

        if (missing.Count > 0 || current.Count != previous.Count)
        {
            SaveJson(path, current);
        }
    }

    private async Task AddItemsAsync(Dictionary<Guid, BaseItemDto> items, FederationPeer peer, Guid? library, string type, string fields, CancellationToken cancellationToken)
    {
        var start = 0;
        while (true)
        {
            var path = string.Format(
                CultureInfo.InvariantCulture,
                "/Items?userId={0:N}&includeItemTypes={1}&recursive=true&collapseBoxSetItems=false&excludeLocationTypes=Virtual&enableUserData=false&sortBy=SortName,DateCreated&fields={2}&startIndex={3}&limit={4}",
                peer.UserId,
                type,
                fields,
                start,
                PageSize);
            if (library is not null)
            {
                path += string.Format(CultureInfo.InvariantCulture, "&parentId={0:N}", library);
            }

            using var request = CreateRequest(peer, HttpMethod.Get, path);
            using var response = await CreateClient().SendAsync(request, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var page = await response.Content.ReadFromJsonAsync<QueryResult<BaseItemDto>>(JsonDefaults.Options, cancellationToken).ConfigureAwait(false)
                ?? throw new JsonException("The server returned an empty response.");

            foreach (var item in page.Items)
            {
                items[item.Id] = item;
            }

            start += page.Items.Count;
            if (start >= page.TotalRecordCount)
            {
                break;
            }

            if (page.Items.Count == 0)
            {
                throw new HttpRequestException("The server returned an incomplete list.");
            }
        }
    }

    private void AddImages(FederationMirror mirror, FederationPeer peer, BaseItemDto item, string folder)
    {
        AddImage(mirror, peer, item, ImageType.Primary, Path.Combine(folder, "poster.jpg"), "format=Jpg&maxHeight=900&quality=90");
        AddImage(mirror, peer, item, ImageType.Thumb, Path.Combine(folder, "landscape.jpg"), "format=Jpg&maxWidth=800&quality=85");
        AddImage(mirror, peer, item, ImageType.Logo, Path.Combine(folder, "logo.png"), "format=Png&maxWidth=800");
        AddImage(mirror, peer, item, ImageType.Backdrop, Path.Combine(folder, "backdrop.jpg"), "format=Jpg&maxWidth=1920&quality=80");
    }

    private void AddImage(FederationMirror mirror, FederationPeer peer, BaseItemDto item, ImageType type, string path, string format)
    {
        string? tag = null;
        if (type == ImageType.Backdrop)
        {
            tag = item.BackdropImageTags?.FirstOrDefault();
        }
        else
        {
            item.ImageTags?.TryGetValue(type, out tag);
        }

        if (string.IsNullOrEmpty(tag))
        {
            return;
        }

        var url = string.Format(CultureInfo.InvariantCulture, "/Items/{0:N}/Images/{1}?{2}", item.Id, type, format);
        var contentType = type == ImageType.Logo ? "image/png" : "image/jpeg";
        mirror.AddFile(path, tag, token => DownloadAsync(peer, url, i => i == contentType, token));
    }

    private void AddSubtitles(FederationMirror mirror, FederationPeer peer, BaseItemDto item, MediaSourceInfo? source, string videoPath)
    {
        if (source is null)
        {
            return;
        }

        // Nothing tells when only the text of a subtitle was corrected, so look again once a week, on different days
        var week = ((DateTime.UtcNow.Ticks / TimeSpan.TicksPerDay) + item.Id.ToByteArray()[0]) / SubtitleCheckDays;
        foreach (var (stream, format, fileName) in FederationSubtitles.GetFiles(Path.GetFileNameWithoutExtension(videoPath), source.MediaStreams))
        {
            var url = string.Format(
                CultureInfo.InvariantCulture,
                "/Videos/{0:N}/{1}/Subtitles/{2}/Stream.{3}",
                item.Id,
                Uri.EscapeDataString(source.Id ?? string.Empty),
                stream.Index,
                format);
            mirror.AddFile(
                Path.Combine(Path.GetDirectoryName(videoPath)!, fileName),
                string.Format(CultureInfo.InvariantCulture, "{0}/{1}/{2}/{3}", source.ETag, stream.Index, item.Etag, week),
                async token => await DownloadAsync(peer, url, null, token).ConfigureAwait(false) is { } content && FederationSubtitles.IsValid(content, format)
                    ? content
                    : null);
        }
    }

    private async Task<byte[]?> DownloadAsync(FederationPeer peer, string path, Func<string?, bool>? isExpectedType, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_downloadTimeout);
        try
        {
            using var request = CreateRequest(peer, HttpMethod.Get, path);
            using var response = await CreateClient().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode
                || (isExpectedType is not null && !isExpectedType(response.Content.Headers.ContentType?.MediaType))
                || response.Content.Headers.ContentLength > MaxDownloadBytes)
            {
                _logger.LogDebug("Could not download {Path} from {Peer}: {Status}", path, peer.Name, response.StatusCode);
                return null;
            }

            await response.Content.LoadIntoBufferAsync(MaxDownloadBytes, timeout.Token).ConfigureAwait(false);
            return await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogDebug(ex, "Could not download {Path} from {Peer}", path, peer.Name);
            throw new HttpRequestException("The server did not answer.", ex);
        }
    }

    /// <summary>
    /// Removes library entries of deleted mirror files. A library scan does not do this if the whole folder is
    /// empty or gone, because for regular media that usually means that a drive is not connected.
    /// </summary>
    private void RemoveStaleItems(string root)
    {
        // Children first, so that nothing is deleted twice through its parent
        foreach (var kind in new[] { BaseItemKind.Movie, BaseItemKind.Episode, BaseItemKind.Season, BaseItemKind.Series })
        {
            var items = _libraryManager.GetItemList(new InternalItemsQuery { IncludeItemTypes = [kind], Recursive = true });
            foreach (var item in items)
            {
                if (IsBelow(item.Path, root) && !File.Exists(item.Path) && !Directory.Exists(item.Path))
                {
                    _libraryManager.DeleteItem(item, new DeleteOptions { DeleteFileLocation = false });
                }
            }
        }
    }

    private Dictionary<string, KnownCopy> GetLocalKeys()
    {
        var known = new Dictionary<string, KnownCopy>(StringComparer.OrdinalIgnoreCase);
        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode],
            IsVirtualItem = false,
            Recursive = true,
            DtoOptions = new DtoOptions(false) { Fields = [ItemFields.ProviderIds] }
        });

        var seriesIds = new Dictionary<Guid, Dictionary<string, string>?>();
        foreach (var item in items)
        {
            if (item.Path is null || IsBelow(item.Path, MirrorRoot))
            {
                continue;
            }

            var copy = new KnownCopy(item.Path, null, default, null);
            if (item is Episode episode)
            {
                if (!seriesIds.TryGetValue(episode.SeriesId, out var ids))
                {
                    ids = _libraryManager.GetItemById(episode.SeriesId)?.ProviderIds;
                    seriesIds[episode.SeriesId] = ids;
                }

                for (var number = episode.IndexNumber; number <= (episode.IndexNumberEnd ?? episode.IndexNumber); number++)
                {
                    AddKnown(GetKeys("episode", ids, EpisodeSuffix(episode.ParentIndexNumber, number)), copy);
                }
            }
            else
            {
                AddKnown(GetKeys("movie", item.ProviderIds), copy);
            }
        }

        return known;

        void AddKnown(IEnumerable<string> keys, KnownCopy copy)
        {
            foreach (var key in keys)
            {
                known.TryAdd(key, copy);
            }
        }
    }

    private HttpClient CreateClient() => _httpClientFactory.CreateClient(NamedClient.Default);

    private HttpRequestMessage CreateRequest(FederationPeer peer, HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, peer.Url + path);
        var value = string.Format(
            CultureInfo.InvariantCulture,
            "MediaBrowser Client=\"Jellyfin Federation\", Device=\"Jellyfin Server\", DeviceId=\"{0}\", Version=\"{1}\"",
            _appHost.SystemId,
            _appHost.ApplicationVersionString);
        if (peer.AccessToken.Length > 0)
        {
            value += ", Token=\"" + Uri.EscapeDataString(peer.AccessToken) + "\"";
        }

        request.Headers.TryAddWithoutValidation("Authorization", value);
        return request;
    }

    private string GetPeerRoot(Guid peerId)
        => Path.Combine(MirrorRoot, peerId.ToString("N", CultureInfo.InvariantCulture));

    private FederationPeerInfo ToInfo(FederationPeer peer) => new()
    {
        Id = peer.Id,
        Name = peer.Name,
        Url = peer.Url,
        MoviesPath = Path.Combine(GetPeerRoot(peer.Id), "Movies"),
        ShowsPath = Path.Combine(GetPeerRoot(peer.Id), "Shows"),
        LastSyncUtc = peer.LastSyncUtc,
        LastError = peer.LastError,
        ItemCount = peer.ItemCount,
        IsSyncing = _syncingPeerId is { } syncingId && peer.Id.Equals(syncingId),
        LastSyncSummary = peer.LastSyncSummary,
        IsLoginExpired = peer.IsLoginExpired,
        History = peer.History
    };

    private string GetKnownPath(Guid peerId) => Path.Combine(GetPeerRoot(peerId), "known.json");

    private Dictionary<string, SharedFile> LoadKnown(Guid peerId)
    {
        if (LoadJson<Dictionary<string, SharedFile>>(GetKnownPath(peerId)) is { } files)
        {
            return files;
        }

        // Version 12.4-3 and older only stored the keys
        var keys = LoadJson<List<string>>(Path.Combine(GetPeerRoot(peerId), "keys.json")) ?? [];
        return keys.Distinct().ToDictionary(i => i, _ => new SharedFile(default, 0, 0));
    }

    private T? LoadJson<T>(string path)
        where T : class
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), JsonDefaults.Options) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            // Everything that is loaded here is created again by a sync
            _logger.LogWarning(ex, "Could not read {Path}", path);
            return null;
        }
    }

    private static void SaveJson<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(value, JsonDefaults.Options));
        File.Move(temp, path, true);
    }

    private string GetReportPath(Guid peerId) => Path.Combine(GetPeerRoot(peerId), "report.json");

    private List<FederationSyncItem> LoadReport(Guid peerId)
    {
        var path = GetReportPath(peerId);
        lock (_reportLock)
        {
            return LoadJson<List<FederationSyncItem>>(path) ?? [];
        }
    }

    private void SaveReport(Guid peerId, List<FederationSyncItem> report)
    {
        var sorted = report
            .OrderBy(i => i.Type == BaseItemKind.Movie ? 0 : 1)
            .ThenBy(i => i.SeriesName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(i => i.ParentIndexNumber)
            .ThenBy(i => i.IndexNumber)
            .ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        var path = GetReportPath(peerId);
        lock (_reportLock)
        {
            SaveJson(path, sorted);
        }
    }

    private FederationState LoadState()
    {
        if (_state is not null)
        {
            return _state;
        }

        // A damaged file throws here instead of being replaced, since that would lose all connections
        var state = File.Exists(StatePath)
            ? JsonSerializer.Deserialize<FederationState>(File.ReadAllBytes(StatePath), JsonDefaults.Options) ?? new FederationState()
            : new FederationState();
        if (state.SigningKey.Length == 0)
        {
            state.SigningKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            SaveState(state);
        }

        return _state = state;
    }

    private void SaveState(FederationState state)
    {
        SaveJson(StatePath, state);
    }

    /// <summary>
    /// A copy that makes the same item of a peer unnecessary: a local file, or an item of another peer.
    /// </summary>
    private sealed record KnownCopy(string? Path, string? Server, Guid PeerId, SharedFile? File);

    private sealed record CopyIndex(
        Dictionary<(Guid PeerId, Guid FileId), List<(Guid PeerId, BackupCopy Copy)>> ByPrimary,
        Dictionary<(Guid PeerId, Guid FileId), (Guid PeerId, Guid FileId)> PrimaryByFile);

    private sealed class ActiveRoute(Guid peerId, SharedFile file, FederationRoute? route, bool isUnreachable)
    {
        public Guid PeerId { get; } = peerId;

        public SharedFile File { get; } = file;

        public FederationRoute? Route { get; } = route;

        public bool IsUnreachable { get; } = isUnreachable;

        public DateTime CheckedUtc { get; set; } = DateTime.UtcNow;

        public DateTime ExpiresUtc { get; set; } = DateTime.UtcNow + _routeLifetime;
    }

    private sealed class CatalogShrunkException(int count)
        : Exception(string.Format(CultureInfo.InvariantCulture, "Titles that suddenly disappeared from the server: {0}. If they are still gone at the next sync, they are removed here as well.", count));

    private sealed class LoginResult
    {
        public string? AccessToken { get; set; }

        public string? ServerId { get; set; }

        public LoginUser? User { get; set; }
    }

    private sealed class LoginUser
    {
        public Guid Id { get; set; }
    }
}
