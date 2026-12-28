namespace ComposeSharp.Api;

/// <summary>The final replacement of a container export output reported an indeterminate result.</summary>
/// <remarks>Inspect the output before retrying; the new archive may already have been published.</remarks>
public sealed class ComposeExportCommitOutcomeUnknownException : IOException
{
    /// <summary>Creates an exception for an indeterminate export commit.</summary>
    public ComposeExportCommitOutcomeUnknownException(string message, Exception innerException)
        : base(message, innerException) { }
}
