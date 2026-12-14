// Rider inspection rationale: This folder layout organizes source files, while the established public namespace is kept stable for callers.
// ReSharper disable CheckNamespace
namespace ComposeSharp.Api;

/// <summary>
/// One reported build-context change for a selected service. It does not trigger a rebuild
/// or file synchronization by itself.
/// </summary>
public sealed record WatchEvent
{
    /// <summary>Service whose build context changed.</summary>
    public required string ServiceName { get; init; }

    /// <summary>Recommended response to the change; currently <c>rebuild</c>.</summary>
    public required string Action { get; init; }

    /// <summary>
    /// Absolute build-context directory by default, or the changed entry's absolute path when
    /// <see cref="ComposeWatchOptions.Continuous"/> is enabled.
    /// </summary>
    public required string Path { get; init; }
}
// ReSharper restore CheckNamespace
