using ComposeSharp.Api;
using ComposeSharp.Engine.Internal;

namespace ComposeSharp.Engine;

public sealed partial class ComposeService
{
    /// <summary>Classifies supplied container and volume snapshots without contacting Docker.</summary>
    /// <remarks>
    /// Uses the local project, profiles and <see cref="ComposeDownOptions.Services"/> selection
    /// of <see cref="DownAsync"/>. An explicit empty selection returns an empty preview.
    /// Only exact ownership labels count. With no loaded definition, otherwise eligible entries
    /// are unknown; label-only teardown can still act on them. The preview cannot discover
    /// omitted resources, verify current state or infer ownership of anonymous volumes.
    /// It neither starts a teardown nor changes its behavior. Networks and images are not covered.
    /// </remarks>
    /// <exception cref="InvalidOperationException">A nonempty identity occurs twice within one resource kind.</exception>
    public ComposeDownPreview PreviewDown(
        ComposeProjectContext context,
        IReadOnlyList<ContainerSummary> containers,
        IReadOnlyList<VolumesSummary> volumes,
        ComposeDownOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(containers);
        ArgumentNullException.ThrowIfNull(volumes);
        if (options?.Services is { Count: 0 }) return new ComposeDownPreview();

        var selection = SelectExistingServices(context, options?.Services);
        var project = selection.Project;
        if (project is not null)
            _ = DependencyOrderPlanner.PlanShutdown(project, selection.ServiceNames!);

        var journal = new TeardownJournal(context.ProjectName, project, selection.ServiceNames,
            selection.IncludesAllDefinedServices, options?.RemoveVolumes == true);
        foreach (var container in containers)
        {
            ArgumentNullException.ThrowIfNull(container);
            journal.ObserveContainer(container.ID, OwnershipLabels(container.Labels));
        }
        foreach (var volume in volumes)
        {
            ArgumentNullException.ThrowIfNull(volume);
            journal.ObserveVolume(volume.Name, OwnershipLabels(volume.Labels));
        }

        // A matching project label alone cannot distinguish an old volume from a
        // managed name in the current definition. Never infer ownership from a prefix.
        var managed = project is null ? null : NetworkManager.ProjectVolumes(project, project.Services)
            .Select(volume => NetworkManager.GetVolumeName(context.ProjectName, volume.Name))
            .ToHashSet(StringComparer.Ordinal);

        ComposeDownResourcePreview Describe(RemovalOutcome item) => new(item.Identifier, item.Reason switch
        {
            RemovalReason.MissingIdentifier => ComposeDownDisposition.SkippedMissingIdentifier,
            RemovalReason.OutsideProject => ComposeDownDisposition.SkippedOutsideProject,
            RemovalReason.UnselectedService => ComposeDownDisposition.RetainedUnselectedService,
            RemovalReason.PartialProject => ComposeDownDisposition.RetainedPartialProject,
            RemovalReason.ExternalVolume => ComposeDownDisposition.RetainedExternalVolume,
            RemovalReason.KeepVolumes => ComposeDownDisposition.RetainedByVolumePolicy,
            RemovalReason.None when project is not null && item.Resource == TeardownResource.Container
                => ComposeDownDisposition.Candidate,
            RemovalReason.None when item.Resource == TeardownResource.Volume && item.Identifier is { } name &&
                managed?.Contains(name) == true => ComposeDownDisposition.Candidate,
            _ => ComposeDownDisposition.Unknown
        });

        var resources = journal.Snapshot().Resources;
        IReadOnlyList<ComposeDownResourcePreview> For(TeardownResource kind) =>
            resources.Where(item => item.Resource == kind).Select(Describe).ToList().AsReadOnly();

        return new ComposeDownPreview
        {
            LabelOnly = project is null,
            Containers = For(TeardownResource.Container),
            Volumes = For(TeardownResource.Volume)
        };
    }

    private static Dictionary<string, string> OwnershipLabels(IReadOnlyDictionary<string, string>? labels)
    {
        // A caller can supply a case-insensitive dictionary. Match the actual
        // key spelling and never copy unrelated labels into the observation.
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (labels is not null)
            foreach (var (key, value) in labels)
                if (key is ComposeConstants.ProjectLabel or ComposeConstants.ServiceLabel)
                    result.Add(key, value);
        return result;
    }
}
