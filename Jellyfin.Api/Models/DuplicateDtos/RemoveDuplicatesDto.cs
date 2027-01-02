using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Jellyfin.Api.Models.DuplicateDtos;

/// <summary>
/// A request to delete copies of a movie.
/// </summary>
public class RemoveDuplicatesDto
{
    /// <summary>
    /// Gets or sets the ids of the copies to keep, the best one first.
    /// </summary>
    [Required]
    [MinLength(1)]
    public IReadOnlyList<Guid> KeepIds { get; set; } = [];

    /// <summary>
    /// Gets or sets the ids of the copies to delete.
    /// </summary>
    [Required]
    [MinLength(1)]
    public IReadOnlyList<Guid> RemoveIds { get; set; } = [];
}
