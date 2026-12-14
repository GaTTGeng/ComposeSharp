// Rider inspection rationale: This folder layout organizes source files, while the established public namespace is kept stable for callers.
// ReSharper disable CheckNamespace
// Rider inspection rationale: Public DTO accessors are consumed by callers outside this solution and remain part of the contract.
// ReSharper disable UnusedAutoPropertyAccessor.Global
// Rider inspection rationale: This public member is part of a package contract and is intended for downstream callers.
// ReSharper disable UnusedMember.Global
namespace ComposeSharp.Api;

/// <summary>
/// Loaded Compose project summary and, when requested, a normalized YAML snapshot within the project scope.
/// </summary>
public sealed record ComposeProjectConfig
{
    /// <summary>Project name the configuration was loaded under.</summary>
    public required string Name { get; init; }

    /// <summary>Working directory the Compose file was loaded from.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>Compose files that contributed to this configuration.</summary>
    public IReadOnlyList<string> ConfigFiles { get; init; } = [];

    /// <summary>Names of the defined services, after profile filtering.</summary>
    public IReadOnlyList<string> Services { get; init; } = [];

    /// <summary>Names of the declared networks.</summary>
    public IReadOnlyList<string> Networks { get; init; } = [];

    /// <summary>Names of the declared volumes.</summary>
    public IReadOnlyList<string> Volumes { get; init; } = [];

    /// <summary>Names of the declared secrets.</summary>
    public IReadOnlyList<string> Secrets { get; init; } = [];

    /// <summary>Names of the declared configs.</summary>
    public IReadOnlyList<string> Configs { get; init; } = [];

    /// <summary>Value-free diagnostics for unknown, unsupported, or partially supported Compose fields.</summary>
    /// <remarks>Diagnostics identify source provenance and field paths without exposing configuration values.</remarks>
    public IReadOnlyList<ComposeDiagnostic> Diagnostics { get; init; } = [];

    /// <summary>Environment values resolved for the project, if requested.</summary>
    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();

    /// <summary>Normalized YAML, or null unless <see cref="ComposeGenerateOptions.IncludeRenderedYaml"/> is enabled.</summary>
    /// <remarks>
    /// This is a snapshot of the loader's supported model, not a full Compose Specification
    /// serialization. The loader does not retain every source field or top-level resource option;
    /// some retained deploy fields use its own limited spelling and shape, and scalar
    /// <c>develop</c> content is omitted because its watch rules are not modeled. Resolved service
    /// environment values and volume options are included and may contain secrets; handle this text accordingly.
    /// </remarks>
    public string? RenderedYaml { get; init; }
}

/// <summary>Identifies a Compose field whose value is not fully applied to project resources.</summary>
public sealed record ComposeDiagnostic
{
    /// <summary>The Compose file that contributed the field.</summary>
    public required string SourceFile { get; init; }

    /// <summary>The dotted YAML property path.</summary>
    public required string PropertyPath { get; init; }

    /// <summary>The service associated with a service-level field, or null for a project-level field.</summary>
    public string? ServiceName { get; init; }

    /// <summary>Stable identifier for the diagnostic category.</summary>
    public required string Code { get; init; }

    /// <summary>Value-free explanation of the unsupported or partial behavior.</summary>
    public required string Message { get; init; }
}
// ReSharper restore UnusedMember.Global
// ReSharper restore UnusedAutoPropertyAccessor.Global
// ReSharper restore CheckNamespace
