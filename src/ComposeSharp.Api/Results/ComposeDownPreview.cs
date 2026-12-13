namespace ComposeSharp.Api;

/// <summary>Advisory classification of supplied snapshots, not a removal plan or an execution result.</summary>
/// <remarks>Only the supplied containers and volumes are covered. Networks and anonymous volume
/// ownership are not resolved. A missing entry is not evidence that a resource is absent.</remarks>
public sealed record ComposeDownPreview
{
    /// <summary>True when selection fell back to labels without a loaded project definition.</summary>
    public bool LabelOnly { get; init; }

    /// <summary>Container IDs and dispositions in snapshot order, not shutdown order.</summary>
    public IReadOnlyList<ComposeDownResourcePreview> Containers { get; init; } = [];

    /// <summary>Volume names and dispositions in snapshot order.</summary>
    public IReadOnlyList<ComposeDownResourcePreview> Volumes { get; init; } = [];
}

/// <summary>One supplied resource's identity and advisory disposition.</summary>
/// <param name="Identifier">Supplied container ID or volume name. Treat identifiers as potentially sensitive.</param>
/// <param name="Disposition">How the snapshot relates to the requested selection and retention rules.</param>
public sealed record ComposeDownResourcePreview(string? Identifier, ComposeDownDisposition Disposition)
{
    /// <summary>Returns only the disposition, not the resource identifier.</summary>
    public override string ToString() => Disposition.ToString();
}

/// <summary>Snapshot classification. No value confirms a removal or guarantees retention.</summary>
public enum ComposeDownDisposition
{
    /// <summary>No loaded project, or a labeled volume not recognized as a current managed name.</summary>
    Unknown,
    /// <summary>Matches the loaded project's ownership label, selection and modeled scope.</summary>
    Candidate,
    /// <summary>No usable container ID or volume name was supplied.</summary>
    SkippedMissingIdentifier,
    /// <summary>The exact project ownership label is absent or does not match.</summary>
    SkippedOutsideProject,
    /// <summary>The container lacks a selected service label.</summary>
    RetainedUnselectedService,
    /// <summary>A partial or explicit selection leaves project volumes alone.</summary>
    RetainedPartialProject,
    /// <summary>The loaded project reserves this name for an external volume.</summary>
    RetainedExternalVolume,
    /// <summary>Volume removal was not requested.</summary>
    RetainedByVolumePolicy
}
