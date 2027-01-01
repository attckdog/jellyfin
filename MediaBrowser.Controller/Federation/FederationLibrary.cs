using System;

namespace MediaBrowser.Controller.Federation;

/// <summary>
/// A library that a connected server shares.
/// </summary>
public class FederationLibrary
{
    /// <summary>
    /// Gets or sets the id on the connected server.
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// Gets or sets the name.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether the library is left out of the sync.
    /// </summary>
    public bool IsExcluded { get; set; }
}
