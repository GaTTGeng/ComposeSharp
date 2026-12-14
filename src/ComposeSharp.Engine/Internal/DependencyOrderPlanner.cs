// Rider inspection rationale: The existing collection construction is retained to make its concrete type and initialization clear.
// ReSharper disable UseCollectionExpression
using ComposeSharp.Loader.Models;

namespace ComposeSharp.Engine.Internal;

/// <summary>Plans a stable order for starting services after their dependencies.</summary>
internal static class DependencyOrderPlanner
{
    /// <summary>
    /// Returns selected services and their transitive dependencies in stable topological order.
    /// Service names are matched without regard to case.
    /// </summary>
    /// <param name="services">Services in source order.</param>
    /// <param name="requestedServices">Requested service names, or null to select every service.</param>
    /// <exception cref="InvalidOperationException">A requested service or dependency is missing, names are duplicated, or dependencies contain a cycle.</exception>
    public static IReadOnlyList<ServiceDefinition> Plan(
        IReadOnlyList<ServiceDefinition> services,
        IReadOnlyList<string>? requestedServices = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var selected = ValidateSelection(services, requestedServices, out var byName);

        // Expand only the requested closure, so unrelated invalid services do not block a subset operation.
        var pending = new Stack<string>(selected);
        while (pending.TryPop(out var name))
        {
            var service = byName[name];
            foreach (var dependency in service.DependsOn)
            {
                if (!byName.ContainsKey(dependency))
                {
                    if (service.DependencyOptions.GetValueOrDefault(dependency)?.Required == false)
                        continue;
                    throw new InvalidOperationException($"Service '{service.Name}' depends on missing service '{dependency}' (undefined or inactive profile).");
                }
                if (selected.Add(dependency)) pending.Push(dependency);
            }
        }

        return OrderSelected(services.Where(service => selected.Contains(service.Name)).ToList());
    }

    // A lifecycle target is a boundary, not a request to reconcile its dependency
    // closure. OrderSelected considers only edges between the supplied services.
    public static IReadOnlyList<ServiceDefinition> PlanLifecycleStartup(
        ComposeProject project, IReadOnlyList<string>? profiles, IReadOnlyList<string>? requested)
    {
        if (requested is null) return PlanStartup(project, profiles, null);

        // Keep the graph's unknown-name check separate from the lifecycle filter.
        // A case variant is a known graph name but never selects a container.
        var eligible = Eligible(project, profiles, requested);
        ValidateSelection(eligible, requested, out _);
        var targets = requested.ToHashSet(StringComparer.Ordinal);
        return OrderSelected(eligible.Where(service => targets.Contains(service.Name)).ToList());
    }

    private static HashSet<string> ValidateSelection(
        IReadOnlyList<ServiceDefinition> services,
        IReadOnlyList<string>? requestedServices,
        out Dictionary<string, ServiceDefinition> byName)
    {
        byName = new Dictionary<string, ServiceDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var service in services)
        {
            if (!byName.TryAdd(service.Name, service))
                throw new InvalidOperationException($"Service name '{service.Name}' is duplicated (service names are case-insensitive).");
        }

        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (requestedServices is null)
        {
            selected.UnionWith(byName.Keys);
        }
        else
        {
            foreach (var requested in requestedServices)
            {
                if (!byName.ContainsKey(requested))
                    throw new InvalidOperationException($"Requested service '{requested}' does not exist.");
                selected.Add(requested);
            }
        }
        return selected;
    }

    // Offline reconciliation includes the dependency closure. Explicit targets
    // enable their profiles for that closure only, not for unrelated services.
    public static IReadOnlyList<ServiceDefinition> PlanStartup(
        ComposeProject project, IReadOnlyList<string>? profiles, IReadOnlyList<string>? requested)
        => Plan(Eligible(project, profiles, requested), requested);

    private static IReadOnlyList<ServiceDefinition> Eligible(
        ComposeProject project, IReadOnlyList<string>? profiles, IReadOnlyList<string>? requested)
    {
        if (requested is not { Count: > 0 })
            return ProfileServiceSelector.Select(project, profiles);

        var targets = requested.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var enabled = (profiles ?? []).Concat(project.Services
            .Where(service => targets.Contains(service.Name))
            .SelectMany(service => service.Profiles)).ToList();
        return ProfileServiceSelector.Select(project, enabled);
    }

    // A partial down must neither expand its selection nor require missing services.
    public static IReadOnlyList<string> PlanShutdown(
        ComposeProject project, IReadOnlyList<string> selected)
    {
        var names = selected.ToHashSet(StringComparer.Ordinal);
        var order = OrderSelected(project.Services.Where(service => names.Contains(service.Name)).ToList());
        return order.Reverse().Select(service => service.Name).ToList();
    }

    public static async Task RestartAsync(
        ComposeProject project, IReadOnlyList<string>? profiles, IReadOnlyList<string> requested,
        bool noDeps, Func<string, Task<bool>> restart, CancellationToken ct)
    {
        var roots = requested.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var active = ProfileServiceSelector.Select(project, profiles)
            .Select(service => service.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var eligible = project.Services.Where(service => active.Contains(service.Name) || roots.Contains(service.Name)).ToList();
        var selected = new HashSet<string>(roots, StringComparer.OrdinalIgnoreCase);
        if (!noDeps)
        {
            // Expand towards dependents only over explicit restart edges.
            var pending = new Queue<string>(roots);
            while (pending.TryDequeue(out var name))
                foreach (var service in eligible)
                    if (service.DependencyOptions.GetValueOrDefault(name)?.Restart == true && selected.Add(service.Name))
                        pending.Enqueue(service.Name);
        }

        var restarted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var service in OrderSelected(eligible.Where(item => selected.Contains(item.Name)).ToList()))
        {
            ct.ThrowIfCancellationRequested();
            // Do not cascade when the dependency has no regular containers.
            if (!roots.Contains(service.Name) &&
                !service.DependencyOptions.Any(pair => pair.Value.Restart && restarted.Contains(pair.Key)))
                continue;
            if (await restart(service.Name))
                restarted.Add(service.Name);
        }
    }

    private static IReadOnlyList<ServiceDefinition> OrderSelected(IReadOnlyList<ServiceDefinition> selected)
    {
        var byName = selected.ToDictionary(service => service.Name, StringComparer.OrdinalIgnoreCase);
        var remaining = selected.ToList();
        var orderedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<ServiceDefinition>(remaining.Count);
        while (remaining.Count > 0)
        {
            // Scanning source order on each pass keeps independent peers in document order.
            var ready = remaining.Where(service => service.DependsOn.All(name => !byName.ContainsKey(name) || orderedNames.Contains(name))).ToList();
            if (ready.Count == 0)
            {
                var cycle = FindCycle(remaining, byName);
                throw new InvalidOperationException($"Service dependency cycle detected: {string.Join(" -> ", cycle)}.");
            }

            foreach (var service in ready)
            {
                result.Add(service);
                orderedNames.Add(service.Name);
                remaining.Remove(service);
            }
        }

        return result;
    }

    private static IReadOnlyList<string> FindCycle(
        IReadOnlyList<ServiceDefinition> remaining,
        IReadOnlyDictionary<string, ServiceDefinition> byName)
    {
        var remainingNames = remaining.Select(service => service.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var state = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var stack = new List<string>();

        foreach (var service in remaining)
        {
            var cycle = Visit(service.Name);
            if (cycle is not null) return cycle;
        }

        return remaining.Select(service => service.Name).ToArray();

        IReadOnlyList<string>? Visit(string name)
        {
            state[name] = 1;
            stack.Add(name);
            foreach (var dependency in byName[name].DependsOn)
            {
                if (!remainingNames.Contains(dependency)) continue;
                if (state.GetValueOrDefault(dependency) == 1)
                {
                    var start = stack.FindIndex(item => StringComparer.OrdinalIgnoreCase.Equals(item, dependency));
                    return stack.Skip(start).Append(dependency).ToArray();
                }
                if (!state.ContainsKey(dependency))
                {
                    var cycle = Visit(dependency);
                    if (cycle is not null) return cycle;
                }
            }
            stack.RemoveAt(stack.Count - 1);
            state[name] = 2;
            return null;
        }
    }
}
// ReSharper restore UseCollectionExpression
