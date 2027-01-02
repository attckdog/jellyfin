using System;

namespace Emby.Server.Implementations.Federation;

/// <summary>
/// A file of a peer that is not in the library, because another peer already provides the same movie or episode.
/// </summary>
/// <param name="PrimaryPeerId">The peer that provides the item.</param>
/// <param name="Primary">The file of that peer.</param>
/// <param name="File">The file of this peer.</param>
internal sealed record BackupCopy(Guid PrimaryPeerId, SharedFile Primary, SharedFile File);
