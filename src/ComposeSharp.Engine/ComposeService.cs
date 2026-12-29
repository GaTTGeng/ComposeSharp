// Rider inspection rationale: This synchronous path is intentionally used here; switching overloads changes fixture or call sequencing.
// ReSharper disable MethodHasAsyncOverload
using System.Runtime.CompilerServices;
using System.Text;
using ComposeSharp.Api;
using ComposeSharp.Engine.Internal;
using ComposeSharp.Loader;
using ComposeSharp.Loader.Models;
using Docker.DotNet;
using Docker.DotNet.Models;
using ServiceStatus = ComposeSharp.Api.ServiceStatus;

namespace ComposeSharp.Engine;

/// <summary>
/// Default <see cref="IComposeService"/> implementation backed by Docker.DotNet.
/// Loads a Compose project from disk and manages only the Docker resources labeled with that project's name.
/// </summary>
public sealed partial class ComposeService : IComposeService
{
    private readonly ComposeFileLoader _loader = new();
    private readonly DockerClientFactory _clientFactory;
    private readonly ContainerLifecycle _containers = new();
    private readonly NetworkManager _networks = new();
    private readonly ImageManager _images = new();
    private readonly LogStreamer _logs = new();
    private readonly ProcessInspector _processes = new();
    private readonly EventStreamer _events = new();

    /// <summary>Creates a Compose service backed by the configured Docker daemon.</summary>
    public ComposeService() : this(new DockerClientFactory())
    {
    }

    internal ComposeService(DockerClientFactory clientFactory)
    {
        _clientFactory = clientFactory;
    }

    /// <summary>
    /// Builds images for the selected services that define a <c>build</c> section.
    /// </summary>
    public async Task BuildAsync(ComposeProjectContext context, ComposeBuildOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (options?.Services is { Count: 0 }) return;

        // Load project -> open client -> keep only services that define a build section.
        var project = LoadProjectInternal(context);
        using var client = _clientFactory.CreateClient(context.SocketPath);
        var targetServices = ProfileServiceSelector
            .Select(project, context.Profiles, options?.Services)
            .Where(service => service.Build is not null)
            .ToList();

        foreach (var service in targetServices)
        {
            // Resolve the build context directory and API parameters for this service.
            var build = service.Build!;
            var contextDirectory = Path.GetFullPath(Path.Combine(project.WorkingDirectory, build.Context ?? build.ContextDirectory ?? "."));
            var parameters = DockerBuildParametersFactory.Create(service, options);
            var dockerfile = parameters.Dockerfile;
            // The build request's Dockerfile path is rewritten to the path the Dockerfile will have
            // inside the context tar stream, which also covers Dockerfiles living outside the context
            // (they are staged under a reserved archive name).
            var dockerfileArchivePath = DockerBuildContextArchive.GetDockerfileArchivePath(contextDirectory, dockerfile);
            parameters.Dockerfile = dockerfileArchivePath;
            // Stage the context tar stream, progress sink, and optional registry credentials.
            await using var archive = DockerBuildContextArchive.Create(
                contextDirectory, dockerfile, dockerfileArchivePath, cancellationToken);
            var progress = new BuildProgress(service.Name, options?.LogConsumer);
            var authConfigs = context.RegistryAuth is { } auth
                ? new[] { ImageManager.CreateAuthConfig(auth) }
                : [];

            // Execute the build, then surface any error the progress stream captured.
            await client.Images.BuildImageFromDockerfileAsync(
                parameters,
                archive,
                authConfigs,
                null,
                progress,
                cancellationToken);
            progress.ThrowIfFailed();
        }
    }

    /// <summary>
    /// Inspects external references and creates project infrastructure, then reconciles services in dependency order.
    /// </summary>
    /// <remarks>A published range for one target port is rejected before resource creation on Windows daemons.</remarks>
    public async Task UpAsync(ComposeProjectContext context, ComposeUpOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (options?.Services is { Count: 0 }) return;

        // Load project -> open client.
        var project = LoadProjectInternal(context);
        using var client = _clientFactory.CreateClient(context.SocketPath);

        // Validate and order selected services before creating any project resources.
        var targetServices = DependencyOrderPlanner.PlanLifecycleStartup(project, context.Profiles, options?.Services);
        if (options?.Services is not null && targetServices.Count == 0) return;
        var servicesByName = targetServices.ToDictionary(service => service.Name, StringComparer.OrdinalIgnoreCase);
        var dependencyTimeout = GetDependencyWaitTimeout(options?.DependencyWaitTimeoutSeconds);
        await ValidatePublishedPortRangesAsync(client, project, targetServices.Select(service => service.Name), cancellationToken);
        await _networks.EnsureProjectInfrastructureAsync(client, context.ProjectName, project,
            targetServices, cancellationToken);

        foreach (var service in targetServices)
        {
            await WaitForDependenciesAsync(client, context.ProjectName, service, servicesByName,
                options?.Services is not null, dependencyTimeout, options?.LogConsumer, cancellationToken);

            // Replica precedence: an explicit Scale option wins over deploy.replicas, which wins over 1.
            var replicas = 1;
            if (options?.Scale is { Count: > 0 } scale && scale.TryGetValue(service.Name, out var s))
                replicas = s;
            else if (service.Deploy?.Replicas is { } r)
                replicas = r;

            // Honor the "always" pull policy before reconciling the service.
            if (options?.Pull == "always" && service.Image is not null)
                await _images.PullImageAsync(client, context.RegistryAuth, service.Image, cancellationToken);

            // Reconcile containers toward the desired replica count and report progress lines.
            await foreach (var line in _containers.ReconcileServiceAsync(
                client, context.ProjectName, project, service, replicas,
                options?.Pull == "always", context.RegistryAuth, cancellationToken))
            {
                options?.LogConsumer?.OnStatus(service.Name, line);
            }
        }
    }

    /// <summary>
    /// Stops and removes the selected containers in reverse dependency order when the project is available.
    /// </summary>
    /// <remarks>
    /// Networks — and volumes when <c>RemoveVolumes</c> is set — are removed only when every defined
    /// service is being torn down, so a partial down cannot break the services left running.
    /// External names declared in the loaded project are retained even if a stale project label matches.
    /// </remarks>
    public async Task DownAsync(ComposeProjectContext context, ComposeDownOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (options?.Services is { Count: 0 }) return;
        // Resolve the service selection first; a missing Compose file falls back to label-only mode.
        var selection = SelectExistingServices(context, options?.Services);
        var targetServiceNames = selection.ServiceNames?.ToHashSet(StringComparer.Ordinal);
        var shutdownOrder = selection.Project is null ? null :
            DependencyOrderPlanner.PlanShutdown(selection.Project, selection.ServiceNames!);
        using var client = _clientFactory.CreateClient(context.SocketPath);
        // Default stop grace is 10 seconds before the container is killed.
        var timeout = options?.TimeoutSeconds.HasValue == true
            ? new ContainerStopParameters { WaitBeforeKillSeconds = (uint)options.TimeoutSeconds.Value }
            : new ContainerStopParameters { WaitBeforeKillSeconds = 10 };

        // Limit the teardown to the selected services via the service label.
        var containers = await _containers.ListProjectContainersAsync(client, context.ProjectName, true, cancellationToken);
        containers = FilterContainersByService(containers, targetServiceNames);
        if (shutdownOrder is not null)
        {
            var rank = shutdownOrder.Select((name, index) => (name, index))
                .ToDictionary(item => item.name, item => item.index, StringComparer.Ordinal);
            containers = containers.OrderBy(container => rank[container.Labels[ComposeConstants.ServiceLabel]]).ToList();
        }

        // Stop then force-remove each container; a missing/already-stopped container is not an error.
        foreach (var container in containers)
        {
            try { await client.Containers.StopContainerAsync(container.ID, timeout, cancellationToken); }
            catch (DockerApiException) { }
            await _containers.RemoveContainerAsync(client, container.ID, true, cancellationToken);
        }

        // Networks (and volumes only when asked) are removed only for a full-project down so
        // a partial teardown cannot break services that keep running.
        if (selection.IncludesAllDefinedServices)
        {
            await _networks.CleanupNetworksAsync(client, context.ProjectName, cancellationToken);
            if (options?.RemoveVolumes == true)
                await _networks.CleanupVolumesAsync(client.Volumes, context.ProjectName, selection.Project, cancellationToken);
        }
    }

    /// <summary>
    /// Creates and starts selected containers without pulling images, after selected dependencies are ready.
    /// </summary>
    /// <remarks>A published range for one target port is rejected before resource creation on Windows daemons.</remarks>
    public async Task CreateAsync(ComposeProjectContext context, ComposeCreateOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (options?.Services is { Count: 0 }) return;

        // Load project -> open client.
        var project = LoadProjectInternal(context);
        using var client = _clientFactory.CreateClient(context.SocketPath);
        // Validate and order selected services before creating any project resources.
        var targetServices = DependencyOrderPlanner.PlanLifecycleStartup(project, context.Profiles, options?.Services);
        if (options?.Services is not null && targetServices.Count == 0) return;
        var servicesByName = targetServices.ToDictionary(service => service.Name, StringComparer.OrdinalIgnoreCase);
        var dependencyTimeout = GetDependencyWaitTimeout(options?.DependencyWaitTimeoutSeconds);
        await ValidatePublishedPortRangesAsync(client, project, targetServices.Select(service => service.Name), cancellationToken);
        await _networks.EnsureProjectInfrastructureAsync(client, context.ProjectName, project,
            targetServices, cancellationToken);
        foreach (var service in targetServices)
        {
            await WaitForDependenciesAsync(client, context.ProjectName, service, servicesByName,
                options?.Services is not null, dependencyTimeout, null, cancellationToken);

            // Replica count comes from an explicit Scale option, else default to 1.
            var replicas = 1;
            if (options?.Scale is { Count: > 0 } scale && scale.TryGetValue(service.Name, out var s))
                replicas = s;

            // Skip recreation when NoRecreate is set and the service already has containers.
            var existing = ContainerLifecycle.FilterOneOffContainers(
                await _containers.ListServiceContainersAsync(client, context.ProjectName, service.Name, true, cancellationToken),
                includeOneOff: false).ToList();
            if (options?.NoRecreate == true && existing.Count > 0) continue;

            // Replace existing containers rather than reconciling in place.
            foreach (var c in existing)
                await _containers.RemoveContainerAsync(client, c.ID, true, cancellationToken);

            for (var i = 1; i <= replicas; i++)
            {
                var name = ContainerLifecycle.ReplicaName(context.ProjectName, service, replicas, i);
                // Create without pulling; image pulls are PullAsync/UpAsync's concern.
                await _containers.CreateAndStartAsync(client, context.ProjectName, project, service, name, i, false, cancellationToken);
            }
        }
    }

    /// <summary>Starts only the selected existing containers in dependency order.</summary>
    public async Task StartAsync(ComposeProjectContext context, ComposeStartOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (options?.Services is { Count: 0 }) return;

        using var client = _clientFactory.CreateClient(context.SocketPath);
        ComposeProject project;
        try
        {
            project = LoadProjectInternal(context);
        }
        catch (FileNotFoundException) when (context.Profiles is not { Count: > 0 })
        {
            // Keep label-only startup available when the source Compose file has been removed.
            await _containers.StartContainersAsync(client, context.ProjectName, options?.Services, cancellationToken);
            return;
        }

        var targetServices = DependencyOrderPlanner.PlanLifecycleStartup(project, context.Profiles, options?.Services);
        if (options?.Services is not null && targetServices.Count == 0) return;
        var servicesByName = targetServices.ToDictionary(service => service.Name, StringComparer.OrdinalIgnoreCase);
        var dependencyTimeout = GetDependencyWaitTimeout(options?.DependencyWaitTimeoutSeconds);
        foreach (var service in targetServices)
        {
            await WaitForDependenciesAsync(client, context.ProjectName, service, servicesByName,
                options?.Services is not null, dependencyTimeout, options?.Attach, cancellationToken);
            await _containers.StartContainersAsync(client, context.ProjectName, [service.Name], cancellationToken);
        }
    }

    /// <summary>Stops existing containers of the selected services, waiting up to <c>TimeoutSeconds</c> before killing them.</summary>
    public async Task StopAsync(ComposeProjectContext context, ComposeStopOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (options?.Services is { Count: 0 }) return;

        // Filter by selected services; TimeoutSeconds null falls through to the lifecycle default grace period.
        var services = SelectExistingServices(context, options?.Services).ServiceNames;
        using var client = _clientFactory.CreateClient(context.SocketPath);
        await _containers.StopContainersAsync(client, context.ProjectName, services, options?.TimeoutSeconds, cancellationToken);
    }

    /// <summary>Restarts selected services, then their running dependents that opt in to restart propagation.</summary>
    public async Task RestartAsync(ComposeProjectContext context, ComposeRestartOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (options?.Services is { Count: 0 }) return;
        var selection = SelectExistingServices(context, options?.Services);
        using var client = _clientFactory.CreateClient(context.SocketPath);
        if (selection.Project is null)
        {
            await _containers.RestartContainersAsync(
                client, context.ProjectName, selection.ServiceNames, options?.TimeoutSeconds, cancellationToken);
            return;
        }

        await DependencyOrderPlanner.RestartAsync(
            selection.Project, context.Profiles, selection.ServiceNames!, options?.NoDeps == true,
            name => _containers.RestartContainersAsync(
                client, context.ProjectName, [name], options?.TimeoutSeconds, cancellationToken,
                includeStopped: selection.ServiceNames!.Contains(name)), cancellationToken);
    }

    /// <summary>Pulls the images of the selected services.</summary>
    public async Task PullAsync(ComposeProjectContext context, ComposePullOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (options?.Services is { Count: 0 }) return;

        // Load project -> open client -> profile-filter services, then pull their images.
        var project = LoadProjectInternal(context);
        using var client = _clientFactory.CreateClient(context.SocketPath);
        var targetServices = ProfileServiceSelector.Select(project, context.Profiles, options?.Services);
        await _images.PullImagesAsync(client, targetServices, context.RegistryAuth, cancellationToken);
    }

    /// <summary>
    /// Pushes the images of the selected services to their registries.
    /// </summary>
    /// <remarks>
    /// Per-service push failures are swallowed when <c>IgnoreFailures</c> is set. That includes both
    /// Docker API errors and registry errors reported through the push progress stream.
    /// </remarks>
    public async Task PushAsync(ComposeProjectContext context, ComposePushOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (options?.Services is { Count: 0 }) return;

        // Load project -> open client -> profile-filter services.
        var project = LoadProjectInternal(context);
        using var client = _clientFactory.CreateClient(context.SocketPath);
        var targetServices = ProfileServiceSelector.Select(project, context.Profiles, options?.Services);

        foreach (var service in targetServices)
        {
            // Only services with a concrete image reference can be pushed.
            if (service.Image is not null)
            {
                try { await _images.PushImageAsync(client, context.RegistryAuth, service.Image, cancellationToken); }
                catch (Exception ex) when (options?.IgnoreFailures == true && ImageManager.IsPushFailure(ex)) { }
            }
        }
    }

    /// <summary>Sends a signal (default SIGKILL) to the containers of the selected services.</summary>
    public async Task KillAsync(ComposeProjectContext context, ComposeKillOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (options?.Services is { Count: 0 }) return;

        // Filter by selected services, then signal their containers (default SIGKILL).
        var services = SelectExistingServices(context, options?.Services).ServiceNames;
        using var client = _clientFactory.CreateClient(context.SocketPath);
        await _containers.KillContainersAsync(client, context.ProjectName, services, options?.Signal ?? "SIGKILL", cancellationToken);
    }

    /// <summary>
    /// Runs a one-off container for a service and returns its container ID.
    /// </summary>
    /// <remarks>
    /// The container is labeled one-off with container number 0 so service reconciliation ignores it.
    /// Unless detached, the container's output is written to the console and the container is then
    /// removed unless <c>Remove</c> is explicitly false.
    /// A published range for one target port is rejected before resource creation on Windows daemons.
    /// </remarks>
    public async Task<string> RunAsync(ComposeProjectContext context, string serviceName, ComposeRunOptions? options = null, CancellationToken cancellationToken = default)
    {
        // Load project and resolve the single target service (profile-filtered).
        var project = LoadProjectInternal(context);
        var service = ProfileServiceSelector.Select(project, context.Profiles, [serviceName]).SingleOrDefault()
            ?? throw new InvalidOperationException($"Service '{serviceName}' not found.");

        // One-off containers still need the project networks/volumes in place.
        using var client = _clientFactory.CreateClient(context.SocketPath);
        await ValidatePublishedPortRangesAsync(client, project, [service.Name], cancellationToken);
        await _networks.EnsureProjectInfrastructureAsync(client, context.ProjectName, project,
            [service], cancellationToken);

        // Unique default name plus replica index 0 and the one-off label keep reconciliation from adopting this container.
        var name = options?.Name ?? $"{context.ProjectName}-{serviceName}-run-{Guid.NewGuid().ToString()[..8]}";
        var containerId = await _containers.CreateAndStartAsync(client, context.ProjectName, project, service, name, 0, true, cancellationToken);

        // Detached mode returns as soon as the container is running.
        if (options?.Detach == true) return containerId;

        // Attached mode captures the combined stdout/stderr stream and echoes it to the console.
        using var stream = await client.Containers.GetContainerLogsAsync(containerId, false,
            new ContainerLogsParameters { ShowStdout = true, ShowStderr = true, Follow = true, Tail = "all" }, cancellationToken);
        var (stdout, stderr) = await stream.ReadOutputToEndAsync(cancellationToken);
        Console.Write(stdout);
        Console.Error.Write(stderr);

        // Default cleanup removes the one-off container unless Remove is explicitly false.
        if (options?.Remove != false)
            await _containers.RemoveContainerAsync(client, containerId, true, cancellationToken);

        return containerId;
    }

    /// <summary>Removes containers of the selected services, optionally stopping them first.</summary>
    public async Task RemoveAsync(ComposeProjectContext context, ComposeRemoveOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (options?.Services is { Count: 0 }) return;

        // Filter by selected services; optionally stop first so removal does not hit running containers.
        var services = SelectExistingServices(context, options?.Services).ServiceNames;
        using var client = _clientFactory.CreateClient(context.SocketPath);
        if (options?.Stop == true)
            await _containers.StopContainersAsync(client, context.ProjectName, services, null, cancellationToken);
        await _containers.RemoveContainersAsync(client, context.ProjectName, services, options?.Force ?? false, options?.Volumes ?? false, cancellationToken);
    }

    /// <summary>Runs a command inside a running container of a service and returns its exit code and output.</summary>
    public async Task<ExecResult> ExecAsync(ComposeProjectContext context, string serviceName, ComposeExecOptions options, CancellationToken cancellationToken = default)
    {
        ValidateStrictProjectBeforeDocker(context);
        // Resolve the target running container (replica index honored).
        using var client = _clientFactory.CreateClient(context.SocketPath);
        var container = await _containers.FindRunningContainerAsync(client, context.ProjectName, serviceName, options.Index, cancellationToken);

        // Create the exec process with both output streams attached so they can be captured.
        var exec = await client.Exec.ExecCreateContainerAsync(container.ID, new ContainerExecCreateParameters
        {
            AttachStderr = true,
            AttachStdout = true,
            Cmd = options.Command.ToList(),
            User = options.User,
            Privileged = options.Privileged,
            WorkingDir = options.Workdir,
            Env = options.Env?.ToList()
        }, cancellationToken);

        if (options.Detach)
        {
            // Detached execs are fire-and-forget: no exit code is available, so 0 is reported immediately.
            _ = client.Exec.StartContainerExecAsync(exec.ID, cancellationToken);
            return new ExecResult { ExitCode = 0 };
        }

        // Attached execs drain the multiplexed stdout/stderr stream, then read the exit code from inspect.
        using var stream = await client.Exec.StartAndAttachContainerExecAsync(exec.ID, false, cancellationToken);
        var (stdout, stderr) = await stream.ReadOutputToEndAsync(cancellationToken);
        var inspect = await client.Exec.InspectContainerExecAsync(exec.ID, cancellationToken);
        return new ExecResult { ExitCode = (int)inspect.ExitCode, StandardOutput = stdout, StandardError = stderr };
    }

    /// <summary>Streams a running container's combined output to the console until the stream ends.</summary>
    public async Task AttachAsync(ComposeProjectContext context, string serviceName, ComposeAttachOptions? options = null, CancellationToken cancellationToken = default)
    {
        ValidateStrictProjectBeforeDocker(context);
        // Resolve the target running container, then open its multiplexed output stream.
        using var client = _clientFactory.CreateClient(context.SocketPath);
        var container = await _containers.FindRunningContainerAsync(client, context.ProjectName, serviceName, options?.Index, cancellationToken);

        using var stream = await client.Containers.AttachContainerAsync(container.ID, false,
            new ContainerAttachParameters { Stream = true, Stdout = options?.Stdout ?? true, Stderr = options?.Stderr ?? true, Stdin = options?.Stdin ?? false },
            cancellationToken);

        // Pump the stream to the console until EOF or cancellation.
        var buffer = new byte[8192];
        while (true)
        {
            var result = await stream.ReadOutputAsync(buffer, 0, buffer.Length, cancellationToken);
            if (result.EOF) break;
            if (result.Count > 0)
                Console.Write(Encoding.UTF8.GetString(buffer, 0, result.Count));
        }
    }

    /// <summary>
    /// Copies a file or directory between the host and a service container.
    /// </summary>
    /// <remarks>
    /// Uses the Docker Engine archive endpoints: <c>service:/path</c> forms name a container path,
    /// plain paths name a host path, and exactly one side must be a container path.
    /// </remarks>
    public async Task<CopyResult> CopyAsync(ComposeProjectContext context, ComposeCopyOptions options, CancellationToken cancellationToken = default)
    {
        // Exactly one side is a container path ("service:/path"); parse and validate both first.
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(options);
        var source = ContainerCopyPath.Parse(options.Source);
        var destination = ContainerCopyPath.Parse(options.Destination);
        if (source.IsContainer == destination.IsContainer)
            throw new ArgumentException("Exactly one copy path must use the 'service:/container/path' form.", nameof(options));

        ValidateStrictProjectBeforeDocker(context);
        using var client = _clientFactory.CreateClient(context.SocketPath);

        // Container → host: stream the container archive out and extract it to the host path.
        if (source.IsContainer)
        {
            var container = await _containers.FindContainerForArchiveAsync(
                client, context.ProjectName, source.Service!, options.Index, cancellationToken, options.All);
            var pathParameters = new GetArchiveFromContainerParameters { Path = source.Path! };
            var stat = await client.Containers.GetArchiveFromContainerAsync(
                container.ID,
                pathParameters,
                true,
                cancellationToken);
            var response = await client.Containers.GetArchiveFromContainerAsync(
                container.ID, pathParameters, false, cancellationToken);
            await using var archive = response.Stream;
            var bytesCopied = await ContainerArchive.ExtractToDirectoryAsync(
                archive, destination.Path!, cancellationToken);
            return new CopyResult
            {
                IsDirectory = (stat.Stat.Mode & ContainerArchive.DirectoryMode) == ContainerArchive.DirectoryMode,
                BytesCopied = bytesCopied,
                ExitCode = 0
            };
        }

        var sourcePath = Path.GetFullPath(source.Path!);
        if (!File.Exists(sourcePath) && !Directory.Exists(sourcePath))
            throw new FileNotFoundException("The local copy source does not exist.", sourcePath);

        await using var localArchive = await ContainerArchive.CreateFromPathAsync(sourcePath, cancellationToken);
        var bytes = ContainerArchive.GetContentLength(sourcePath);
        var targetContainers = await _containers.ListContainersForArchiveAsync(
            client, context.ProjectName, destination.Service!, cancellationToken, options.All);
        if (options.Index is { } index)
            targetContainers = [ContainerLifecycle.SelectContainerForArchive(targetContainers, destination.Service!, index)];
        else if (targetContainers.Count == 0)
            throw new InvalidOperationException($"No container found for service '{destination.Service}'.");

        foreach (var container in targetContainers)
        {
            localArchive.Position = 0;
            await client.Containers.ExtractArchiveToContainerAsync(
                container.ID,
                new ContainerPathStatParameters { Path = destination.Path!, AllowOverwriteDirWithFile = false },
                localArchive,
                cancellationToken);
        }
        return new CopyResult
        {
            IsDirectory = Directory.Exists(sourcePath),
            BytesCopied = checked(bytes * targetContainers.Count),
            ExitCode = 0
        };
    }

    /// <summary>Pauses the containers of the selected services.</summary>
    public async Task PauseAsync(ComposeProjectContext context, ComposePauseOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (options?.Services is { Count: 0 }) return;

        // Filter by selected services, then pause their containers.
        var services = SelectExistingServices(context, options?.Services).ServiceNames;
        using var client = _clientFactory.CreateClient(context.SocketPath);
        await _containers.PauseContainersAsync(client, context.ProjectName, services, cancellationToken);
    }

    /// <summary>Resumes paused containers of the selected services.</summary>
    public async Task UnPauseAsync(ComposeProjectContext context, ComposePauseOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (options?.Services is { Count: 0 }) return;

        // Filter by selected services, then resume their paused containers.
        var services = SelectExistingServices(context, options?.Services).ServiceNames;
        using var client = _clientFactory.CreateClient(context.SocketPath);
        await _containers.UnPauseContainersAsync(client, context.ProjectName, services, cancellationToken);
    }

    /// <summary>Lists the project's containers (including stopped ones by default) as status summaries.</summary>
    /// <remarks>
    /// Containers listed as exited or dead are inspected for their exit code. A container that
    /// disappears before inspection is omitted; other inspection errors are propagated.
    /// </remarks>
    public async Task<IReadOnlyList<ContainerSummary>> PsAsync(ComposeProjectContext context, ComposePsOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (options?.Services is { Count: 0 }) return [];

        // Filter by selected services; All defaults to true so stopped containers are included.
        var services = SelectExistingServices(context, options?.Services).ServiceNames?.ToHashSet(StringComparer.Ordinal);
        using var client = _clientFactory.CreateClient(context.SocketPath);
        var containers = await _containers.ListProjectContainersAsync(client, context.ProjectName, options?.All ?? true, cancellationToken);
        containers = FilterContainersByService(containers, services);

        // Project Docker list responses into status summaries.
        var result = new List<ContainerSummary>();
        foreach (var container in containers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var exitCode = 0;
            if (container.State is "exited" or "dead")
            {
                try
                {
                    var inspection = await client.Containers.InspectContainerAsync(container.ID, cancellationToken);
                    if (inspection.State is { Status: "exited" or "dead" } state)
                    {
                        // Windows exit codes can arrive as unsigned 32-bit values.
                        // Preserve those bits in the existing signed result without truncating a wider value.
                        exitCode = state.ExitCode > int.MaxValue
                            ? unchecked((int)checked((uint)state.ExitCode))
                            : checked((int)state.ExitCode);
                    }
                }
                catch (DockerContainerNotFoundException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    continue;
                }
            }

            var labels = container.Labels ?? new Dictionary<string, string>();
            labels.TryGetValue(ComposeConstants.ServiceLabel, out var serviceName);

            result.Add(new ContainerSummary
            {
                ID = container.ID,
                Name = container.Names?.FirstOrDefault()?.TrimStart('/') ?? container.ID[..12],
                Names = container.Names?.Select(n => n.TrimStart('/')).ToList() ?? [],
                Image = container.Image,
                Command = container.Command,
                Project = context.ProjectName,
                Service = serviceName ?? "",
                Created = new DateTimeOffset(container.Created).ToUnixTimeSeconds(),
                State = container.State,
                Status = container.Status,
                ExitCode = exitCode,
                Publishers = (container.Ports ?? []).Select(p => new PortPublisher
                {
                    TargetPort = p.PrivatePort,
                    PublishedPort = p.PublicPort,
                    Protocol = p.Type ?? "tcp",
                    HostIP = p.IP
                }).ToList(),
                Labels = labels is { } dict ? dict.ToDictionary(kv => kv.Key, kv => kv.Value) : new Dictionary<string, string>(),
                Networks = container.NetworkSettings?.Networks?.Keys.ToList() ?? []
            });
        }

        return result;
    }

    /// <summary>
    /// Lists known Compose stacks by finding containers that carry the project label on this daemon.
    /// </summary>
    /// <remarks>
    /// Only label-owned resources are considered; unlabeled containers are never reported. Status is
    /// <c>running</c> when all containers run, <c>exited</c> when all are exited or dead, <c>partial</c>
    /// when running and stopped containers are mixed, and <c>unknown</c> for unsupported or missing states.
    /// Without <see cref="ComposeListOptions.All"/>, Docker's default container listing determines which
    /// projects are included, so paused or restarting containers remain visible when Docker includes them.
    /// </remarks>
    public async Task<IReadOnlyList<Stack>> ListAsync(ComposeListOptions? options = null, CancellationToken cancellationToken = default)
    {
        // Read stopped containers too so a project with running and stopped services is not mislabeled.
        using var client = _clientFactory.CreateClient();
        var containers = await client.Containers.ListContainersAsync(new ContainersListParameters
        {
            All = true,
            Filters = new Dictionary<string, IDictionary<string, bool>>
            {
                ["label"] = new Dictionary<string, bool> { [$"{ComposeConstants.ProjectLabel}"] = true }
            }
        }, cancellationToken);

        var visibleProjects = options?.All == true
            ? null
            : (await client.Containers.ListContainersAsync(new ContainersListParameters
            {
                All = false,
                Filters = new Dictionary<string, IDictionary<string, bool>>
                {
                    ["label"] = new Dictionary<string, bool> { [$"{ComposeConstants.ProjectLabel}"] = true }
                }
            }, cancellationToken))
            .Where(container => container.Labels?.TryGetValue(ComposeConstants.ProjectLabel, out _) == true)
            .Select(container => container.Labels![ComposeConstants.ProjectLabel])
            .ToHashSet(StringComparer.Ordinal);

        return containers
            .Where(container => container.Labels?.TryGetValue(ComposeConstants.ProjectLabel, out _) == true)
            .GroupBy(container => container.Labels![ComposeConstants.ProjectLabel], StringComparer.Ordinal)
            .Where(group => visibleProjects is null || visibleProjects.Contains(group.Key))
            .Select(group => new Stack
            {
                ID = group.Key,
                Name = group.Key,
                Status = StackStatus.FromContainerStates(group.Select(container => container.State)),
                ConfigFiles = ""
            })
            .ToList();
    }

    /// <summary>Returns the process listings of the project's running service containers.</summary>
    /// <remarks>
    /// Uses the Docker Engine process-list API. Non-running containers are omitted because the
    /// engine cannot report processes for them. An empty <c>Services</c> list selects no
    /// services and returns an empty listing; <c>null</c> selects every project service.
    /// </remarks>
    public async Task<IReadOnlyList<ContainerProcSummary>> TopAsync(ComposeProjectContext context, ComposeTopOptions? options = null, CancellationToken cancellationToken = default)
    {
        // An explicit empty selection is a no-op, not "every service".
        if (options?.Services is { Count: 0 })
            return [];

        // Select services first so the listing stays inside the project's selected services.
        var services = SelectExistingServices(context, options?.Services).ServiceNames?.ToHashSet(StringComparer.Ordinal);
        using var client = _clientFactory.CreateClient(context.SocketPath);
        return await _processes.ListProcessesAsync(client, context.ProjectName, services, cancellationToken);
    }

    /// <summary>Lists the images used by the project's containers.</summary>
    public async Task<IReadOnlyList<ImageSummary>> ImagesAsync(ComposeProjectContext context, ComposeImagesOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (options?.Services is { Count: 0 }) return [];

        // Filter by selected services, then collect the images their containers use.
        var services = SelectExistingServices(context, options?.Services).ServiceNames;
        using var client = _clientFactory.CreateClient(context.SocketPath);
        return await _images.ListImagesAsync(client, context.ProjectName, services, cancellationToken);
    }

    /// <summary>Resolves the host address and port published for a container port of a running service.</summary>
    public async Task<(string Host, int Port)> PortAsync(ComposeProjectContext context, string serviceName, int containerPort, ComposePortOptions? options = null, CancellationToken cancellationToken = default)
    {
        ValidateStrictProjectBeforeDocker(context);
        // Resolve the running container, then inspect its published port bindings.
        using var client = _clientFactory.CreateClient(context.SocketPath);
        var container = await _containers.FindRunningContainerAsync(client, context.ProjectName, serviceName, options?.Index, cancellationToken);

        // Match bindings by "port/protocol" (tcp when no protocol is given).
        var inspect = await client.Containers.InspectContainerAsync(container.ID, cancellationToken);
        var ports = inspect.NetworkSettings?.Ports ?? new Dictionary<string, IList<PortBinding>>();
        var key = $"{containerPort}/{options?.Protocol ?? "tcp"}";

        if (ports.TryGetValue(key, out var bindings) && bindings is { Count: > 0 })
            return (bindings[0].HostIP ?? "0.0.0.0", int.Parse(bindings[0].HostPort));

        throw new InvalidOperationException($"Port {containerPort}/{options?.Protocol ?? "tcp"} is not published for service '{serviceName}'.");
    }

    /// <summary>Streams or prints logs of the selected services' containers.</summary>
    public async Task LogsAsync(ComposeProjectContext context, ComposeLogsOptions? options = null, ILogConsumer? consumer = null, CancellationToken cancellationToken = default)
    {
        if (options?.Services is { Count: 0 }) return;

        // Resolve existing services first so logs only cover selected containers.
        var effectiveOptions = (options ?? new ComposeLogsOptions()) with
        {
            Services = SelectExistingServices(context, options?.Services).ServiceNames
        };
        // LogStreamer follows the live stream when requested, otherwise dumps the retained log buffer.
        using var client = _clientFactory.CreateClient(context.SocketPath);
        await _logs.LogsAsync(client, context.ProjectName, effectiveOptions, consumer, cancellationToken);
    }

    /// <summary>Streams Docker Engine events for the project's resources as compose events.</summary>
    /// <remarks>
    /// Subscribes to container, network, and volume Docker events and keeps only those owned by
    /// the project. Network and volume events are matched by exact Compose resource name within
    /// the matching resource type (Docker allows a network and a volume to share a name).
    /// Service-labeled events honor the profile-selected service set. Events without a service
    /// label are reported with a null <c>Service</c> and are excluded whenever
    /// <see cref="ComposeEventsOptions.Services"/> is a non-null list. An empty
    /// <c>Services</c> list yields an empty stream; <c>null</c> selects every project service
    /// and keeps project-level events. <see cref="ComposeEventsOptions.OnSubscribed"/> fires once
    /// the subscription has been issued.
    /// </remarks>
    public async IAsyncEnumerable<ComposeEvent> EventsAsync(ComposeProjectContext context, ComposeEventsOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // An explicit empty selection is a no-op, not "every service".
        if (options?.Services is { Count: 0 })
            yield break;

        // Profile/explicit selection always filters service-labeled events. Project-level events
        // (network, volume) stay visible only when Services is null (select-all).
        var selection = SelectExistingServices(context, options?.Services);
        IReadOnlySet<string>? services = selection.ServiceNames?.ToHashSet(StringComparer.Ordinal);
        var keepProjectLevelEvents = options?.Services is null;
        using var client = _clientFactory.CreateClient(context.SocketPath);
        var resources = await CollectProjectResourceNamesAsync(client, context, cancellationToken);
        await foreach (var composeEvent in _events.StreamEventsAsync(
            client, context.ProjectName, resources, services, keepProjectLevelEvents,
            options?.OnSubscribed, cancellationToken))
            yield return composeEvent;
    }

    // Exact network/volume names this project owns, kept separate per type: Docker allows a
    // network and a volume to share a name, so a combined set would leak across types.
    private async Task<ProjectResourceNames> CollectProjectResourceNamesAsync(
        DockerClient client, ComposeProjectContext context, CancellationToken cancellationToken)
    {
        var networks = new HashSet<string>(StringComparer.Ordinal);
        var volumes = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var project = LoadProjectInternal(context);
            var declaredNetworks = project.Networks.Count > 0 ? project.Networks : (IReadOnlyList<string>)["default"];
            foreach (var network in declaredNetworks)
                networks.Add(NetworkManager.GetNetworkName(context.ProjectName, network));
            foreach (var volume in NetworkManager.ProjectVolumes(project, project.Services))
                volumes.Add(NetworkManager.GetVolumeName(context.ProjectName, volume.Name));
        }
        catch (FileNotFoundException) when (context.Profiles is not { Count: > 0 })
        {
            // Label-only mode: resources already on the daemon supply the names.
        }

        var existingNetworks = await client.Networks.ListNetworksAsync(new NetworksListParameters
        {
            Filters = LabelHelper.ProjectLabelFilter(context.ProjectName)
        }, cancellationToken);
        foreach (var network in existingNetworks)
        {
            if (!string.IsNullOrEmpty(network.Name))
                networks.Add(network.Name);
        }

        var existingVolumes = await client.Volumes.ListAsync(new VolumesListParameters
        {
            Filters = LabelHelper.ProjectLabelFilter(context.ProjectName)
        }, cancellationToken);
        foreach (var volume in existingVolumes.Volumes ?? [])
        {
            if (!string.IsNullOrEmpty(volume.Name))
                volumes.Add(volume.Name);
        }

        return new ProjectResourceNames(networks, volumes);
    }

    /// <summary>Adjusts the replica count of the given services and reports desired versus running containers.</summary>
    /// <remarks>A published range for one target port is rejected before resource creation on Windows daemons.</remarks>
    public async Task<IReadOnlyList<ServiceStatus>> ScaleAsync(ComposeProjectContext context, ComposeScaleOptions options, CancellationToken cancellationToken = default)
    {
        // Load project -> open client -> ensure infrastructure so new replicas can attach.
        var project = LoadProjectInternal(context);
        using var client = _clientFactory.CreateClient(context.SocketPath);
        await ValidatePublishedPortRangesAsync(client, project, options.Services.Keys, cancellationToken);
        await _networks.EnsureProjectInfrastructureAsync(client, context.ProjectName, project,
            project.Services.Where(service => options.Services.ContainsKey(service.Name)), cancellationToken);

        // For each requested service, reconcile toward the new replica count and report desired vs running.
        var result = new List<ServiceStatus>();
        foreach (var (serviceName, replicas) in options.Services)
        {
            var service = ProfileServiceSelector.Select(project, context.Profiles, [serviceName]).SingleOrDefault()
                ?? throw new InvalidOperationException($"Service '{serviceName}' not found.");

            // Reconcile creates missing replicas and removes surplus ones (replica diffing lives in the lifecycle helper).
            await foreach (var _ in _containers.ReconcileServiceAsync(
                client, context.ProjectName, project, service, replicas, false, context.RegistryAuth, cancellationToken)) { }

            var containers = await _containers.ListServiceContainersAsync(client, context.ProjectName, serviceName, true, cancellationToken);
            var running = containers.Count(c => string.Equals(c.State, "running", StringComparison.OrdinalIgnoreCase));
            result.Add(new ServiceStatus { ServiceName = serviceName, Desired = replicas, Running = running });
        }

        return result;
    }

    /// <summary>Waits for the selected services' containers to exit and returns their exit codes.</summary>
    public async Task<WaitResult> WaitAsync(ComposeProjectContext context, ComposeWaitOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (options?.Services is { Count: 0 }) return new WaitResult();

        // Only running containers of the selected services are awaited.
        var services = SelectExistingServices(context, options?.Services).ServiceNames?.ToHashSet(StringComparer.Ordinal);
        using var client = _clientFactory.CreateClient(context.SocketPath);
        var containers = await _containers.ListProjectContainersAsync(client, context.ProjectName, false, cancellationToken);
        containers = FilterContainersByService(containers, services);

        return await WaitResultCollector.CollectAsync(containers.Select(container => container.ID), async containerId =>
        {
            try
            {
                var result = await client.Containers.WaitContainerAsync(containerId, cancellationToken);
                return (int)result.StatusCode;
            }
            catch (DockerApiException) { return -1; }
        });
    }

    /// <summary>Observes selected service build contexts and reports file changes.</summary>
    /// <remarks>
    /// Reports one first change per service with an explicit build context, then completes.
    /// Set <see cref="ComposeWatchOptions.Continuous"/> to include implicit contexts and report
    /// changed entries until cancellation or disposal. Both modes observe shared contexts concurrently
    /// without starting services, rebuilding, synchronizing, or pruning.
    /// </remarks>
    public async IAsyncEnumerable<WatchEvent> WatchAsync(ComposeProjectContext context, ComposeWatchOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        if (options?.Prune == true)
            throw new NotSupportedException("Pruning build artifacts is not supported by WatchAsync.");
        var project = LoadProjectInternal(context);
        var continuous = options?.Continuous == true;
        var registrations = SelectConfigurationServices(project, context.Profiles, options?.Services)
            .Where(service => service.Build is not null && (continuous || service.Build.Context is not null))
            .Select(service => new BuildContextWatcher.Registration(service.Name,
                Path.Combine(project.WorkingDirectory,
                    service.Build!.Context ?? service.Build.ContextDirectory ?? ".")))
            .ToList();
        await foreach (var change in BuildContextWatcher.ObserveAsync(registrations, continuous, cancellationToken: cancellationToken))
            yield return change;
    }

    /// <inheritdoc />
    public async Task ExportAsync(ComposeProjectContext context, ComposeExportOptions options, CancellationToken cancellationToken = default)
    {
        // Validate inputs, then resolve the target container and stream its filesystem to the output file.
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Service);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.OutputPath);

        ValidateStrictProjectBeforeDocker(context);
        using var client = _clientFactory.CreateClient(context.SocketPath);
        var container = await _containers.FindContainerForArchiveAsync(
            client, context.ProjectName, options.Service, options.Index, cancellationToken);
        var outputPath = Path.GetFullPath(options.OutputPath);
        var outputDirectory = Path.GetDirectoryName(outputPath);
        if (string.IsNullOrEmpty(outputDirectory))
            throw new ArgumentException("The output path must include a parent directory.", nameof(options));
        Directory.CreateDirectory(outputDirectory);

        var archive = await client.Containers.ExportContainerAsync(container.ID, cancellationToken);
        await ContainerExport.WriteAsync(archive, outputPath, cancellationToken);
    }

    /// <summary>Creates an image from a service container and returns the resulting image reference.</summary>
    /// <remarks>
    /// Uses the Docker Engine commit endpoint. Honors author, message, Dockerfile-style changes,
    /// pause, and replica selection via <c>Index</c> rather than assuming the replica-1 container name.
    /// </remarks>
    public async Task<string> CommitAsync(ComposeProjectContext context, ComposeCommitOptions options, CancellationToken cancellationToken = default)
    {
        // Validate before connecting, then resolve the target container and commit it through Docker Engine.
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Service);

        var reference = options.Reference ?? $"{context.ProjectName}-{options.Service}:latest";
        var parameters = ImageCommitParametersFactory.Create(reference, options);

        ValidateStrictProjectBeforeDocker(context);
        using var client = _clientFactory.CreateClient(context.SocketPath);
        var container = await _containers.FindContainerForArchiveAsync(
            client, context.ProjectName, options.Service, options.Index, cancellationToken);
        parameters.ContainerID = container.ID;

        await client.Images.CommitContainerChangesAsync(parameters, cancellationToken);
        return reference;
    }

    /// <summary>Renders the project's services and depends_on edges as a Graphviz digraph.</summary>
    public Task<string> VizAsync(ComposeProjectContext context, CancellationToken cancellationToken = default)
    {
        // Load project, then render profile-selected services and depends_on edges as digraph text.
        var project = LoadProjectInternal(context);
        var sb = new StringBuilder();
        sb.AppendLine($"digraph {context.ProjectName} {{");
        sb.AppendLine("  rankdir=LR;");
        foreach (var service in ProfileServiceSelector.Select(project, context.Profiles))
        {
            sb.AppendLine($"  \"{service.Name}\" [label=\"{service.Name}\\n{service.Image ?? "build"}\"];");
            // One edge per depends_on entry.
            foreach (var dep in service.DependsOn)
                sb.AppendLine($"  \"{service.Name}\" -> \"{dep}\";");
        }
        sb.AppendLine("}");
        return Task.FromResult(sb.ToString());
    }

    /// <summary>Returns a project summary, with normalized YAML only on explicit request.</summary>
    /// <remarks>
    /// <see cref="ComposeGenerateOptions.IncludeRenderedYaml"/> includes a snapshot with resolved service
    /// environment values and volume options. Unmodeled source fields cannot be reconstructed.
    /// Does not inspect Docker resources or write files.
    /// </remarks>
    public Task<ComposeProjectConfig> GenerateAsync(ComposeProjectContext context, ComposeGenerateOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        var render = options?.IncludeRenderedYaml == true;
        // Summary-only callers historically supplied Containers without a Docker lookup.
        if (render && options?.Containers is { Count: > 0 })
            throw new NotSupportedException("GenerateAsync renders loaded services and cannot inspect container names or IDs. Use Services to select service names.");
        if (options?.ProjectName is { } projectName)
            ArgumentException.ThrowIfNullOrWhiteSpace(projectName);
        var project = LoadProjectInternal(context);
        var services = SelectConfigurationServices(project, context.Profiles, options?.Services);
        var name = options?.ProjectName ?? context.ProjectName;
        var yaml = render ? ComposeConfigRenderer.Render(project, services, name, cancellationToken) : null;
        return Task.FromResult(new ComposeProjectConfig
        {
            Name = name,
            WorkingDirectory = render ? project.WorkingDirectory : context.WorkingDirectory,
            ConfigFiles = [project.ComposeFilePath],
            Services = services.Select(service => service.Name).ToList(),
            Networks = project.Networks.ToList(),
            Volumes = project.Volumes.ToList(),
            Secrets = project.Secrets.ToList(),
            Configs = project.Configs.ToList(),
            Diagnostics = ToApiDiagnostics(project),
            RenderedYaml = yaml
        });
    }

    private static IReadOnlyList<ServiceDefinition> SelectConfigurationServices(
        ComposeProject project, IReadOnlyList<string>? profiles, IReadOnlyList<string>? services)
    {
        if (services is null)
            return ProfileServiceSelector.Select(project, profiles);
        var knownNames = project.Services.Select(service => service.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var name in services)
        {
            if (!knownNames.Contains(name))
                throw new ArgumentException($"Unknown service '{name}' in the loaded project.", nameof(services));
        }
        return services.Count == 0 ? [] : ProfileServiceSelector.Select(project, profiles, services);
    }

    /// <summary>Lists the project-labeled volumes on the daemon.</summary>
    public async Task<IReadOnlyList<VolumesSummary>> VolumesAsync(ComposeProjectContext context, ComposeVolumesOptions? options = null, CancellationToken cancellationToken = default)
    {
        ValidateStrictProjectBeforeDocker(context);
        // List only volumes owned by this project's label, then map to summaries.
        using var client = _clientFactory.CreateClient(context.SocketPath);
        var volumes = await client.Volumes.ListAsync(new VolumesListParameters
        {
            Filters = LabelHelper.ProjectLabelFilter(context.ProjectName)
        }, cancellationToken);

        return (volumes.Volumes ?? []).Select(v => new VolumesSummary
        {
            Name = v.Name,
            Driver = v.Driver,
            Mountpoint = v.Mountpoint,
            Labels = v.Labels is { } dict ? dict.ToDictionary(kv => kv.Key, kv => kv.Value) : new Dictionary<string, string>(),
            Scope = v.Scope,
            Options = v.Options is { } opts ? opts.ToDictionary(kv => kv.Key, kv => kv.Value) : null,
            CreatedAt = v.CreatedAt
        }).ToList();
    }

    /// <summary>Loads the project and returns its configuration with services filtered by the active profiles.</summary>
    /// <remarks>The result includes value-free diagnostics for unknown, unsupported, or partially applied non-default fields.</remarks>
    public ComposeProjectConfig LoadProject(ComposeProjectContext context)
    {
        // Load from disk, then project only the profile-selected services plus top-level resource lists.
        var project = LoadProjectInternal(context);
        return new ComposeProjectConfig
        {
            Name = context.ProjectName,
            WorkingDirectory = context.WorkingDirectory,
            ConfigFiles = [project.ComposeFilePath],
            Services = ProfileServiceSelector.Select(project, context.Profiles).Select(service => service.Name).ToList(),
            Networks = project.Networks.ToList(),
            Volumes = project.Volumes.ToList(),
            Secrets = project.Secrets.ToList(),
            Configs = project.Configs.ToList(),
            Diagnostics = ToApiDiagnostics(project)
        };
    }

    /// <summary>
    /// Tags every selected service image into <paramref name="repository"/> as <c>repository:serviceName</c>
    /// and pushes each tagged image, reporting per-service tag and push outcomes.
    /// </summary>
    /// <remarks>
    /// Uses <see cref="ComposeProjectContext.RegistryAuth"/> for registry authentication. Tag and push
    /// outcomes are collected for every selected service instead of aborting on the first failure;
    /// cancellation still aborts the operation. <c>ResolveImageDigests</c>, <c>WithEnvironment</c>,
    /// <c>OcIVersion</c>, and <c>InsecureRegistry</c> are not applied.
    /// </remarks>
    public async Task<IReadOnlyList<PublishResult>> PublishAsync(ComposeProjectContext context, string repository, ComposePublishOptions? options = null, CancellationToken cancellationToken = default)
    {
        // Validate before connecting, then load project -> open client -> profile-filter services.
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(repository);

        var project = LoadProjectInternal(context);
        using var client = _clientFactory.CreateClient(context.SocketPath);
        var results = new List<PublishResult>();

        // Every selected service gets an outcome, including services without a concrete image.
        foreach (var service in ProfileServiceSelector.Select(project, context.Profiles))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (service.Image is null)
            {
                results.Add(new PublishResult
                {
                    Service = service.Name,
                    Error = "Service does not define an image reference."
                });
                continue;
            }

            var taggedImage = $"{repository}:{service.Name}";
            try
            {
                await client.Images.TagImageAsync(service.Image, new ImageTagParameters
                {
                    RepositoryName = repository,
                    Tag = service.Name
                }, cancellationToken);
            }
            catch (DockerApiException ex)
            {
                results.Add(new PublishResult
                {
                    Service = service.Name,
                    SourceImage = service.Image,
                    TaggedImage = taggedImage,
                    Error = $"Tag failed: {ex.Message}"
                });
                continue;
            }

            try
            {
                // Registry credentials come from the project context; missing auth is an anonymous push.
                await _images.PushImageAsync(client, context.RegistryAuth, taggedImage, cancellationToken);
                results.Add(new PublishResult
                {
                    Service = service.Name,
                    SourceImage = service.Image,
                    TaggedImage = taggedImage,
                    Tagged = true,
                    Pushed = true
                });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ImageManager.IsPushFailure(ex))
            {
                results.Add(new PublishResult
                {
                    Service = service.Name,
                    SourceImage = service.Image,
                    TaggedImage = taggedImage,
                    Tagged = true,
                    Error = $"Push failed: {ex.Message}"
                });
            }
        }

        return results;
    }

    private ComposeProject LoadProjectInternal(ComposeProjectContext context)
    {
        // Single entry point for Compose file loading; all public methods funnel through here.
        var project = _loader.Load(context.WorkingDirectory, context.ComposeFileName);
        if (context.ValidationMode == ComposeValidationMode.Strict && project.Diagnostics.Count > 0)
        {
            var diagnostic = project.Diagnostics[0];
            throw new ComposeValidationException(
                diagnostic.SourceFile,
                diagnostic.PropertyPath,
                $"{diagnostic.Code}: {diagnostic.Message}",
                diagnostic.ServiceName);
        }

        return project;
    }

    private void ValidateStrictProjectBeforeDocker(ComposeProjectContext context)
    {
        if (context.ValidationMode == ComposeValidationMode.Strict)
            _ = LoadProjectInternal(context);
    }

    private static async Task ValidatePublishedPortRangesAsync(
        DockerClient client, ComposeProject project, IEnumerable<string> services, CancellationToken cancellationToken)
    {
        var selected = services.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var diagnostic = project.PublishedPortRanges.FirstOrDefault(item =>
            item.ServiceName is not null && selected.Contains(item.ServiceName));
        if (diagnostic is null) return;
        var info = await client.System.GetSystemInfoAsync(cancellationToken);
        if (string.Equals(info.OSType, "windows", StringComparison.OrdinalIgnoreCase))
            throw new ComposeValidationException(diagnostic.SourceFile, diagnostic.PropertyPath,
                $"{diagnostic.Code}: {diagnostic.Message}", diagnostic.ServiceName);
    }

    private static IReadOnlyList<ComposeDiagnostic> ToApiDiagnostics(ComposeProject project)
        => project.Diagnostics.Select(diagnostic => new ComposeDiagnostic
        {
            SourceFile = diagnostic.SourceFile,
            PropertyPath = diagnostic.PropertyPath,
            ServiceName = diagnostic.ServiceName,
            Code = diagnostic.Code,
            Message = diagnostic.Message
        }).ToList();

    // A missing Compose file (without active profiles) falls back to label-only selection so
    // existing containers can still be listed, stopped, or removed without project source on disk.
    private ExistingServiceSelection SelectExistingServices(
        ComposeProjectContext context,
        IReadOnlyList<string>? explicitServices)
    {
        // Try to load the project; the catch below handles the no-Compose-file case.
        ComposeProject project;
        try
        {
            project = LoadProjectInternal(context);
        }
        catch (FileNotFoundException) when (context.Profiles is not { Count: > 0 })
        {
            return explicitServices is not null
                ? new ExistingServiceSelection(explicitServices.ToList(), IncludesAllDefinedServices: false)
                : new ExistingServiceSelection(ServiceNames: null, IncludesAllDefinedServices: true);
        }

        // Profile-filter the definitions, and flag "all defined services" only when nothing was
        // explicitly requested and the selection covers every service in the file.
        var selected = ProfileServiceSelector.Select(project, context.Profiles, explicitServices);
        return new ExistingServiceSelection(
            selected.Select(service => service.Name).ToList(),
            explicitServices is null && selected.Count == project.Services.Count, project);
    }

    // Matching goes through the service label, never container names, so foreign containers are excluded.
    private static IReadOnlyList<ContainerListResponse> FilterContainersByService(
        IReadOnlyList<ContainerListResponse> containers,
        IReadOnlySet<string>? services)
    {
        if (services is null)
            return containers;

        return containers.Where(container =>
        {
            var labels = container.Labels ?? new Dictionary<string, string>();
            return labels.TryGetValue(ComposeConstants.ServiceLabel, out var service) &&
                   service is not null &&
                   services.Contains(service);
        }).ToList();
    }

    // A null service list preserves label-only behavior when no Compose file exists.
    // An empty list is a verified profile selection that must remain a no-op.
    private sealed record ExistingServiceSelection(
        IReadOnlyList<string>? ServiceNames,
        bool IncludesAllDefinedServices,
        ComposeProject? Project = null);

    private static TimeSpan? GetDependencyWaitTimeout(int? timeoutSeconds)
    {
        if (timeoutSeconds is null)
            return null;
        if (timeoutSeconds <= 0 || timeoutSeconds > (uint.MaxValue - 1) / 1000)
            throw new ArgumentOutOfRangeException(nameof(timeoutSeconds), "Dependency wait timeout must be between 1 and 4294967 seconds.");
        return TimeSpan.FromSeconds(timeoutSeconds.Value);
    }

    private async Task WaitForDependenciesAsync(
        DockerClient client,
        string projectName,
        ServiceDefinition service,
        IReadOnlyDictionary<string, ServiceDefinition> servicesByName,
        bool targeted,
        TimeSpan? timeout,
        ILogConsumer? consumer,
        CancellationToken cancellationToken)
    {
        foreach (var name in service.DependsOn)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var options = service.DependencyOptions.GetValueOrDefault(name);
            if (!servicesByName.TryGetValue(name, out var dependency))
            {
                // Explicit selections intentionally exclude these edges. For a full
                // project the planner has already rejected missing required services.
                if (!targeted)
                    Warn($"Service '{service.Name}' skipped optional dependency '{name}' (missing or inactive).");
                continue;
            }

            await DependencyReadiness.WaitAsync(service.Name, dependency.Name, options,
                token => _containers.ListServiceContainersAsync(client, projectName, dependency.Name, true, token),
                (id, token) => client.Containers.InspectContainerAsync(id, token),
                timeout, Warn, cancellationToken);
        }

        void Warn(string message)
        {
            if (consumer is not null) consumer.OnStatus(service.Name, message);
            else System.Diagnostics.Trace.TraceWarning(message);
        }
    }

    // Docker's build API streams progress but does not fail the call on a build error, so the first
    // error message is captured here and rethrown after the stream completes.
    private sealed class BuildProgress(string serviceName, ILogConsumer? consumer) : IProgress<JSONMessage>
    {
        private string? _error;

        public void Report(JSONMessage value)
        {
            // Capture the first build error message; forward every progress line to the consumer.
            var message = value.ErrorMessage ?? value.Error?.Message ?? value.Stream ?? value.ProgressMessage ?? value.Status;
            if (!string.IsNullOrWhiteSpace(value.ErrorMessage ?? value.Error?.Message))
                Interlocked.CompareExchange(ref _error, message, null);

            if (!string.IsNullOrWhiteSpace(message))
                consumer?.OnStatus(serviceName, message.TrimEnd());
        }

        public void ThrowIfFailed()
        {
            // Rethrow after the stream completes, since the build call itself does not fail on build errors.
            var error = Volatile.Read(ref _error);
            if (error is not null)
                throw new InvalidOperationException($"Docker build for service '{serviceName}' failed: {error}");
        }
    }
}
// ReSharper restore MethodHasAsyncOverload
