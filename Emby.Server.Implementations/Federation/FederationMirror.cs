using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using MediaBrowser.Controller.Federation;
using MediaBrowser.Model.Dto;

namespace Emby.Server.Implementations.Federation;

/// <summary>
/// Writes the catalog of one peer as a folder of .strm and .nfo files that the library scanner understands.
/// All names come from another server and are treated as untrusted.
/// </summary>
internal sealed class FederationMirror
{
    private const int MaxNameLength = 100;

    // Linux allows 255 bytes, and a year, version, language and extension can follow
    private const int MaxNameBytes = 180;
    private const int MaxLabelBytes = 50;
    private const int ParallelDownloads = 4;
    private const int MaxPeople = 50;
    private const int MaxFailedDownloads = 20;
    private static readonly char[] _invalidChars = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];
    private static readonly HashSet<string> _reservedNames = new(
        ["CON", "PRN", "AUX", "NUL", .. Enumerable.Range(1, 9).SelectMany(i => new[] { "COM" + i, "LPT" + i })],
        StringComparer.OrdinalIgnoreCase);

    private readonly string _root;
    private readonly string _peerName;
    private readonly Guid _peerId;
    private readonly Func<BaseItemDto, MediaSourceInfo?, string> _getStreamUrl;
    private readonly HashSet<string> _expected = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, string> _seriesFolders = [];
    private readonly List<(string Path, string Tag, Func<CancellationToken, Task<byte[]?>> Download)> _pendingFiles = [];
    private readonly Dictionary<string, string> _previousFiles;
    private static readonly StringComparer _pathComparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private readonly ConcurrentDictionary<string, string> _files = new(_pathComparer);
    private int _failedDownloads;

    public FederationMirror(string root, Guid peerId, string peerName, Func<BaseItemDto, MediaSourceInfo?, string> getStreamUrl)
    {
        _root = Path.GetFullPath(root);
        _peerId = peerId;
        _peerName = peerName;
        _getStreamUrl = getStreamUrl;
        Directory.CreateDirectory(MoviesPath);
        Directory.CreateDirectory(ShowsPath);
        _previousFiles = LoadFiles();
    }

    private string FilesPath => Path.Combine(_root, "files.json");

    public string MoviesPath => Path.Combine(_root, "Movies");

    public string ShowsPath => Path.Combine(_root, "Shows");

    public bool Changed { get; private set; }

    public int Count { get; private set; }

    public int RemovedCount { get; private set; }

    /// <summary>
    /// Makes a short part of a file name, such as the name of a version.
    /// </summary>
    /// <param name="name">The untrusted name.</param>
    /// <returns>The safe name.</returns>
    public static string SanitizeLabel(string? name) => SanitizeName(name, MaxLabelBytes);

    public static string SanitizeName(string? name) => SanitizeName(name, MaxNameBytes);

    private static string SanitizeName(string? name, int maxBytes)
    {
        var builder = new StringBuilder();
        foreach (var c in name ?? string.Empty)
        {
            builder.Append(char.IsControl(c) || char.IsSurrogate(c) || _invalidChars.Contains(c) ? ' ' : c);
        }

        var result = string.Join(' ', builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (result.Length > MaxNameLength)
        {
            result = result[..MaxNameLength];
        }

        // Surrogates are already gone, so this cannot split a character
        while (Encoding.UTF8.GetByteCount(result) > maxBytes)
        {
            result = result[..^1];
        }

        result = result.Trim('.', ' ');
        if (result.Length == 0)
        {
            return "Untitled";
        }

        return _reservedNames.Contains(result.Split('.')[0].Trim()) ? "_" + result : result;
    }

    public async Task<MirroredFile> AddMovieAsync(BaseItemDto movie, CancellationToken cancellationToken)
    {
        var name = WithYear(movie);
        var folder = Path.Combine(MoviesPath, name);
        if (_expected.Contains(Path.Combine(folder, name + ".strm")))
        {
            name += ShortId(movie.Id);
            folder = Path.Combine(MoviesPath, name);
        }

        return await WriteItemAsync(folder, name, "movie", movie, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets the media source of the item itself, as opposed to its other versions.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <returns>The source.</returns>
    public static MediaSourceInfo? GetMainSource(BaseItemDto item)
        => item.MediaSources?.FirstOrDefault(i => Guid.TryParse(i.Id, out var id) && id.Equals(item.Id))
            ?? item.MediaSources?.FirstOrDefault();

    /// <summary>
    /// Adds the other versions of a movie next to its main file.
    /// </summary>
    /// <param name="movie">The movie.</param>
    /// <param name="mainPath">The path of the main file.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The path of each version.</returns>
    public async Task<IReadOnlyList<(string Path, MediaSourceInfo Source)>> AddVersionsAsync(BaseItemDto movie, string mainPath, CancellationToken cancellationToken)
    {
        var result = new List<(string Path, MediaSourceInfo Source)>();
        var main = GetMainSource(movie);
        foreach (var source in movie.MediaSources ?? [])
        {
            if (ReferenceEquals(source, main) || source.Type == MediaSourceType.Placeholder || !Guid.TryParse(source.Id, out _))
            {
                continue;
            }

            // The scanner groups files that start with the name of their folder
            var path = Path.ChangeExtension(mainPath, null) + " - " + SanitizeLabel(source.Name) + ".strm";
            if (!_expected.Add(path))
            {
                path = Path.ChangeExtension(mainPath, null) + " - " + SanitizeLabel(source.Name) + " [" + source.Id[..8] + "].strm";
                _expected.Add(path);
            }

            await WriteAsync(path, _getStreamUrl(movie, source), cancellationToken).ConfigureAwait(false);
            result.Add((path, source));
        }

        return result;
    }

    /// <summary>
    /// Gets the folder of a season, if it has any episodes.
    /// </summary>
    /// <param name="seriesId">The id of the show on the peer.</param>
    /// <param name="season">The number of the season.</param>
    /// <returns>The folder, or <c>null</c>.</returns>
    public string? GetSeasonFolder(Guid seriesId, int season)
    {
        if (!_seriesFolders.TryGetValue(seriesId, out var seriesFolder))
        {
            return null;
        }

        var folder = GetSeasonFolder(seriesFolder, season);
        return _expected.Any(i => i.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) ? folder : null;
    }

    /// <summary>
    /// Writes the metadata of a season, which also marks where it comes from.
    /// </summary>
    /// <param name="folder">The folder of the season.</param>
    /// <param name="season">The season.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    public Task AddSeasonAsync(string folder, BaseItemDto season, CancellationToken cancellationToken)
        => WriteAsync(Path.Combine(folder, "season.nfo"), CreateNfo("season", season), cancellationToken);

    private static string GetSeasonFolder(string seriesFolder, int season)
        => Path.Combine(seriesFolder, string.Format(CultureInfo.InvariantCulture, "Season {0:00}", season));

    public async Task<string> AddSeriesAsync(BaseItemDto series, CancellationToken cancellationToken)
    {
        var folder = Path.Combine(ShowsPath, WithYear(series));
        if (_seriesFolders.ContainsValue(folder))
        {
            folder += ShortId(series.Id);
        }

        _seriesFolders[series.Id] = folder;
        await WriteAsync(Path.Combine(folder, "tvshow.nfo"), CreateNfo("tvshow", series), cancellationToken).ConfigureAwait(false);
        return folder;
    }

    /// <summary>
    /// Adds an episode of a show that was added before.
    /// </summary>
    /// <param name="episode">The episode.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The file, or <c>null</c> if the episode has no number, its show is missing or it was already added.</returns>
    public async Task<MirroredFile?> AddEpisodeAsync(BaseItemDto episode, CancellationToken cancellationToken)
    {
        if (episode.IndexNumber is not int number
            || episode.SeriesId is not Guid seriesId
            || !_seriesFolders.TryGetValue(seriesId, out var seriesFolder))
        {
            return null;
        }

        var season = episode.ParentIndexNumber ?? 0;
        var folder = GetSeasonFolder(seriesFolder, season);
        var name = string.Format(CultureInfo.InvariantCulture, "{0} S{1:00}E{2:00}", SanitizeName(episode.SeriesName), season, number);
        if (episode.IndexNumberEnd is int end && end > number)
        {
            name += string.Format(CultureInfo.InvariantCulture, "-E{0:00}", end);
        }

        if (_expected.Contains(Path.Combine(folder, name + ".strm")))
        {
            // A second copy of the same episode on the peer
            return null;
        }

        return await WriteItemAsync(folder, name, "episodedetails", episode, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Adds an image or subtitle that has to be downloaded from the peer.
    /// </summary>
    /// <param name="path">The path of the file.</param>
    /// <param name="tag">A value that changes with the file on the peer.</param>
    /// <param name="download">
    /// Downloads the file. Returns <c>null</c> if the peer does not have a usable one,
    /// and throws a <see cref="HttpRequestException"/> if the peer does not answer.
    /// </param>
    public void AddFile(string path, string tag, Func<CancellationToken, Task<byte[]?>> download)
    {
        ThrowIfOutside(path);
        _pendingFiles.Add((path, tag, download));
    }

    /// <summary>
    /// Downloads new and changed files. A file that fails is tried again by the next sync.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task DownloadFilesAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Parallel.ForEachAsync(
                _pendingFiles,
                new ParallelOptions { MaxDegreeOfParallelism = ParallelDownloads, CancellationToken = cancellationToken },
                async (file, token) => await DownloadFileAsync(file.Path, file.Tag, file.Download, token).ConfigureAwait(false)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Keep the record of files that are not handled yet, so that they are still removed or updated later
            foreach (var (key, tag) in _previousFiles)
            {
                _files.TryAdd(key, tag);
            }

            SaveFiles();
            throw;
        }
    }

    /// <summary>
    /// Removes items that the peer no longer shares. Only call this after the full catalog was received.
    /// </summary>
    public void Prune()
    {
        // Only files that were downloaded before, never what someone else added
        foreach (var key in _previousFiles.Keys.Where(i => !_files.ContainsKey(i)))
        {
            var path = Path.GetFullPath(Path.Combine(_root, key));
            if (IsInside(path) && File.Exists(path))
            {
                File.Delete(path);
                Changed = true;
            }
        }

        SaveFiles();

        // If only the case of a title changed, Linux has both the old and the new file
        var expected = new HashSet<string>(_expected, _pathComparer);
        foreach (var file in Directory.EnumerateFiles(_root, "*.strm", SearchOption.AllDirectories).ToList())
        {
            if (!expected.Contains(file))
            {
                File.Delete(file);
                File.Delete(Path.ChangeExtension(file, ".nfo"));
                RemovedCount++;
                Changed = true;
            }
        }

        foreach (var parent in new[] { MoviesPath, ShowsPath })
        {
            // Seasons as well, since an empty one would stay in the library
            foreach (var folder in Directory.EnumerateDirectories(parent, "*", SearchOption.AllDirectories).ToList())
            {
                if (Directory.Exists(folder) && !Directory.EnumerateFiles(folder, "*.strm", SearchOption.AllDirectories).Any())
                {
                    Directory.Delete(folder, true);
                    Changed = true;
                }
            }
        }
    }

    private static string ShortId(Guid id)
        => " [" + id.ToString("N", CultureInfo.InvariantCulture)[..8] + "]";

    private static string WithYear(BaseItemDto item)
    {
        var name = SanitizeName(item.Name);
        return item.ProductionYear is int year
            ? string.Format(CultureInfo.InvariantCulture, "{0} ({1})", name, year)
            : name;
    }

    private static string CleanXml(string value)
        => string.Concat(value.Where(XmlConvert.IsXmlChar));

    private async Task<MirroredFile> WriteItemAsync(string folder, string name, string nfoType, BaseItemDto item, CancellationToken cancellationToken)
    {
        var path = Path.Combine(folder, name + ".strm");
        _expected.Add(path);
        Count++;
        var isNew = !File.Exists(path);

        // The .nfo goes first, so that a scan running right now never sees an item without its metadata
        await WriteAsync(Path.ChangeExtension(path, ".nfo"), CreateNfo(nfoType, item), cancellationToken).ConfigureAwait(false);
        await WriteAsync(path, _getStreamUrl(item, GetMainSource(item)), cancellationToken).ConfigureAwait(false);
        return new MirroredFile(path, isNew);
    }

    private bool IsInside(string path)
        => Path.GetFullPath(path).StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private void ThrowIfOutside(string path)
    {
        if (!IsInside(path))
        {
            throw new InvalidOperationException("Refusing to write outside of the mirror folder.");
        }
    }

    private Dictionary<string, string> LoadFiles()
    {
        try
        {
            return File.Exists(FilesPath)
                ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllBytes(FilesPath)) ?? []
                : [];
        }
        catch (JsonException)
        {
            // Everything is downloaded again
            return [];
        }
    }

    private void SaveFiles()
    {
        var temp = FilesPath + ".tmp";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(_files));
        File.Move(temp, FilesPath, true);
    }

    private async ValueTask DownloadFileAsync(string path, string tag, Func<CancellationToken, Task<byte[]?>> download, CancellationToken cancellationToken)
    {
        var key = Path.GetRelativePath(_root, path);
        var exists = File.Exists(path);
        if (exists && _previousFiles.TryGetValue(key, out var previousTag) && string.Equals(previousTag, tag, StringComparison.Ordinal))
        {
            _files[key] = tag;
            return;
        }

        // Do not wait for a timeout for every single file of a peer that went offline
        byte[]? content = null;
        if (Volatile.Read(ref _failedDownloads) < MaxFailedDownloads)
        {
            try
            {
                content = await download(cancellationToken).ConfigureAwait(false);
                Interlocked.Exchange(ref _failedDownloads, 0);
            }
            catch (HttpRequestException)
            {
                Interlocked.Increment(ref _failedDownloads);
            }
        }

        if (content is null)
        {
            if (exists)
            {
                // The empty tag makes the next sync try again
                _files[key] = string.Empty;
            }

            return;
        }

        _files[key] = tag;
        if (exists && (await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false)).AsSpan().SequenceEqual(content))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, content, cancellationToken).ConfigureAwait(false);
            Changed = true;
        }
        catch (IOException)
        {
            // An image or subtitle is not worth failing the sync. The empty tag makes the next one try again.
            _files[key] = string.Empty;
        }
    }

    private async Task WriteAsync(string path, string content, CancellationToken cancellationToken)
    {
        ThrowIfOutside(path);

        if (File.Exists(path)
            && string.Equals(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false), content, StringComparison.Ordinal))
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content, cancellationToken).ConfigureAwait(false);
        Changed = true;
    }

    private string CreateNfo(string type, BaseItemDto item)
    {
        var builder = new StringBuilder();
        using (var writer = XmlWriter.Create(builder, new XmlWriterSettings { Indent = true, OmitXmlDeclaration = true }))
        {
            void Write(string element, string? value)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    writer.WriteElementString(element, CleanXml(value));
                }
            }

            writer.WriteStartElement(type);
            Write("title", item.Name);
            Write("originaltitle", item.OriginalTitle);
            Write("plot", item.Overview);
            Write("tagline", item.Taglines?.FirstOrDefault());
            Write("mpaa", item.OfficialRating);
            Write("year", item.ProductionYear?.ToString(CultureInfo.InvariantCulture));
            Write(type == "episodedetails" ? "aired" : "premiered", item.PremiereDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            Write("rating", item.CommunityRating?.ToString(CultureInfo.InvariantCulture));
            Write("criticrating", item.CriticRating?.ToString(CultureInfo.InvariantCulture));

            if (item.RunTimeTicks is long ticks && ticks > 0)
            {
                Write("runtime", Math.Max(1, ticks / TimeSpan.TicksPerMinute).ToString(CultureInfo.InvariantCulture));
            }

            if (type == "episodedetails")
            {
                Write("season", (item.ParentIndexNumber ?? 0).ToString(CultureInfo.InvariantCulture));
                Write("episode", item.IndexNumber?.ToString(CultureInfo.InvariantCulture));
                Write("episodenumberend", item.IndexNumberEnd?.ToString(CultureInfo.InvariantCulture));
            }

            if (type == "season")
            {
                Write("seasonnumber", item.IndexNumber?.ToString(CultureInfo.InvariantCulture));
            }

            foreach (var genre in item.Genres ?? [])
            {
                Write("genre", genre);
            }

            foreach (var studio in item.Studios ?? [])
            {
                Write("studio", studio.Name);
            }

            foreach (var person in (item.People ?? []).Where(i => !string.IsNullOrWhiteSpace(i.Name)).Take(MaxPeople))
            {
                // The type makes this work for directors and writers as well
                writer.WriteStartElement("actor");
                Write("name", person.Name);
                Write("role", person.Role);
                Write("type", person.Type.ToString());
                writer.WriteEndElement();
            }

            Write("tag", "Shared by " + _peerName);

            var providerIds = (item.ProviderIds ?? []).Where(i => !string.IsNullOrWhiteSpace(i.Key) && !string.IsNullOrWhiteSpace(i.Value));
            foreach (var (key, value) in providerIds.OrderBy(i => i.Key, StringComparer.Ordinal))
            {
                WriteUniqueId(writer, key, value);
            }

            WriteUniqueId(
                writer,
                FederationMediaSource.ProviderKey,
                string.Format(CultureInfo.InvariantCulture, "{0:N}-{1:N}", _peerId, item.Id));
            writer.WriteEndElement();
        }

        return builder.ToString();
    }

    private static void WriteUniqueId(XmlWriter writer, string type, string value)
    {
        writer.WriteStartElement("uniqueid");
        writer.WriteAttributeString("type", CleanXml(type));
        writer.WriteString(CleanXml(value));
        writer.WriteEndElement();
    }
}
