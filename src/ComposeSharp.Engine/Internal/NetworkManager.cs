// Rider inspection rationale: The current visibility is retained for existing helper and test interactions.
// ReSharper disable MemberCanBePrivate.Global
using ComposeSharp.Api;
using ComposeSharp.Loader.Models;
using Docker.DotNet;
using Docker.DotNet.Models;

namespace ComposeSharp.Engine.Internal;

/// <summary>
/// Creates and removes the networks and named volumes of a Compose project.
/// External volume references are inspected but never provisioned or removed here.
/// </summary>
internal sealed class NetworkManager
{
    public async Task EnsureNetworkAsync(DockerClient client, string name, string projectName, CancellationToken ct)
    {
        try
        {
            await client.Networks.CreateNetworkAsync(BuildNetworkCreateParameters(name, projectName), ct);
        }
        // An existing network is not an error: creation is idempotent by design.
        catch (DockerApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Conflict) { }
    }

    internal static NetworksCreateParameters BuildNetworkCreateParameters(string name, string projectName)
        => new()
        {
            Name = name,
            CheckDuplicate = true,
            Labels = new Dictionary<string, string> { [ComposeConstants.ProjectLabel] = projectName }
        };

    public Task EnsureProjectInfrastructureAsync(DockerClient client, string projectName, ComposeProject project,
        IEnumerable<ServiceDefinition> selectedServices, CancellationToken ct) =>
        EnsureInfrastructureAsync(client.Volumes, projectName, project, selectedServices,
            (name, token) => EnsureNetworkAsync(client, name, projectName, token), ct);

    internal static async Task EnsureInfrastructureAsync(IVolumeOperations volumes, string projectName,
        ComposeProject project, IEnumerable<ServiceDefinition> selectedServices,
        Func<string, CancellationToken, Task> ensureNetwork, CancellationToken ct)
    {
        var services = selectedServices.ToList();
        var managed = ProjectVolumes(project, services).ToList();
        var reserved = ExternalVolumes.ReservedNames(project);
        if (managed.Any(volume => reserved.Contains(GetVolumeName(projectName, volume.Name))))
            throw new InvalidOperationException("A project volume name conflicts with an external volume.");
        await ExternalVolumes.InspectAsync(volumes, projectName, project, services, ct);

        // Even a project that declares no networks gets a "default" so services always have a network.
        var networks = project.Networks.Count > 0 ? project.Networks : (IReadOnlyList<string>)["default"];
        // Networks are ensured first, then named volumes; both creates are idempotent.
        foreach (var network in networks)
            await ensureNetwork(GetNetworkName(projectName, network), ct);

        foreach (var volume in managed)
        {
            var request = BuildVolumeCreateParameters(projectName, volume);
            // Docker may return an existing volume without applying any creation options.
            var actual = await volumes.CreateAsync(request, ct);
            ValidateProjectVolume(request, actual);
        }
    }

    public async Task CleanupNetworksAsync(DockerClient client, string projectName, CancellationToken ct)
    {
        // Label filter keeps cleanup on project-owned networks only.
        var networks = await client.Networks.ListNetworksAsync(new NetworksListParameters
        {
            Filters = LabelHelper.ProjectLabelFilter(projectName)
        }, ct);

        foreach (var network in networks)
        {
            try { await client.Networks.DeleteNetworkAsync(network.ID, ct); }
            catch (DockerApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound) { }
        }
    }

    // Preserve short syntax without a declaration, but provision the implicit named
    // volume with project ownership instead of letting Docker create it without labels.
    internal static IEnumerable<ComposeVolume> ProjectVolumes(
        ComposeProject project, IEnumerable<ServiceDefinition> selectedServices)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var volume in project.VolumeDefinitions.Values)
        {
            // A declared external key must not come back as an implicit managed volume.
            names.Add(volume.Name);
            if (!volume.External) yield return volume;
        }
        foreach (var mount in selectedServices.SelectMany(service => service.Mounts))
        {
            if (mount is { Type: ComposeMountType.Volume, Source: { } name } && names.Add(name))
                yield return new ComposeVolume(name, false, null, null, null);
        }
    }

    internal static VolumesCreateParameters BuildVolumeCreateParameters(string projectName, ComposeVolume volume)
    {
        if (volume.External)
            throw new InvalidOperationException("External volumes cannot be created by the project.");
        var labels = volume.Labels?.ToDictionary() ?? new Dictionary<string, string>();
        labels[ComposeConstants.ProjectLabel] = projectName;
        return new VolumesCreateParameters
        {
            Name = GetVolumeName(projectName, volume.Name),
            Driver = volume.Driver,
            DriverOpts = volume.DriverOpts?.ToDictionary(),
            Labels = labels
        };
    }

    internal static void ValidateProjectVolume(VolumesCreateParameters request, VolumeResponse actual)
    {
        if (actual.Name != request.Name ||
            request.Labels.Any(pair => actual.Labels is null || !actual.Labels.Contains(pair)) ||
            request.Driver is not null && request.Driver != actual.Driver ||
            request.DriverOpts?.Any(pair => actual.Options is null || !actual.Options.Contains(pair)) == true)
            throw new InvalidOperationException("Existing volume ownership or settings do not match the project declaration.");
    }

    public async Task CleanupVolumesAsync(IVolumeOperations operations, string projectName,
        ComposeProject? project, CancellationToken ct)
    {
        // A declaration can change to external after creation. Even a stale
        // project label must not override a current external declaration.
        var reserved = ExternalVolumes.ReservedNames(project);
        var volumes = await operations.ListAsync(new VolumesListParameters
        {
            Filters = LabelHelper.ProjectLabelFilter(projectName)
        }, ct);

        foreach (var volume in volumes.Volumes ?? [])
        {
            if (string.IsNullOrEmpty(volume.Name) || reserved.Contains(volume.Name) ||
                volume.Labels?.TryGetValue(ComposeConstants.ProjectLabel, out var owner) != true || owner != projectName)
                continue;
            try { await operations.RemoveAsync(volume.Name, force: true, ct); }
            catch (DockerApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound) { }
        }
    }

    // Names are project-prefixed (including "default") for project-managed resources only.
    public static string GetNetworkName(string projectName, string network)
        => network.Equals("default", StringComparison.OrdinalIgnoreCase)
            ? $"{projectName}_default"
            : $"{projectName}_{network}";

    public static string GetVolumeName(string projectName, string volume)
        => $"{projectName}_{volume}";

    public static string GetPrimaryNetworkName(string projectName, ComposeProject project, ServiceDefinition service)
    {
        // Preference order: first service network, then first project network, then "default".
        var network = service.Networks.FirstOrDefault()
                      ?? project.Networks.FirstOrDefault()
                      ?? "default";
        return GetNetworkName(projectName, network);
    }
}
// ReSharper restore MemberCanBePrivate.Global
