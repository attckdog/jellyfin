using System.Collections.Generic;

namespace MediaBrowser.Controller.Library;

/// <summary>
/// Movies that seem to be the same.
/// </summary>
public class DuplicateMovieGroup
{
    /// <summary>
    /// Gets or sets a value indicating whether only the title and year are the same, and not an id of a metadata provider.
    /// </summary>
    public bool IsMatchedByName { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the file names or lengths suggest that these are different movies,
    /// for example because one of them was identified wrongly.
    /// </summary>
    public bool IsSuspicious { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the user decided that these are different movies.
    /// </summary>
    public bool IsIgnored { get; set; }

    /// <summary>
    /// Gets or sets the copies. The one that is probably best comes first.
    /// </summary>
    public IReadOnlyList<DuplicateMovie> Movies { get; set; } = [];
}
