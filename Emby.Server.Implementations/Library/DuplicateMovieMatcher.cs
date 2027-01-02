using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Jellyfin.Extensions;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Model.Entities;

namespace Emby.Server.Implementations.Library;

/// <summary>
/// Finds out which movies are the same.
/// </summary>
internal static partial class DuplicateMovieMatcher
{
    private static readonly string[] _providers = [nameof(MetadataProvider.Tmdb), nameof(MetadataProvider.Imdb)];

    /// <summary>
    /// Groups movies by the ids of metadata providers, then by title and year unless the ids say that they are different.
    /// </summary>
    /// <param name="movies">The movies.</param>
    /// <returns>The groups with more than one movie, and whether the title was needed to find them.</returns>
    public static IReadOnlyList<(IReadOnlyList<Movie> Movies, bool IsMatchedByName)> Match(IEnumerable<Movie> movies)
    {
        var clusters = movies.Select(i => new Cluster(i)).ToList();
        foreach (var provider in _providers)
        {
            clusters = Merge(clusters, i => i.Ids[provider], static (_, _) => true, false);
        }

        clusters = Merge(clusters, i => i.Movies.Select(GetNameKey).OfType<string>(), IsCompatible, true);
        return [.. clusters.Where(i => i.Movies.Count > 1).Select(i => ((IReadOnlyList<Movie>)i.Movies, i.IsMatchedByName))];
    }

    /// <summary>
    /// Checks whether movies with the same id are probably different ones. A wrongly identified file has the metadata
    /// of another movie, so only what comes from the file itself can show that.
    /// </summary>
    /// <param name="movies">The movies.</param>
    /// <returns><c>true</c> if the years in the file names or the lengths do not fit together.</returns>
    public static bool IsSuspicious(IReadOnlyList<Movie> movies)
    {
        // Sources often disagree by one year about the release
        var years = movies.Select(i => GetFileYear(i.Path)).OfType<int>().ToList();
        if (years.Count > 1 && years.Max() - years.Min() > 1)
        {
            return true;
        }

        // Up to 4 % are normal, because of the faster playback on PAL discs
        var lengths = movies.Select(i => i.RunTimeTicks ?? 0).Where(i => i > 0).ToList();
        return lengths.Count > 1 && lengths.Min() < lengths.Max() * 0.95;
    }

    private static int? GetFileYear(string? path)
    {
        // The last one, because titles can contain a year too
        var match = YearRegex().Matches(Path.GetFileName(path) ?? string.Empty).LastOrDefault();
        return match is null ? null : int.Parse(match.Groups[1].ValueSpan, CultureInfo.InvariantCulture);
    }

    [GeneratedRegex(@"[(\[]((?:19|20)[0-9]{2})(?![0-9])")]
    private static partial Regex YearRegex();

    private static List<Cluster> Merge(List<Cluster> clusters, Func<Cluster, IEnumerable<string>> getKeys, Func<Cluster, Cluster, bool> canMerge, bool isByName)
    {
        var result = new List<Cluster>();
        var byKey = new Dictionary<string, List<Cluster>>(StringComparer.OrdinalIgnoreCase);
        foreach (var cluster in clusters)
        {
            // A cluster can have several keys and so connect clusters that were separate until now
            var current = cluster;
            foreach (var key in getKeys(cluster).ToList())
            {
                var others = byKey.TryGetValue(key, out var found) ? found : byKey[key] = [];
                foreach (var other in others.Select(i => i.Root).Distinct().ToList())
                {
                    if (other != current.Root && canMerge(other, current.Root))
                    {
                        other.Add(current.Root, isByName);
                        current = other;
                    }
                }

                others.Add(current.Root);
            }

            result.Add(cluster);
        }

        return [.. result.Select(i => i.Root).Distinct()];
    }

    private static bool IsCompatible(Cluster first, Cluster second)
        => _providers.All(i => first.Ids[i].Count == 0 || second.Ids[i].Count == 0 || first.Ids[i].Overlaps(second.Ids[i]));

    private static string? GetNameKey(Movie movie)
    {
        if (movie.ProductionYear is not { } year || string.IsNullOrEmpty(movie.Name))
        {
            return null;
        }

        var name = string.Concat(movie.Name.RemoveDiacritics().Where(char.IsLetterOrDigit));
        return name.Length == 0 ? null : string.Create(CultureInfo.InvariantCulture, $"{name}|{year}");
    }

    private sealed class Cluster
    {
        private Cluster? _parent;

        public Cluster(Movie movie)
        {
            Movies = [movie];
            Ids = _providers.ToDictionary(
                i => i,
                i => movie.TryGetProviderId(i, out var id) ? new HashSet<string>([id.Trim()], StringComparer.OrdinalIgnoreCase) : []);
        }

        public List<Movie> Movies { get; }

        public Dictionary<string, HashSet<string>> Ids { get; }

        public bool IsMatchedByName { get; private set; }

        public Cluster Root => _parent?.Root ?? this;

        public void Add(Cluster other, bool isByName)
        {
            other._parent = this;
            Movies.AddRange(other.Movies);
            IsMatchedByName |= isByName || other.IsMatchedByName;
            foreach (var (provider, ids) in other.Ids)
            {
                Ids[provider].UnionWith(ids);
            }
        }
    }
}
