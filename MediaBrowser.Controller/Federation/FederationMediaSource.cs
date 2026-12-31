using System;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;

namespace MediaBrowser.Controller.Federation;

/// <summary>
/// Helpers for media sources that are streamed from a peer.
/// </summary>
public static class FederationMediaSource
{
    /// <summary>
    /// The provider id key marking items that come from a peer. Peers skip these, so content is never re-shared.
    /// </summary>
    public const string ProviderKey = "FederationPeer";

    /// <summary>
    /// The route of the stream proxy.
    /// </summary>
    public const string StreamRoute = "/Federation/Stream/";

    /// <summary>
    /// Checks whether a media source is streamed from a peer.
    /// </summary>
    /// <param name="source">The media source.</param>
    /// <returns><c>true</c> if it is.</returns>
    public static bool IsFederated(MediaSourceInfo source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return source.Protocol == MediaProtocol.Http
            && source.Path is not null
            && source.Path.Contains(StreamRoute, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Checks whether the file behind a stream url was replaced on the peer.
    /// </summary>
    /// <param name="previousUrl">The previous url.</param>
    /// <param name="currentUrl">The current url.</param>
    /// <returns><c>true</c> if both are peer urls with a different file version.</returns>
    public static bool IsReplaced(string? previousUrl, string? currentUrl)
        => GetVersion(previousUrl) is { } previous
            && GetVersion(currentUrl) is { } current
            && !string.Equals(previous, current, StringComparison.Ordinal);

    /// <summary>
    /// Removes the internal proxy url before a media source is sent to a client.
    /// The client then streams through the regular endpoints of this server, as for a local file.
    /// </summary>
    /// <param name="source">The media source, which must not be shared with server internals.</param>
    public static void HideFromClient(MediaSourceInfo source)
    {
        if (IsFederated(source))
        {
            source.Path = null;
            source.Protocol = MediaProtocol.File;
            source.IsRemote = false;
        }
    }

    private static string? GetVersion(string? url)
    {
        if (url is null || !url.Contains(StreamRoute, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var index = url.LastIndexOf("&v=", StringComparison.Ordinal);
        return index < 0 ? null : url[(index + 3)..];
    }
}
