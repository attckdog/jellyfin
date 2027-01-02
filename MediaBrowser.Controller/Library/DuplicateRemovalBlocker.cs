namespace MediaBrowser.Controller.Library;

/// <summary>
/// Reasons for not deleting a copy of a movie.
/// </summary>
public enum DuplicateRemovalBlocker
{
    /// <summary>
    /// The user is not allowed to delete it, or it is in use.
    /// </summary>
    NotAllowed = 0,

    /// <summary>
    /// It consists of several versions or parts.
    /// </summary>
    SeveralFiles = 1,

    /// <summary>
    /// Its folder also contains other videos or a library.
    /// </summary>
    SharedFolder = 2,

    /// <summary>
    /// It is the same file as the copy to keep, reached by another path.
    /// </summary>
    SameFile = 3,

    /// <summary>
    /// The copy to keep is missing on the disk.
    /// </summary>
    KeptFileMissing = 4,

    /// <summary>
    /// The server could not write to the folder or delete the files.
    /// </summary>
    DiskError = 5
}
