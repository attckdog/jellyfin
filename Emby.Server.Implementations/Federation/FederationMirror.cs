using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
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
    private static readonly char[] _invalidChars = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];
    private static readonly HashSet<string> _reservedNames = new(
        ["CON", "PRN", "AUX", "NUL", .. Enumerable.Range(1, 9).SelectMany(i => new[] { "COM" + i, "LPT" + i })],
        StringComparer.OrdinalIgnoreCase);

    private readonly string _root;
    private readonly string _peerName;
    private readonly Guid _peerId;
    private readonly Func<BaseItemDto, string> _getStreamUrl;
    private readonly HashSet<string> _expected = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, string> _seriesFolders = [];

    public FederationMirror(string root, Guid peerId, string peerName, Func<BaseItemDto, string> getStreamUrl)
    {
        _root = Path.GetFullPath(root);
        _peerId = peerId;
        _peerName = peerName;
        _getStreamUrl = getStreamUrl;
        Directory.CreateDirectory(MoviesPath);
        Directory.CreateDirectory(ShowsPath);
    }

    public string MoviesPath => Path.Combine(_root, "Movies");

    public string ShowsPath => Path.Combine(_root, "Shows");

    public bool Changed { get; private set; }

    public int Count { get; private set; }

    public static string SanitizeName(string? name)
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

        result = result.Trim('.', ' ');
        if (result.Length == 0)
        {
            return "Untitled";
        }

        return _reservedNames.Contains(result.Split('.')[0].Trim()) ? "_" + result : result;
    }

    public async Task<string> AddMovieAsync(BaseItemDto movie, CancellationToken cancellationToken)
    {
        var name = WithYear(movie);
        var folder = Path.Combine(MoviesPath, name);
        if (_expected.Contains(Path.Combine(folder, name + ".strm")))
        {
            name += ShortId(movie.Id);
            folder = Path.Combine(MoviesPath, name);
        }

        await WriteItemAsync(folder, name, "movie", movie, cancellationToken).ConfigureAwait(false);
        return folder;
    }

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

    public async Task<bool> AddEpisodeAsync(BaseItemDto episode, CancellationToken cancellationToken)
    {
        if (episode.IndexNumber is not int number
            || episode.SeriesId is not Guid seriesId
            || !_seriesFolders.TryGetValue(seriesId, out var seriesFolder))
        {
            return false;
        }

        var season = episode.ParentIndexNumber ?? 0;
        var folder = Path.Combine(seriesFolder, string.Format(CultureInfo.InvariantCulture, "Season {0:00}", season));
        var name = string.Format(CultureInfo.InvariantCulture, "{0} S{1:00}E{2:00}", SanitizeName(episode.SeriesName), season, number);
        if (episode.IndexNumberEnd is int end && end > number)
        {
            name += string.Format(CultureInfo.InvariantCulture, "-E{0:00}", end);
        }

        if (_expected.Contains(Path.Combine(folder, name + ".strm")))
        {
            // A second copy of the same episode on the peer
            return false;
        }

        await WriteItemAsync(folder, name, "episodedetails", episode, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Removes items that the peer no longer shares. Only call this after the full catalog was received.
    /// </summary>
    public void Prune()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*.strm", SearchOption.AllDirectories).ToList())
        {
            if (!_expected.Contains(file))
            {
                File.Delete(file);
                File.Delete(Path.ChangeExtension(file, ".nfo"));
                Changed = true;
            }
        }

        foreach (var parent in new[] { MoviesPath, ShowsPath })
        {
            foreach (var folder in Directory.EnumerateDirectories(parent).ToList())
            {
                if (!Directory.EnumerateFiles(folder, "*.strm", SearchOption.AllDirectories).Any())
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

    private async Task WriteItemAsync(string folder, string name, string nfoType, BaseItemDto item, CancellationToken cancellationToken)
    {
        var path = Path.Combine(folder, name + ".strm");
        _expected.Add(path);
        Count++;

        // The .nfo goes first, so that a scan running right now never sees an item without its metadata
        await WriteAsync(Path.ChangeExtension(path, ".nfo"), CreateNfo(nfoType, item), cancellationToken).ConfigureAwait(false);
        await WriteAsync(path, _getStreamUrl(item), cancellationToken).ConfigureAwait(false);
    }

    private async Task WriteAsync(string path, string content, CancellationToken cancellationToken)
    {
        if (!Path.GetFullPath(path).StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Refusing to write outside of the mirror folder.");
        }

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
            Write("mpaa", item.OfficialRating);
            Write("year", item.ProductionYear?.ToString(CultureInfo.InvariantCulture));
            Write(type == "episodedetails" ? "aired" : "premiered", item.PremiereDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            Write("rating", item.CommunityRating?.ToString(CultureInfo.InvariantCulture));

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

            foreach (var genre in item.Genres ?? [])
            {
                Write("genre", genre);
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
