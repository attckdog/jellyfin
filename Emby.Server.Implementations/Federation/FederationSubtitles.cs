using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using MediaBrowser.Model.Entities;

namespace Emby.Server.Implementations.Federation;

/// <summary>
/// Names and checks the separate subtitle files of a peer.
/// </summary>
internal static class FederationSubtitles
{
    /// <summary>
    /// Gets the file extension, which is also the format to request.
    /// </summary>
    /// <param name="stream">The stream.</param>
    /// <returns>The format, or <c>null</c> if the stream is not a separate text subtitle.</returns>
    public static string? GetFormat(MediaStream stream)
    {
        if (stream.Type != MediaStreamType.Subtitle || !stream.IsExternal)
        {
            return null;
        }

        return stream.Codec?.ToLowerInvariant() switch
        {
            "subrip" or "srt" => "srt",
            "webvtt" or "vtt" => "vtt",
            "ass" => "ass",
            "ssa" => "ssa",
            _ => null
        };
    }

    /// <summary>
    /// Names subtitle files so that the library scanner recognizes language and flags.
    /// </summary>
    /// <param name="videoName">The name of the video file without extension.</param>
    /// <param name="streams">All streams of the video.</param>
    /// <returns>The supported streams with their format and file name.</returns>
    public static IEnumerable<(MediaStream Stream, string Format, string FileName)> GetFiles(string videoName, IEnumerable<MediaStream>? streams)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var stream in streams ?? [])
        {
            if (GetFormat(stream) is not { } format)
            {
                continue;
            }

            // Dots separate the parts, so they cannot be part of a title
            var title = string.IsNullOrWhiteSpace(stream.Title) ? null : FederationMirror.SanitizeLabel(stream.Title.Replace('.', ' '));
            var language = string.IsNullOrWhiteSpace(stream.Language) ? null : FederationMirror.SanitizeLabel(stream.Language.Replace('.', ' '));
            var suffix = (language is null ? string.Empty : "." + language)
                + (stream.IsDefault ? ".default" : string.Empty)
                + (stream.IsForced ? ".forced" : string.Empty)
                + (stream.IsHearingImpaired ? ".sdh" : string.Empty)
                + "." + format;
            var name = videoName + (title is null ? string.Empty : "." + title) + suffix;
            for (var i = 2; !used.Add(name); i++)
            {
                name = string.Format(CultureInfo.InvariantCulture, "{0}.{1} {2}{3}", videoName, title ?? "Track", i, suffix);
            }

            yield return (stream, format, name);
        }
    }

    /// <summary>
    /// Checks that a file really is a subtitle. The encoder detects formats by content, and for example a playlist
    /// named like a subtitle could make it open other files.
    /// </summary>
    /// <param name="content">The file.</param>
    /// <param name="format">The expected format.</param>
    /// <returns><c>true</c> if the content starts like the format.</returns>
    public static bool IsValid(byte[] content, string format)
    {
        using var reader = new StreamReader(new MemoryStream(content), Encoding.UTF8, true);
        string? line;
        do
        {
            line = reader.ReadLine()?.Trim();
        }
        while (line is not null && line.Length == 0);

        if (line is null)
        {
            return false;
        }

        return format switch
        {
            "srt" => line.All(char.IsAsciiDigit) || (char.IsAsciiDigit(line[0]) && line.Contains("-->", StringComparison.Ordinal)),
            "vtt" => line.StartsWith("WEBVTT", StringComparison.Ordinal),
            _ => line.StartsWith("[Script Info]", StringComparison.OrdinalIgnoreCase)
        };
    }
}
