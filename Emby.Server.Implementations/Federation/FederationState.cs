using System.Collections.Generic;

namespace Emby.Server.Implementations.Federation;

/// <summary>
/// The persisted federation state. Contains access tokens, so it must never be returned by the API.
/// </summary>
internal sealed class FederationState
{
    public string SigningKey { get; set; } = string.Empty;

    public List<FederationPeer> Peers { get; set; } = [];
}
