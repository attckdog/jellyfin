using MediaBrowser.Model.MediaInfo;

namespace MediaBrowser.Controller.Federation;

/// <summary>
/// Another connected server that an item is played from, because its usual server is offline or a worse choice.
/// </summary>
public class FederationRoute
{
    /// <summary>
    /// Gets or sets the name of the server.
    /// </summary>
    public string ServerName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the internal stream url.
    /// </summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether the copy has the same length, so that separate subtitles still fit.
    /// </summary>
    public bool IsSameCut { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the usual server can be reached as well.
    /// </summary>
    public bool IsUsualServerOnline { get; set; }

    /// <summary>
    /// Gets or sets what this server found out about the file.
    /// </summary>
    public MediaInfo? MediaInfo { get; set; }
}
