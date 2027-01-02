using System;
using System.Collections.Generic;
using System.Linq;

namespace Emby.Server.Implementations.Federation;

/// <summary>
/// A reachable copy of an item.
/// </summary>
internal sealed record RouteCandidate
{
    // Leaves room for peaks in the video and for other traffic
    private const double SpeedReserve = 1.3;

    public Guid PeerId { get; init; }

    public Guid FileId { get; init; }

    public string? Version { get; init; }

    public bool IsPrimary { get; init; }

    public bool IsSameCut { get; init; }

    public int Width { get; init; }

    public long BitsPerSecond { get; init; }

    public int ActiveStreams { get; init; }

    public double? BytesPerSecond { get; init; }

    public TimeSpan Latency { get; init; }

    private bool IsFastEnough => BytesPerSecond is null || BytesPerSecond * 8 >= BitsPerSecond * SpeedReserve;

    private int Quality => Width switch
    {
        >= 3000 => 4,
        >= 1800 => 3,
        >= 1200 => 2,
        _ => 1
    };

    /// <summary>
    /// Chooses the copy to play.
    /// </summary>
    /// <param name="candidates">The reachable copies.</param>
    /// <returns>The best one, or <c>null</c>.</returns>
    public static RouteCandidate? Pick(IEnumerable<RouteCandidate> candidates)
        => candidates
            .OrderByDescending(i => i.IsSameCut)
            .ThenByDescending(i => i.IsFastEnough)
            .ThenByDescending(i => i.IsFastEnough ? i.Quality : -i.Quality)
            .ThenBy(i => i.ActiveStreams)
            .ThenBy(i => i.Latency)
            .ThenByDescending(i => i.IsPrimary)
            .FirstOrDefault();
}
