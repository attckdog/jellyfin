namespace Emby.Server.Implementations.Federation;

/// <summary>
/// A generated .strm file.
/// </summary>
/// <param name="Path">The path of the file.</param>
/// <param name="IsNew">Whether it did not exist before.</param>
internal readonly record struct MirroredFile(string Path, bool IsNew);
