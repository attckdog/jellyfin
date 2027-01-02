using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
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
    /// The end of stream urls that are used instead of the usual one of an item.
    /// </summary>
    public const string BackupMarker = "&backup=1";

    /// <summary>
    /// The name of the provider that takes media segments from peers.
    /// </summary>
    public const string SegmentProviderName = "Connected servers";

    /// <summary>
    /// Gets where an item comes from.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <param name="peerId">The id of the peer.</param>
    /// <param name="remoteId">The id of the item on the peer.</param>
    /// <returns><c>true</c> if the item comes from a peer.</returns>
    public static bool TryGetRemoteId(IHasProviderIds item, out Guid peerId, out Guid remoteId)
    {
        ArgumentNullException.ThrowIfNull(item);
        peerId = default;
        remoteId = default;
        return item.TryGetProviderId(ProviderKey, out var value)
            && value.Split('-') is [var peer, var remote]
            && Guid.TryParseExact(peer, "N", out peerId)
            && Guid.TryParseExact(remote, "N", out remoteId);
    }

    /// <summary>
    /// Checks whether an item is streamed from a peer. This includes other versions of a movie, which have no marker.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <returns><c>true</c> if it is.</returns>
    public static bool IsFederated(BaseItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return item.HasProviderId(ProviderKey)
            || (item is Video { IsShortcut: true } video && video.ShortcutPath?.Contains(StreamRoute, StringComparison.OrdinalIgnoreCase) == true);
    }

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
    /// Gets which file a stream url is for.
    /// </summary>
    /// <param name="url">The url.</param>
    /// <param name="peerId">The id of the peer.</param>
    /// <param name="fileId">The id of the file on the peer.</param>
    /// <returns><c>true</c> if it is a stream url.</returns>
    public static bool TryParseUrl(string? url, out Guid peerId, out Guid fileId)
    {
        peerId = default;
        fileId = default;
        var start = url?.IndexOf(StreamRoute, StringComparison.OrdinalIgnoreCase) ?? -1;
        return start >= 0
            && url![(start + StreamRoute.Length)..].Split('?')[0].Split('/') is [var peer, var file]
            && Guid.TryParse(peer, out peerId)
            && Guid.TryParse(file, out fileId);
    }

    /// <summary>
    /// Gets the id for cached parts of a file, such as extracted subtitles. An item can be played from different
    /// servers, and the parts of one file do not belong to the other.
    /// </summary>
    /// <param name="source">The media source.</param>
    /// <returns>The id.</returns>
    public static string GetCacheId(MediaSourceInfo source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Path?.EndsWith(BackupMarker, StringComparison.Ordinal) != true || !TryParseUrl(source.Path, out var peerId, out var fileId))
        {
            return source.Id;
        }

        // Ids of different servers can be equal, and a server chooses them freely
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{peerId:N}/{fileId:N}/{GetVersion(source.Path)}")));
        return new Guid(hash.AsSpan(0, 16)).ToString("N", CultureInfo.InvariantCulture);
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

    /// <summary>
    /// Makes a media source play the copy of another server.
    /// </summary>
    /// <param name="source">The media source.</param>
    /// <param name="route">The other server.</param>
    /// <param name="info">What is known about the copy.</param>
    public static void UseRoute(MediaSourceInfo source, FederationRoute route, MediaInfo info)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(info);

        var previous = source.MediaStreams ?? [];
        var external = route.IsSameCut ? previous.Where(i => i.IsExternal) : [];

        // A client may have chosen a track before it asks where to play from. Keep the number of the same kind of
        // track, and use new numbers for the others, so that a number never stands for something else.
        var available = previous.Where(i => !i.IsExternal).ToList();
        var next = previous.Select(i => i.Index).DefaultIfEmpty(-1).Max() + 1;
        var streams = new List<MediaStream>();
        foreach (var original in info.MediaStreams)
        {
            // The information is used again by later requests
            var stream = JsonSerializer.Deserialize<MediaStream>(JsonSerializer.SerializeToUtf8Bytes(original))!;
            var match = available.Find(i => i.Type == stream.Type
                && (i.Type == MediaStreamType.Video || string.Equals(i.Language, stream.Language, StringComparison.OrdinalIgnoreCase))
                && i.IsForced == stream.IsForced);
            if (match is not null)
            {
                available.Remove(match);
            }

            stream.Index = match?.Index ?? next++;
            streams.Add(stream);
        }

        source.Path = route.Url;
        source.MediaStreams = [.. external, .. streams];
        source.MediaAttachments = info.MediaAttachments;
        source.Container = info.Container;
        source.Bitrate = info.Bitrate;
        source.Size = info.Size;
        source.RunTimeTicks = info.RunTimeTicks;
        source.Timestamp = info.Timestamp;
        source.Video3DFormat = info.Video3DFormat;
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
