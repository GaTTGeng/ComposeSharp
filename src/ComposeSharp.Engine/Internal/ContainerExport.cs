namespace ComposeSharp.Engine.Internal;

internal static class ContainerExport
{
    /// <summary>Owns the export stream and publishes the destination only after a complete copy.</summary>
    public static async Task WriteAsync(Stream archive, string outputPath, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(outputPath)!;
        var temporaryPath = Path.Combine(directory, $".compose-export-{Guid.NewGuid():N}.tmp");
        var ownsTemporaryFile = false;
        try
        {
            await using (archive)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await using var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
                ownsTemporaryFile = true;
                await archive.CopyToAsync(output, cancellationToken);
            }

            // Both streams have finished; publish within the destination's directory.
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, outputPath, overwrite: true);
            ownsTemporaryFile = false;
        }
        finally
        {
            if (ownsTemporaryFile)
            {
                // Cleanup must not obscure the transfer, cancellation, or replacement error.
                try { File.Delete(temporaryPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
