namespace MediaBrowser.Controller.Library;

/// <summary>
/// The result of deleting copies of a movie.
/// </summary>
public class DuplicateRemovalResult
{
    /// <summary>
    /// Gets or sets the number of deleted copies.
    /// </summary>
    public int RemovedCount { get; set; }

    /// <summary>
    /// Gets or sets why not everything was deleted, or <c>null</c> if it was.
    /// </summary>
    public DuplicateRemovalBlocker? Blocker { get; set; }

    /// <summary>
    /// Gets or sets the path of the copy with the problem.
    /// </summary>
    public string? Path { get; set; }
}
