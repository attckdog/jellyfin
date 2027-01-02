using System;

namespace Emby.Server.Implementations.Federation;

/// <summary>
/// The main file of an item of a peer.
/// </summary>
/// <param name="Id">The id of the file on the peer.</param>
/// <param name="Size">The size in bytes, or 0.</param>
/// <param name="RunTimeTicks">The length, or 0.</param>
internal sealed record SharedFile(Guid Id, long Size, long RunTimeTicks)
{
    private static readonly long _maxDifference = TimeSpan.FromSeconds(10).Ticks;

    /// <summary>
    /// Checks whether the files are the same, so that it is possible to switch between them at any byte.
    /// </summary>
    /// <param name="other">The other file.</param>
    /// <returns><c>true</c> if they are.</returns>
    public bool IsIdentical(SharedFile other) => Size > 0 && Size == other.Size && RunTimeTicks == other.RunTimeTicks;

    /// <summary>
    /// Checks whether the files have the same length.
    /// </summary>
    /// <param name="other">The other file.</param>
    /// <returns><c>true</c> if they do.</returns>
    public bool IsSameCut(SharedFile other) => RunTimeTicks > 0 && other.RunTimeTicks > 0 && Math.Abs(RunTimeTicks - other.RunTimeTicks) <= _maxDifference;
}
