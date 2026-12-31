using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Extensions.Json;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Federation;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Logging;

namespace Emby.Server.Implementations.Federation;

/// <summary>
/// Default implementation of <see cref="IFederationManager"/>.
/// </summary>
public sealed class FederationManager : IFederationManager, IDisposable
{
    private const int PageSize = 500;
    private const long MaxImageBytes = 10 * 1024 * 1024;
    private static readonly string[] _matchProviders = ["Imdb", "Tmdb", "Tvdb"];

    private readonly IApplicationPaths _appPaths;
    private readonly IServerApplicationHost _appHost;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<FederationManager> _logger;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly Lock _stateLock = new();
    private FederationState? _state;

    /// <summary>
    /// Initializes a new instance of the <see cref="FederationManager"/> class.
    /// </summary>
    /// <param name="appPaths">The application paths.</param>
    /// <param name="appHost">The application host.</param>
    /// <param name="httpClientFactory">The http client factory.</param>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="logger">The logger.</param>
    public FederationManager(
        IApplicationPaths appPaths,
        IServerApplicationHost appHost,
        IHttpClientFactory httpClientFactory,
        ILibraryManager libraryManager,
        ILogger<FederationManager> logger)
    {
        _appPaths = appPaths;
        _appHost = appHost;
        _httpClientFactory = httpClientFactory;
        _libraryManager = libraryManager;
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
        var changed = false;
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
                var count = peer.ItemCount;
                try
                {
                    var mirror = await SyncPeerAsync(peer, known, cancellationToken).ConfigureAwait(false);
                    if (mirror.Changed)
                    {
                        changed = true;
                        RemoveStaleItems(GetPeerRoot(peer.Id));
                    }

                    count = mirror.Count;
                    _logger.LogInformation("Synchronized {Count} items from {Peer}", count, peer.Name);
                }
                catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or UnauthorizedAccessException
                    || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
                {
                    // Keep what is there, the peer may just be offline
                    _logger.LogError(ex, "Could not synchronize {Peer}", peer.Name);
                    error = ex.Message;
                }

                lock (_stateLock)
                {
                    peer.LastError = error;
                    peer.ItemCount = count;
                    peer.LastSyncUtc = error is null ? DateTime.UtcNow : peer.LastSyncUtc;
                    SaveState(LoadState());
                }

                progress.Report(100d * (i + 1) / peers.Count);
            }
        }
        finally
        {
            _syncLock.Release();
        }

        if (changed)
        {
            _libraryManager.QueueLibraryScan();
        }
    }

    /// <inheritdoc />
    public async Task<HttpResponseMessage?> OpenStreamAsync(Guid peerId, Guid itemId, string signature, HttpMethod method, string? range, CancellationToken cancellationToken)
    {
        FederationPeer? peer;
        string expected;
        lock (_stateLock)
        {
            var state = LoadState();
            peer = state.Peers.Find(i => i.Id.Equals(peerId));
            expected = Sign(state, peerId, itemId);
        }

        if (peer is null
            || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(signature ?? string.Empty)))
        {
            return null;
        }

        using var request = CreateRequest(peer, method, string.Format(CultureInfo.InvariantCulture, "/Videos/{0:N}/stream?static=true", itemId));
        if (!string.IsNullOrEmpty(range) && RangeHeaderValue.TryParse(range, out var parsedRange))
        {
            request.Headers.Range = parsedRange;
        }

        return await CreateClient().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _syncLock.Dispose();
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

    private async Task<FederationMirror> SyncPeerAsync(FederationPeer peer, HashSet<string> known, CancellationToken cancellationToken)
    {
        // Receive everything before touching the mirror, so that a failure never leaves it half updated
        var movies = await GetItemsAsync(peer, "Movie", cancellationToken).ConfigureAwait(false);
        var series = await GetItemsAsync(peer, "Series", cancellationToken).ConfigureAwait(false);
        var episodes = await GetItemsAsync(peer, "Episode", cancellationToken).ConfigureAwait(false);

        var localUrl = _appHost.GetApiUrlForLocalAccess(allowHttps: false);
        string GetStreamUrl(BaseItemDto item)
        {
            string signature;
            lock (_stateLock)
            {
                signature = Sign(LoadState(), peer.Id, item.Id);
            }

            // The version makes the scanner notice when the file was replaced on the peer
            var version = item.MediaSources?.FirstOrDefault()?.ETag ?? string.Empty;
            return string.Format(
                CultureInfo.InvariantCulture,
                "{0}{1}{2:N}/{3:N}?signature={4}&v={5}",
                localUrl,
                FederationMediaSource.StreamRoute,
                peer.Id,
                item.Id,
                signature,
                Uri.EscapeDataString(version));
        }

        var mirror = new FederationMirror(GetPeerRoot(peer.Id), peer.Id, peer.Name, GetStreamUrl);
        var added = new List<string>();

        foreach (var movie in movies)
        {
            var keys = GetKeys("movie", movie.ProviderIds).ToList();
            if (keys.Exists(known.Contains))
            {
                continue;
            }

            added.AddRange(keys);
            var folder = await mirror.AddMovieAsync(movie, cancellationToken).ConfigureAwait(false);
            await SavePosterAsync(peer, movie, folder, cancellationToken).ConfigureAwait(false);
        }

        var seriesById = series.ToDictionary(i => i.Id);
        var usedSeries = new HashSet<Guid>();
        foreach (var episode in episodes)
        {
            if (episode.SeriesId is not Guid seriesId || !seriesById.TryGetValue(seriesId, out var show))
            {
                continue;
            }

            var keys = GetKeys("episode", show.ProviderIds, EpisodeSuffix(episode.ParentIndexNumber, episode.IndexNumber)).ToList();
            if (keys.Exists(known.Contains))
            {
                continue;
            }

            if (usedSeries.Add(seriesId))
            {
                var folder = await mirror.AddSeriesAsync(show, cancellationToken).ConfigureAwait(false);
                await SavePosterAsync(peer, show, folder, cancellationToken).ConfigureAwait(false);
            }

            if (await mirror.AddEpisodeAsync(episode, cancellationToken).ConfigureAwait(false))
            {
                added.AddRange(keys);
            }
        }

        mirror.Prune();

        // Later peers skip what this one provides
        known.UnionWith(added);
        return mirror;
    }

    private async Task<List<BaseItemDto>> GetItemsAsync(FederationPeer peer, string type, CancellationToken cancellationToken)
    {
        var items = new Dictionary<Guid, BaseItemDto>();
        var start = 0;
        while (true)
        {
            var path = string.Format(
                CultureInfo.InvariantCulture,
                "/Items?userId={0:N}&includeItemTypes={1}&recursive=true&collapseBoxSetItems=false&excludeLocationTypes=Virtual&enableUserData=false&sortBy=SortName,DateCreated&fields=ProviderIds,Overview,Genres,OriginalTitle,MediaSources&startIndex={2}&limit={3}",
                peer.UserId,
                type,
                start,
                PageSize);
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

        // Skip what the peer itself gets from others. Ordering by id keeps generated names stable.
        return items.Values
            .Where(i => i.ProviderIds is null || !i.ProviderIds.ContainsKey(FederationMediaSource.ProviderKey))
            .OrderBy(i => i.Id)
            .ToList();
    }

    private async Task SavePosterAsync(FederationPeer peer, BaseItemDto item, string folder, CancellationToken cancellationToken)
    {
        var target = Path.Combine(folder, "poster.jpg");
        if (File.Exists(target) || item.ImageTags is null || !item.ImageTags.ContainsKey(ImageType.Primary))
        {
            return;
        }

        try
        {
            using var request = CreateRequest(
                peer,
                HttpMethod.Get,
                string.Format(CultureInfo.InvariantCulture, "/Items/{0:N}/Images/Primary?format=Jpg&maxHeight=900&quality=90", item.Id));
            using var response = await CreateClient().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode
                || response.Content.Headers.ContentType?.MediaType != "image/jpeg"
                || response.Content.Headers.ContentLength > MaxImageBytes)
            {
                return;
            }

            await response.Content.LoadIntoBufferAsync(MaxImageBytes, cancellationToken).ConfigureAwait(false);
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            await File.WriteAllBytesAsync(target, bytes, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogDebug(ex, "Could not download the poster of {Item} from {Peer}", item.Id, peer.Name);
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

    private HashSet<string> GetLocalKeys()
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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

            if (item is Episode episode)
            {
                if (!seriesIds.TryGetValue(episode.SeriesId, out var ids))
                {
                    ids = _libraryManager.GetItemById(episode.SeriesId)?.ProviderIds;
                    seriesIds[episode.SeriesId] = ids;
                }

                for (var number = episode.IndexNumber; number <= (episode.IndexNumberEnd ?? episode.IndexNumber); number++)
                {
                    known.UnionWith(GetKeys("episode", ids, EpisodeSuffix(episode.ParentIndexNumber, number)));
                }
            }
            else
            {
                known.UnionWith(GetKeys("movie", item.ProviderIds));
            }
        }

        return known;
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
        ItemCount = peer.ItemCount
    };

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
        var temp = StatePath + ".tmp";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(state, JsonDefaults.Options));
        File.Move(temp, StatePath, true);
    }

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
