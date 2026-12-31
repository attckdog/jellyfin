using System.ComponentModel.DataAnnotations;

namespace Jellyfin.Api.Models.FederationDtos;

/// <summary>
/// A request to connect another server.
/// </summary>
public class AddFederationPeerDto
{
    /// <summary>
    /// Gets or sets the display name.
    /// </summary>
    [Required]
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the base url of the server.
    /// </summary>
    [Required]
    public string Url { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the name of a user on that server. Its library access decides what is shared.
    /// </summary>
    [Required]
    public string Username { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the password of that user. It is only used to sign in and is not stored.
    /// </summary>
    public string Password { get; set; } = string.Empty;
}
