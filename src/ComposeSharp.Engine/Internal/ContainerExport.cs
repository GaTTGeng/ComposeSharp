using ComposeSharp.Api;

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
                ExportFileSystem.ValidateDestination(outputPath);
                await using var output = ExportFileSystem.CreatePrivateTemporary(temporaryPath);
                ownsTemporaryFile = true;
                ExportFileSystem.VerifyPrivateTemporary(output);
                await archive.CopyToAsync(output, cancellationToken);
            }

            // Both streams have completed. Check the target again and publish within the same directory.
            cancellationToken.ThrowIfCancellationRequested();
            ExportFileSystem.ValidateDestination(outputPath);
            cancellationToken.ThrowIfCancellationRequested();
            try { ExportFileSystem.Commit(temporaryPath, outputPath); }
            catch (ComposeExportCommitOutcomeUnknownException)
            {
                // Do not try to undo an ambiguous publish or delete its remaining temporary file.
                ownsTemporaryFile = false;
                throw;
            }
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
