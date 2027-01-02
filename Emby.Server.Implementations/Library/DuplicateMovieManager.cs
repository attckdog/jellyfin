using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Extensions;
using Jellyfin.Extensions.Json;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Federation;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Logging;

namespace Emby.Server.Implementations.Library;

/// <inheritdoc />
public sealed class DuplicateMovieManager : IDuplicateMovieManager, IDisposable
{
    private static readonly StringComparison _pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly ILibraryManager _libraryManager;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userDataManager;
    private readonly IFederationManager _federationManager;
    private readonly ILogger<DuplicateMovieManager> _logger;
    private readonly string _ignoredPath;
    private readonly Lock _ignoredLock = new();

    // Two requests at the same time could each delete the copy that the other one keeps
    private readonly SemaphoreSlim _removeLock = new(1, 1);

    /// <summary>
    /// Initializes a new instance of the <see cref="DuplicateMovieManager"/> class.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="mediaSourceManager">The media source manager.</param>
    /// <param name="userManager">The user manager.</param>
    /// <param name="userDataManager">The user data manager.</param>
    /// <param name="federationManager">The federation manager.</param>
    /// <param name="applicationPaths">The application paths.</param>
    /// <param name="logger">The logger.</param>
    public DuplicateMovieManager(
        ILibraryManager libraryManager,
        IMediaSourceManager mediaSourceManager,
        IUserManager userManager,
        IUserDataManager userDataManager,
        IFederationManager federationManager,
        IApplicationPaths applicationPaths,
        ILogger<DuplicateMovieManager> logger)
    {
        _libraryManager = libraryManager;
        _mediaSourceManager = mediaSourceManager;
        _userManager = userManager;
        _userDataManager = userDataManager;
        _federationManager = federationManager;
        _logger = logger;
        _ignoredPath = Path.Combine(applicationPaths.DataPath, "ignored-duplicates.json");
    }

    /// <inheritdoc />
    public void Dispose() => _removeLock.Dispose();

    /// <inheritdoc />
    public IReadOnlyList<DuplicateMovieGroup> GetGroups(User? user)
    {
        var videos = GetVideos(BaseItemKind.Movie);
        var peers = _federationManager.GetPeers().ToDictionary(i => i.Id, i => i.Name);
        var locations = GetLibraryLocations();
        var folders = user is null ? [] : _libraryManager.GetUserRootFolder().Children.OfType<Folder>().ToList();
        List<Guid[]> ignored;
        lock (_ignoredLock)
        {
            ignored = LoadIgnored();
        }

        var groups = new List<DuplicateMovieGroup>();
        foreach (var (movies, isMatchedByName) in FindDuplicates(videos))
        {
            var ids = movies.Select(i => i.Id).ToList();
            groups.Add(new DuplicateMovieGroup
            {
                IsMatchedByName = isMatchedByName,
                IsSuspicious = DuplicateMovieMatcher.IsSuspicious(movies),
                IsIgnored = ignored.Any(i => ids.TrueForAll(i.Contains)),
                Movies = [.. movies
                    .OrderBy(i => FederationMediaSource.TryGetRemoteId(i, out _, out _))
                    .ThenByDescending(i => i.Width)
                    .ThenByDescending(i => i.TotalBitrate ?? 0)
                    .ThenByDescending(i => i.Size ?? 0)
                    .ThenBy(i => i.Path, StringComparer.Ordinal)
                    .Select(i => Describe(i, videos, peers, GetBlocker(i, videos, locations, user, folders)))]
            });
        }

        return [.. groups.OrderBy(i => i.Movies[0].Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(i => i.Movies[0].ProductionYear)];
    }

    /// <inheritdoc />
    public async Task<DuplicateRemovalResult?> RemoveAsync(IReadOnlyList<Guid> keepIds, IReadOnlyList<Guid> removeIds, User? user, CancellationToken cancellationToken)
    {
        await _removeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The page can be older than the last scan
            var movies = GetVideos(BaseItemKind.Movie);
            var group = FindDuplicates(movies).Select(i => i.Movies).FirstOrDefault(i => keepIds.Count > 0 && i.Any(j => j.Id.Equals(keepIds[0])));
            var groupIds = group?.Select(i => i.Id).ToHashSet();
            if (groupIds is null
                || removeIds.Count == 0
                || keepIds.Intersect(removeIds).Any()
                || !groupIds.SetEquals(keepIds.Concat(removeIds)))
            {
                return null;
            }

            var kept = keepIds.Select(i => _libraryManager.GetItemById<Movie>(i)).ToList();
            var removed = removeIds.Distinct().Select(i => _libraryManager.GetItemById<Movie>(i)).ToList();
            if (kept.Contains(null) || removed.Contains(null))
            {
                return null;
            }

            foreach (var movie in kept)
            {
                if (!IsShared(movie!) && !File.Exists(movie!.Path) && !Directory.Exists(movie.Path))
                {
                    return new DuplicateRemovalResult { Blocker = DuplicateRemovalBlocker.KeptFileMissing, Path = movie.Path };
                }
            }

            // Check everything first, so that a problem does not leave it half done
            var videos = GetVideos(BaseItemKind.Movie, BaseItemKind.Video, BaseItemKind.Trailer, BaseItemKind.MusicVideo, BaseItemKind.Episode);
            var locations = GetLibraryLocations();
            var folders = user is null ? [] : _libraryManager.GetUserRootFolder().Children.OfType<Folder>().ToList();
            foreach (var movie in removed)
            {
                var blocker = GetBlocker(movie!, videos, locations, user, folders) ?? GetFileBlocker(movie!, kept!);
                if (blocker is not null)
                {
                    return new DuplicateRemovalResult { Blocker = blocker, Path = movie!.Path };
                }
            }

            var result = new DuplicateRemovalResult();
            foreach (var movie in removed)
            {
                try
                {
                    await RemoveAsync(movie!, kept[0]!, cancellationToken).ConfigureAwait(false);
                    result.RemovedCount++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogError(ex, "Could not delete the duplicate {Path}", movie!.Path);
                    result.Blocker = DuplicateRemovalBlocker.DiskError;
                    result.Path = movie.Path;
                    break;
                }
            }

            return result;
        }
        finally
        {
            _removeLock.Release();
        }
    }

    /// <inheritdoc />
    public void SetIgnored(IReadOnlyList<Guid> ids, bool isIgnored)
    {
        lock (_ignoredLock)
        {
            // Groups get smaller when a copy is removed, so the saved one can contain more movies
            var groups = LoadIgnored();
            groups.RemoveAll(i => ids.All(i.Contains));
            if (isIgnored && ids.Count > 1)
            {
                groups.Add([.. ids]);
            }

            var temp = _ignoredPath + ".tmp";
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(groups, JsonDefaults.Options));
            File.Move(temp, _ignoredPath, true);
        }
    }

    private async Task RemoveAsync(Movie movie, Movie kept, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Deleting {Path} as duplicate of {KeptPath}", movie.Path, kept.Path);
        KeepUserData(movie, kept, cancellationToken);
        await _libraryManager.RerouteLinkedChildReferencesAsync(movie.Id, kept.Id).ConfigureAwait(false);

        if (FederationMediaSource.TryGetRemoteId(movie, out var peerId, out var remoteId))
        {
            _federationManager.SetHidden(peerId, remoteId, true);

            // Otherwise one of them would take the place of the movie, although its file is deleted as well
            foreach (var version in _libraryManager.GetLocalAlternateVersionIds(movie).Select(i => _libraryManager.GetItemById(i)).OfType<Video>().ToList())
            {
                _libraryManager.DeleteItem(version, new DeleteOptions { DeleteFileLocation = false }, false);
            }
        }

        _libraryManager.DeleteItem(movie, new DeleteOptions { DeleteFileLocation = true }, true);
    }

    private void KeepUserData(Movie movie, Movie kept, CancellationToken cancellationToken)
    {
        foreach (var user in _userManager.GetUsers().ToList())
        {
            var source = _userDataManager.GetUserData(user, movie);
            var target = _userDataManager.GetUserData(user, kept);
            if (source is null || target is null)
            {
                continue;
            }

            var isNewlyPlayed = source.Played && !target.Played;
            var isNewFavorite = source.IsFavorite && !target.IsFavorite;
            var isFurther = !source.Played && !target.Played && source.PlaybackPositionTicks > target.PlaybackPositionTicks;
            if (!isNewlyPlayed && !isNewFavorite && !isFurther)
            {
                continue;
            }

            target.IsFavorite |= source.IsFavorite;
            if (isNewlyPlayed)
            {
                target.Played = true;
                target.PlayCount = Math.Max(target.PlayCount, source.PlayCount);
            }

            if (isFurther)
            {
                target.PlaybackPositionTicks = source.PlaybackPositionTicks;
            }

            if (source.LastPlayedDate is { } date && (target.LastPlayedDate is null || target.LastPlayedDate < date))
            {
                target.LastPlayedDate = date;
            }

            _userDataManager.SaveUserData(user, kept, target, UserDataSaveReason.Import, cancellationToken);
        }
    }

    private List<Video> GetVideos(params BaseItemKind[] kinds)
        => [.. _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = kinds,
            IsVirtualItem = false,
            Recursive = true,
            IncludeOwnedItems = true,
            DtoOptions = new DtoOptions(false) { Fields = [ItemFields.ProviderIds] }
        }).OfType<Video>().Where(i => !string.IsNullOrEmpty(i.Path))];

    private static IReadOnlyList<(IReadOnlyList<Movie> Movies, bool IsMatchedByName)> FindDuplicates(List<Video> videos)
        => DuplicateMovieMatcher.Match(videos
            .OfType<Movie>()
            .Where(i => i.PrimaryVersionId is null && i.OwnerId.IsEmpty() && i.ExtraType is null)
            .DistinctBy(i => i.Id));

    private List<string> GetLibraryLocations()
        => [.. _libraryManager.GetVirtualFolders().SelectMany(i => i.Locations ?? [])];

    private static bool IsShared(Movie movie) => FederationMediaSource.TryGetRemoteId(movie, out _, out _);

    private static bool IsSameOrBelow(string path, string folder)
    {
        var parent = Path.TrimEndingDirectorySeparator(folder);
        return path.StartsWith(parent, _pathComparison)
            && (path.Length == parent.Length || path[parent.Length] == Path.DirectorySeparatorChar || path[parent.Length] == Path.AltDirectorySeparatorChar);
    }

    private static DuplicateRemovalBlocker? GetBlocker(Movie movie, List<Video> videos, List<string> locations, User? user, List<Folder> folders)
    {
        if (user is null ? !movie.CanDelete() : !movie.CanDelete(user, folders))
        {
            return DuplicateRemovalBlocker.NotAllowed;
        }

        // The link files of a shared movie are all in one folder that belongs to it, and are all meant to be deleted
        var isShared = IsShared(movie);
        if (!isShared
            && (videos.Exists(i => i.PrimaryVersionId.Equals(movie.Id) && i.OwnerId.Equals(movie.Id))
                || (movie.IsInMixedFolder && movie.IsStacked)))
        {
            return DuplicateRemovalBlocker.SeveralFiles;
        }

        if (movie.IsInMixedFolder)
        {
            return null;
        }

        // The whole folder is deleted
        var folder = movie.ContainingFolderPath;
        var hasOtherContent = locations.Exists(i => IsSameOrBelow(i, folder))
            || videos.Exists(i => !i.Id.Equals(movie.Id)
                && !i.OwnerId.Equals(movie.Id)
                && !(isShared && i.PrimaryVersionId.Equals(movie.Id))
                && IsSameOrBelow(i.Path, folder)
                && !movie.AdditionalParts.Contains(i.Path, StringComparer.Ordinal));
        return hasOtherContent ? DuplicateRemovalBlocker.SharedFolder : null;
    }

    /// <summary>
    /// Checks whether deleting a movie would delete a kept one too, because a folder can be available under several
    /// paths, for example through mounts or links. A file that is created in one of them then appears in the other.
    /// </summary>
    private DuplicateRemovalBlocker? GetFileBlocker(Movie movie, List<Movie> kept)
    {
        if (IsShared(movie))
        {
            return null;
        }

        var folder = movie.ContainingFolderPath;
        if (!Directory.Exists(folder))
        {
            // A missing drive looks the same as deleted files
            return DuplicateRemovalBlocker.DiskError;
        }

        var name = ".jellyfin-" + Guid.NewGuid().ToString("N");
        var marker = Path.Combine(folder, name);
        try
        {
            File.WriteAllBytes(marker, []);
            try
            {
                return kept.Exists(i => !IsShared(i)
                    && File.Exists(Path.Combine(i.ContainingFolderPath, name))
                    && (!movie.IsInMixedFolder || string.Equals(Path.GetFileName(i.Path), Path.GetFileName(movie.Path), StringComparison.OrdinalIgnoreCase)))
                    ? DuplicateRemovalBlocker.SameFile
                    : null;
            }
            finally
            {
                File.Delete(marker);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Could not write to {Folder}", folder);
            return DuplicateRemovalBlocker.DiskError;
        }
    }

    private DuplicateMovie Describe(Movie movie, List<Video> videos, Dictionary<Guid, string> peers, DuplicateRemovalBlocker? blocker)
    {
        var streams = _mediaSourceManager.GetMediaStreams(movie.Id);
        var isShared = FederationMediaSource.TryGetRemoteId(movie, out var peerId, out _);
        return new DuplicateMovie
        {
            Id = movie.Id,
            Name = movie.Name,
            ProductionYear = movie.ProductionYear,
            Path = movie.Path,
            DeletedFolder = movie.IsInMixedFolder || isShared ? null : movie.ContainingFolderPath,
            ServerName = isShared ? peers.GetValueOrDefault(peerId, string.Empty) : null,

            // For shared movies this is the size of the link file
            Size = isShared ? null : movie.Size,
            RunTimeTicks = movie.RunTimeTicks,
            Bitrate = movie.TotalBitrate,
            Video = streams.FirstOrDefault(i => i.Type == MediaStreamType.Video)?.DisplayTitle,
            Audio = [.. streams.Where(i => i.Type == MediaStreamType.Audio).Select(i => i.DisplayTitle).OfType<string>()],
            DateCreated = movie.DateCreated,
            VersionCount = 1 + videos.Count(i => i.PrimaryVersionId.Equals(movie.Id)),
            Blocker = blocker
        };
    }

    private List<Guid[]> LoadIgnored()
    {
        try
        {
            return File.Exists(_ignoredPath) ? JsonSerializer.Deserialize<List<Guid[]>>(File.ReadAllBytes(_ignoredPath), JsonDefaults.Options) ?? [] : [];
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Could not read {Path}", _ignoredPath);
            return [];
        }
    }
}
