// Rider inspection rationale: This folder layout organizes source files, while the established public namespace is kept stable for callers.
// ReSharper disable CheckNamespace
// Rider inspection rationale: The public contract type is instantiated by downstream callers, outside this solution.
// ReSharper disable ClassNeverInstantiated.Global
// Rider inspection rationale: Public DTO accessors are consumed by callers outside this solution and remain part of the contract.
// ReSharper disable UnusedAutoPropertyAccessor.Global
// Rider inspection rationale: This public member is part of a package contract and is intended for downstream callers.
// ReSharper disable UnusedMember.Global
namespace ComposeSharp.Api;

/// <summary>Options for restarting the project's containers.</summary>
public sealed record ComposeRestartOptions
{
    /// <summary>Initial services to restart; null selects all active services. An empty list selects none.</summary>
    public IReadOnlyList<string>? Services { get; init; }

    /// <summary>Grace period in seconds before containers are force-killed on shutdown.</summary>
    public int? TimeoutSeconds { get; init; }

    /// <summary>Do not propagate explicit restarts to running dependents with <c>restart: true</c>.</summary>
    public bool NoDeps { get; init; }
}
// ReSharper restore UnusedMember.Global
// ReSharper restore UnusedAutoPropertyAccessor.Global
// ReSharper restore ClassNeverInstantiated.Global
// ReSharper restore CheckNamespace
