using System;

namespace Emby.Server.Implementations.Federation;

/// <summary>
/// A persisted peer.
/// </summary>
internal sealed class FederationPeer
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Url { get; set; } = string.Empty;

    public string ServerId { get; set; } = string.Empty;

    public Guid UserId { get; set; }

    public string AccessToken { get; set; } = string.Empty;

    public DateTime? LastSyncUtc { get; set; }

    public string? LastError { get; set; }

    public int ItemCount { get; set; }
}
