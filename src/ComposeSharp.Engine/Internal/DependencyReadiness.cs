using System.Net;
using ComposeSharp.Loader.Models;
using Docker.DotNet;
using Docker.DotNet.Models;

namespace ComposeSharp.Engine.Internal;

/// <summary>Applies one dependency edge to all of its regular service replicas.</summary>
internal static class DependencyReadiness
{
    public static async Task WaitAsync(
        string service,
        string dependency,
        ComposeDependency? options,
        Func<CancellationToken, Task<IReadOnlyList<ContainerListResponse>>> list,
        Func<string, CancellationToken, Task<ContainerInspectResponse>> inspect,
        TimeSpan? timeout,
        Action<string> warn,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var prefix = $"Service '{service}' depends on '{dependency}'";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout is { } limit) deadline.CancelAfter(limit);
        var token = deadline.Token;
        var pending = new List<string>();
        try
        {
            var containers = ContainerLifecycle.FilterOneOffContainers(await list(token), includeOneOff: false).ToList();
            token.ThrowIfCancellationRequested();
            if (containers.Count == 0)
            {
                Unavailable("the dependency has no containers to start.");
                return;
            }

            while (true)
            {
                pending.Clear();
                foreach (var container in containers)
                {
                    token.ThrowIfCancellationRequested();
                    ContainerInspectResponse response;
                    try
                    {
                        response = await inspect(container.ID, token);
                    }
                    catch (DockerApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
                    {
                        Unavailable($"dependency container '{container.ID}' disappeared before it became ready.", ex);
                        return;
                    }

                    token.ThrowIfCancellationRequested();
                    var result = Check(response, options?.Condition);
                    if (result.Failure is not null)
                    {
                        Unavailable($"dependency container '{container.ID}' {result.Failure}");
                        return;
                    }
                    if (!result.Ready)
                        pending.Add(container.ID[..Math.Min(12, container.ID.Length)]);
                }

                if (pending.Count == 0) return;
                await Task.Delay(TimeSpan.FromMilliseconds(200), token);
            }
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            var condition = options?.Condition ?? "running or healthy";
            var message = $"Service '{service}' timed out waiting for dependency '{dependency}' ({condition}).";
            if (pending.Count > 0) message += $" Pending containers: {string.Join(", ", pending)}.";
            if (options?.Required != false) throw new TimeoutException(message, ex);
            warn(message);
        }

        void Unavailable(string reason, Exception? inner = null)
        {
            ct.ThrowIfCancellationRequested();
            var message = $"{prefix}, but {reason}";
            if (options?.Required != false) throw new InvalidOperationException(message, inner);
            warn(message);
        }
    }

    private static (bool Ready, string? Failure) Check(ContainerInspectResponse response, string? condition)
    {
        var state = response.State;
        if (state is null || state.Paused || state.Restarting || state.Status is "created" or "restarting")
            return (false, null);

        if (condition == "service_completed_successfully")
        {
            if (state.Running) return (false, null);
            if (state.Status == "exited")
                return state.ExitCode == 0 ? (true, null) : (false, $"exited with code {state.ExitCode}.");
        }

        if (!ContainerLifecycle.IsRunningNormally(state))
            return (false, $"entered state '{state.Status}' before it became ready.");

        // Short syntax retains the SDK's policy, including image-inherited checks.
        if (condition == "service_started") return (true, null);
        if (!ContainerLifecycle.RequiresHealthy(response))
            return condition == "service_healthy"
                ? (false, "has no enabled health check.")
                : (true, null);

        var health = state.Health?.Status;
        if (string.Equals(health, "unhealthy", StringComparison.OrdinalIgnoreCase))
            return (false, "became unhealthy.");
        return (string.Equals(health, "healthy", StringComparison.OrdinalIgnoreCase), null);
    }
}
