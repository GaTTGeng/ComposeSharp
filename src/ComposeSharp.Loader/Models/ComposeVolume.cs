namespace ComposeSharp.Loader.Models;

/// <summary>
/// Shape of a top-level Compose volume definition.
/// </summary>
/// <param name="Name">Volume key from the top-level <c>volumes</c> mapping.</param>
/// <param name="External">Always false for loaded projects; external volumes are rejected.</param>
/// <param name="Driver">Volume driver name used when creating the project volume.</param>
/// <param name="Labels">Volume labels used when creating the project volume.</param>
/// <param name="DriverOpts">Driver-specific options used when creating the project volume.</param>
public sealed record ComposeVolume(
    string Name,
    bool External,
    string? Driver,
    IReadOnlyDictionary<string, string>? Labels,
    IReadOnlyDictionary<string, string>? DriverOpts);
