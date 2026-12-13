namespace ComposeSharp.Loader.Models;

/// <summary>The Docker mount kinds supported in a service's volumes list.</summary>
public enum ComposeMountType
{
    /// <summary>A directory or file on the daemon host.</summary>
    Bind,
    /// <summary>A project-scoped named volume or an anonymous volume.</summary>
    Volume,
    /// <summary>A temporary in-memory filesystem.</summary>
    Tmpfs
}

/// <summary>A validated short or long service mount, before project namespacing.</summary>
/// <param name="Type">The filesystem backing this mount.</param>
/// <param name="Source">Absolute host path, logical volume key, or null for anonymous volumes and tmpfs.</param>
/// <param name="Target">Absolute path inside the container.</param>
/// <param name="ReadOnly">Whether writes are prohibited.</param>
/// <param name="BindPropagation">Optional bind propagation mode.</param>
/// <param name="VolumeNoCopy">Skip copying existing image data into a volume.</param>
/// <param name="TmpfsSizeBytes">Optional size limit in bytes for tmpfs.</param>
public sealed record ComposeMount(
    ComposeMountType Type,
    string? Source,
    string Target,
    bool ReadOnly,
    string? BindPropagation = null,
    bool VolumeNoCopy = false,
    long? TmpfsSizeBytes = null);
