using ComposeSharp.Api;
using ComposeSharp.Loader.Models;
using Docker.DotNet.Models;

namespace ComposeSharp.Engine.Internal;

internal sealed record RestartHint(int ReplicaIndex, IReadOnlyList<string> Dependencies);

internal sealed record ServicePlan(
    string Name, IReadOnlyList<ReplicaDecision> Replicas, IReadOnlyList<RestartHint> RestartHints);

/// <summary>
/// Offline comparison of the existing startup selection. A restart hint is conditional
/// on a direct dependency being updated; it neither replaces a decision nor runs it.
/// </summary>
internal static class ProjectReconciliationPlanner
{
    internal static IReadOnlyList<ServicePlan> Plan(
        string projectName, ComposeProject project, IReadOnlyList<string>? profiles,
        IReadOnlyList<string>? requested, IReadOnlyDictionary<string, (int Replicas, string ImageId)> desired,
        ReadOnlySpan<byte> key, IEnumerable<ContainerListResponse> observed)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectName);
        var ordered = DependencyOrderPlanner.PlanStartup(project, profiles, requested);
        if (ordered.Count == 0) return [];

        var selected = ordered.Select(service => service.Name).ToHashSet(StringComparer.Ordinal);
        var snapshots = SelectedSnapshots(projectName, selected, observed);
        var byService = snapshots.Values.ToLookup(c => c.Labels[ComposeConstants.ServiceLabel], StringComparer.Ordinal);
        var targets = desired.ToDictionary(StringComparer.Ordinal);
        var changed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var plans = new List<ServicePlan>();

        foreach (var service in ordered)
        {
            if (!targets.TryGetValue(service.Name, out var target))
                throw new InvalidOperationException("Missing desired state for a selected service.");
            var decisions = ServiceReconciliationPlanner.Plan(projectName, project, service,
                target.Replicas, target.ImageId, key, byService[service.Name]);

            // Graph resolution follows PlanStartup. Snapshot labels, however, must
            // match the declared service and project names exactly.
            var triggers = service.DependsOn
                .Where(name => service.DependencyOptions.GetValueOrDefault(name)?.Restart == true && changed.ContainsKey(name))
                .Select(name => changed[name]).Distinct(StringComparer.Ordinal).ToList().AsReadOnly();
            var hints = new List<RestartHint>();
            foreach (var decision in decisions)
            {
                if (decision.ContainerId is not { } id || !ComparableRunningReplica(snapshots[id]))
                    continue;
                if (decision.Action == ReplicaAction.Recreate)
                    changed[service.Name] = service.Name;
                else if (decision.Action == ReplicaAction.Keep && triggers.Count > 0)
                    hints.Add(new RestartHint(decision.Index, triggers));
            }
            plans.Add(new ServicePlan(service.Name, decisions, hints.AsReadOnly()));
        }
        return plans.AsReadOnly();
    }

    // A legacy or incomplete snapshot still receives the single-service planner's
    // decision, but does not prove a change to propagate to another service.
    private static bool ComparableRunningReplica(ContainerListResponse container) =>
        container.State == "running" && container.Names?.Any(name => !string.IsNullOrWhiteSpace(name)) == true &&
        ServiceFingerprint.IsResolvedImageId(container.ImageID) &&
        container.Labels.TryGetValue(ComposeConstants.ConfigHashLabel, out var hash) &&
        ServiceFingerprint.IsCurrentFormat(hash);

    private static Dictionary<string, ContainerListResponse> SelectedSnapshots(
        string projectName, IReadOnlySet<string> selected, IEnumerable<ContainerListResponse> observed)
    {
        var snapshots = new Dictionary<string, ContainerListResponse>(StringComparer.Ordinal);
        foreach (var container in observed)
        {
            if (container.Labels is null) continue;
            // Do not inherit a caller's case-insensitive label comparer or copy
            // unrelated labels. The per-service planner validates replica indexes.
            var labels = container.Labels.Where(pair => pair.Key is ComposeConstants.ProjectLabel
                    or ComposeConstants.ServiceLabel or ComposeConstants.OneOffLabel
                    or ComposeConstants.ContainerNumberLabel or ComposeConstants.ConfigHashLabel)
                .ToDictionary(StringComparer.Ordinal);
            if (labels.GetValueOrDefault(ComposeConstants.ProjectLabel) != projectName ||
                labels.GetValueOrDefault(ComposeConstants.ServiceLabel) is not { } service || !selected.Contains(service))
                continue;
            if (bool.TryParse(labels.GetValueOrDefault(ComposeConstants.OneOffLabel), out var oneOff) && oneOff)
                continue;
            if (string.IsNullOrWhiteSpace(container.ID) || !snapshots.TryAdd(container.ID, new ContainerListResponse
                {
                    ID = container.ID, ImageID = container.ImageID, Names = container.Names,
                    State = container.State, Labels = labels
                }))
                throw new InvalidOperationException("Selected service container identity is missing or ambiguous.");
        }
        return snapshots;
    }
}
