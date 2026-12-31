namespace m4dModels;

/// <summary>
/// Thrown when a search is run from a filter string in a version this build doesn't know (see
/// <see cref="SongFilter.IsNewerVersion"/>). Its conditions can't be read, so running it would
/// return songs nobody asked for.
/// </summary>
public class NewerFilterVersionException(int version)
    : Exception($"This search needs a newer version of music4dance (filter version {version}).")
{
}
