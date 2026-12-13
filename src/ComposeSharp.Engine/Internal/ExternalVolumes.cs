using System.Net;
using ComposeSharp.Api;
using ComposeSharp.Loader.Models;
using Docker.DotNet;
using Docker.DotNet.Models;

namespace ComposeSharp.Engine.Internal;

/// <summary>Resolves pre-existing volume references without acquiring ownership.</summary>
internal static class ExternalVolumes
{
    internal static string? Resolve(ComposeProject project, string key) =>
        project.VolumeDefinitions.TryGetValue(key, out var volume) && volume.External
            ? volume.ExternalName ?? volume.Name
            : null;

    // Reserve every declaration, even for inactive profiles. Be conservative on
    // daemons that cannot distinguish names differing only in case.
    internal static HashSet<string> ReservedNames(ComposeProject? project) =>
        (project?.VolumeDefinitions.Values ?? [])
            .Where(volume => volume.External)
            .Select(volume => volume.ExternalName ?? volume.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    internal static async Task InspectAsync(IVolumeOperations volumes, string projectName, ComposeProject project,
        IEnumerable<ServiceDefinition> services, CancellationToken ct)
    {
        var inspected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mount in services.SelectMany(service => service.Mounts))
        {
            if (mount is not { Type: ComposeMountType.Volume, Source: { } key } ||
                Resolve(project, key) is not { } name || !inspected.Add(name))
                continue;

            ct.ThrowIfCancellationRequested();
            VolumeResponse actual;
            try
            {
                actual = await volumes.InspectAsync(name, ct);
            }
            catch (DockerApiException ex)
            {
                // Daemon errors can echo names derived from the environment.
                ct.ThrowIfCancellationRequested();
                throw new InvalidOperationException(ex.StatusCode == HttpStatusCode.NotFound
                    ? "A required external volume does not exist."
                    : $"External volume inspection failed (HTTP {(int)ex.StatusCode}).");
            }
            ct.ThrowIfCancellationRequested();
            if (actual?.Name != name)
                throw new InvalidOperationException("Docker did not return the exact external volume requested.");
            if (actual.Labels?.TryGetValue(ComposeConstants.ProjectLabel, out var owner) == true && owner == projectName)
                throw new InvalidOperationException("An external volume cannot carry this project's ownership label.");
        }
    }
}
