using System.Globalization;
using ComposeSharp.Api;
using ComposeSharp.Loader.Models;
using Docker.DotNet.Models;

namespace ComposeSharp.Engine.Internal;

internal enum ReplicaAction { Keep, Create, Recreate, Remove }

internal enum ReplicaReason { Unchanged, Missing, ScaledDown, NameChanged, ImageChanged, ConfigurationChanged }

internal sealed record ReplicaDecision(int Index, string? ContainerId, ReplicaAction Action, ReplicaReason Reason);

/// <summary>
/// Pure configuration comparison for one selected service. These are decisions by
/// replica index, not a mutation sequence or a determination of runtime readiness.
/// </summary>
internal static class ServiceReconciliationPlanner
{
    internal static IReadOnlyList<ReplicaDecision> Plan(
        string projectName, ComposeProject project, ServiceDefinition service, int replicas,
        string imageId, ReadOnlySpan<byte> key, IEnumerable<ContainerListResponse> observed)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectName);
        ArgumentException.ThrowIfNullOrWhiteSpace(service.Name);
        ArgumentOutOfRangeException.ThrowIfNegative(replicas);

        if (service.Labels.Keys.Any(name => name is ComposeConstants.ProjectLabel or ComposeConstants.ServiceLabel
                or ComposeConstants.OneOffLabel or ComposeConstants.ContainerNumberLabel or ComposeConstants.ConfigHashLabel))
            throw new InvalidOperationException("A service label conflicts with the reconciliation identity.");

        var current = IndexReplicas(projectName, service.Name, observed);
        var decisions = new List<ReplicaDecision>();
        // Scaling to zero needs no image resolution or key.
        var fingerprint = replicas == 0 ? string.Empty : ServiceFingerprint.Compute(projectName, project, service, imageId, key);
        for (var i = 0; i < replicas; i++)
        {
            var index = i + 1;
            if (!current.Remove(index, out var container))
            {
                decisions.Add(new(index, null, ReplicaAction.Create, ReplicaReason.Missing));
                continue;
            }

            var name = ContainerLifecycle.ReplicaName(projectName, service, replicas, index);
            var reason = Compare(container, name, imageId, fingerprint);
            var action = reason == ReplicaReason.Unchanged ? ReplicaAction.Keep : ReplicaAction.Recreate;
            decisions.Add(new(index, container.ID, action, reason));
        }

        foreach (var (index, container) in current.OrderBy(pair => pair.Key))
            decisions.Add(new(index, container.ID, ReplicaAction.Remove, ReplicaReason.ScaledDown));
        return decisions;
    }

    private static ReplicaReason Compare(ContainerListResponse container, string name, string imageId, string fingerprint)
    {
        if (container.Names?.Any(n => n == name || n == "/" + name) != true)
            return ReplicaReason.NameChanged;
        if (container.ImageID != imageId)
            return ReplicaReason.ImageChanged;
        if (!container.Labels.TryGetValue(ComposeConstants.ConfigHashLabel, out var hash) || hash != fingerprint)
            return ReplicaReason.ConfigurationChanged;
        return ReplicaReason.Unchanged;
    }

    private static Dictionary<int, ContainerListResponse> IndexReplicas(
        string projectName, string serviceName, IEnumerable<ContainerListResponse> observed)
    {
        var current = new Dictionary<int, ContainerListResponse>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var container in observed)
        {
            var labels = container.Labels;
            if (labels is null || !labels.TryGetValue(ComposeConstants.ProjectLabel, out var project) ||
                project != projectName || LabelHelper.GetServiceName(labels) != serviceName)
                continue;

            // Never guess that a missing or malformed one-off flag denotes a managed replica.
            if (!labels.TryGetValue(ComposeConstants.OneOffLabel, out var flag) || !bool.TryParse(flag, out var oneOff))
                throw new InvalidOperationException("Cannot determine whether a service container is a one-off.");
            if (oneOff) continue;

            if (!labels.TryGetValue(ComposeConstants.ContainerNumberLabel, out var number) ||
                !int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var index) ||
                index < 1 || number != index.ToString(CultureInfo.InvariantCulture) ||
                string.IsNullOrWhiteSpace(container.ID) || !ids.Add(container.ID) || !current.TryAdd(index, container))
                throw new InvalidOperationException("Service replica identity is missing, invalid or ambiguous.");
        }
        return current;
    }
}
