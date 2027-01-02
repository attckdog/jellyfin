using System;
using System.Collections.Generic;

namespace MediaBrowser.Controller.Library;

/// <summary>
/// One of several copies of a movie.
/// </summary>
public class DuplicateMovie
{
    /// <summary>
    /// Gets or sets the item id.
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// Gets or sets the title.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// Gets or sets the year.
    /// </summary>
    public int? ProductionYear { get; set; }

    /// <summary>
    /// Gets or sets the path.
    /// </summary>
    public string? Path { get; set; }

    /// <summary>
    /// Gets or sets the folder that is deleted with everything in it, or <c>null</c> if only the files of the movie are deleted.
    /// </summary>
    public string? DeletedFolder { get; set; }

    /// <summary>
    /// Gets or sets the name of the connected server that shares the movie, or <c>null</c> for own files.
    /// </summary>
    public string? ServerName { get; set; }

    /// <summary>
    /// Gets or sets the file size.
    /// </summary>
    public long? Size { get; set; }

    /// <summary>
    /// Gets or sets the length.
    /// </summary>
    public long? RunTimeTicks { get; set; }

    /// <summary>
    /// Gets or sets the bitrate.
    /// </summary>
    public int? Bitrate { get; set; }

    /// <summary>
    /// Gets or sets the description of the video track.
    /// </summary>
    public string? Video { get; set; }

    /// <summary>
    /// Gets or sets the descriptions of the audio tracks.
    /// </summary>
    public IReadOnlyList<string> Audio { get; set; } = [];

    /// <summary>
    /// Gets or sets when the movie was added.
    /// </summary>
    public DateTime DateCreated { get; set; }

    /// <summary>
    /// Gets or sets the number of versions that are already grouped in this copy.
    /// </summary>
    public int VersionCount { get; set; }

    /// <summary>
    /// Gets or sets why the copy cannot be deleted, or <c>null</c> if it can.
    /// </summary>
    public DuplicateRemovalBlocker? Blocker { get; set; }
}
