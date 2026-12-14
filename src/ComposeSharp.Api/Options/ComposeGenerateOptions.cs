// Rider inspection rationale: This folder layout organizes source files, while the established public namespace is kept stable for callers.
// ReSharper disable CheckNamespace
namespace ComposeSharp.Api;

/// <summary>Options for summarizing or rendering one Compose project.</summary>
public sealed record ComposeGenerateOptions
{
    /// <summary>Include a normalized YAML snapshot in the result. Defaults to false (summary only).</summary>
    /// <remarks>
    /// The snapshot can contain resolved environment values and volume options. Do not log
    /// or share the rendered result without reviewing its contents.
    /// </remarks>
    public bool IncludeRenderedYaml { get; init; }

    /// <summary>Project name for the result; defaults to the context's project name.</summary>
    public string? ProjectName { get; init; }

    /// <summary>Service names to include in the result; null includes services active under the context's profiles.</summary>
    /// <remarks>
    /// Explicit services may include services gated by inactive profiles. An empty list selects none;
    /// unknown names are rejected. Selection does not automatically include dependencies.
    /// </remarks>
    public IReadOnlyList<string>? Services { get; init; }

    /// <summary>Legacy container names or IDs. Ignored for summaries; nonempty lists are rejected when rendering YAML.</summary>
    public IReadOnlyList<string>? Containers { get; init; }
}
// ReSharper restore CheckNamespace
