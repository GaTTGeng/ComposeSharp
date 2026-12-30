// Rider inspection rationale: This public member is part of a package contract and is intended for downstream callers.
// ReSharper disable UnusedMember.Global
// Rider inspection rationale: This interface member is part of the public service contract for downstream callers.
// ReSharper disable UnusedMemberInSuper.Global
// Rider inspection rationale: The return value is part of the public service contract and is consumed by downstream callers.
// ReSharper disable UnusedMethodReturnValue.Global
// Rider inspection rationale: This parameter is part of a public interface contract and is consumed by implementations or callers outside this solution.
// ReSharper disable UnusedParameter.Global
namespace ComposeSharp.Api;

/// <summary>
/// In-process operations over a Compose-shaped project and its Docker Engine resources.
/// This is not a <c>docker compose</c> process wrapper and does not claim full CLI compatibility;
/// every method is scoped to resources labeled with the project name from <see cref="ComposeProjectContext"/>.
/// </summary>
public interface IComposeService
{
    /// <summary>Builds images for services that define a <c>build</c> section.</summary>
    /// <remarks>
    /// Builds run through the Docker Engine image-build API using a generated build-context archive.
    /// Only services with build definitions are built; services without one are skipped.
    /// </remarks>
    Task BuildAsync(ComposeProjectContext context, ComposeBuildOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Creates (or reconciles) and starts the project's services, including networks and volumes.</summary>
    /// <remarks>
    /// Orders and waits only for dependencies within the selection. An explicit list never adds
    /// other services; null selects all active services and an empty list does nothing.
    /// Short syntax waits for running replicas
    /// or healthy replicas when an effective Docker health check exists, including one from the image.
    /// Long syntax requires all regular replicas to be running (<c>service_started</c>, the default),
    /// healthy (<c>service_healthy</c>) or exited with code zero (<c>service_completed_successfully</c>).
    /// With a Compose file, explicit names match exactly. A case-only mismatch selects nothing
    /// for that name; unknown targets and cycles within the selection fail before resource creation.
    /// Full-project startup also rejects missing or inactive required dependencies.
    /// Optional dependency unavailability or timeout produces a warning instead of blocking startup.
    /// Cancellation and unexpected Docker errors still propagate.
    /// External volumes are inspected before provisioning and again before container creation.
    /// Their owner must keep them present: Docker cannot check and attach atomically.
    /// Explicit <c>Scale</c> counts take precedence over <c>deploy.replicas</c>.
    /// A published range for one target port is rejected before resource creation on Windows daemons.
    /// </remarks>
    Task UpAsync(ComposeProjectContext context, ComposeUpOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Stops and removes the project's containers, and its networks when the whole project is taken down.</summary>
    /// <remarks>With a Compose file, teardown reverses dependency order without expanding the selection
    /// and retains declared external volumes. An empty service list selects nothing.</remarks>
    Task DownAsync(ComposeProjectContext context, ComposeDownOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Creates containers (and required infrastructure) for the project's services in dependency order.</summary>
    /// <remarks>Creates and starts services using the selection rules, dependency conditions and external volume checks of <see cref="UpAsync"/>.
    /// A published range for one target port is rejected before resource creation on Windows daemons.</remarks>
    Task CreateAsync(ComposeProjectContext context, ComposeCreateOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Starts already-created containers of the project's services in dependency order.</summary>
    /// <remarks>With a Compose file, applies the same selection rules and dependency conditions as <see cref="UpAsync"/>.
    /// If the file is missing and no profiles are active, names pass unchanged to Docker service-label filters.</remarks>
    Task StartAsync(ComposeProjectContext context, ComposeStartOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Stops running containers of the project's services.</summary>
    Task StopAsync(ComposeProjectContext context, ComposeStopOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Restarts containers of the project's services.</summary>
    /// <remarks>With a Compose file, a successful explicit restart propagates to running dependents
    /// with a <c>restart: true</c> dependency unless <see cref="ComposeRestartOptions.NoDeps"/> is set.
    /// Does not wait for readiness or respond to Docker runtime restarts.</remarks>
    Task RestartAsync(ComposeProjectContext context, ComposeRestartOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Pulls the images referenced by the project's services.</summary>
    Task PullAsync(ComposeProjectContext context, ComposePullOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Pushes built images of the project's services to their registries.</summary>
    Task PushAsync(ComposeProjectContext context, ComposePushOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Sends a signal (default <c>SIGKILL</c>) to the project's containers.</summary>
    Task KillAsync(ComposeProjectContext context, ComposeKillOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Runs a one-off container for a service and returns its container ID.</summary>
    /// <remarks>The one-off container carries the project's ownership labels.
    /// External volumes require the same checks as <see cref="UpAsync"/>. A published range for one target port is rejected before resource creation on Windows daemons.</remarks>
    Task<string> RunAsync(ComposeProjectContext context, string serviceName, ComposeRunOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Removes containers of the project's services.</summary>
    Task RemoveAsync(ComposeProjectContext context, ComposeRemoveOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Executes a command inside a service container and captures its output and exit code.</summary>
    Task<ExecResult> ExecAsync(ComposeProjectContext context, string serviceName, ComposeExecOptions options, CancellationToken cancellationToken = default);

    /// <summary>Streams a service container's output until the stream ends or cancellation is requested.</summary>
    Task AttachAsync(ComposeProjectContext context, string serviceName, ComposeAttachOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Copies files between the host and a service container.</summary>
    /// <remarks>
    /// Uses the Docker Engine archive endpoints. Exactly one side of the copy must use the
    /// <c>service:/container/path</c> form; the other side is a host path. Byte counts are reported
    /// in <see cref="CopyResult.BytesCopied"/>.
    /// </remarks>
    Task<CopyResult> CopyAsync(ComposeProjectContext context, ComposeCopyOptions options, CancellationToken cancellationToken = default);

    /// <summary>Pauses (freezes) containers of the project's services.</summary>
    Task PauseAsync(ComposeProjectContext context, ComposePauseOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Unpauses previously paused containers of the project's services.</summary>
    Task UnPauseAsync(ComposeProjectContext context, ComposePauseOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Lists the project's containers with their state, ports, and labels.</summary>
    /// <remarks>
    /// Containers listed as exited or dead are inspected for their exit code. A container that
    /// disappears before inspection is omitted; other inspection errors are propagated.
    /// </remarks>
    Task<IReadOnlyList<ContainerSummary>> PsAsync(ComposeProjectContext context, ComposePsOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Lists Compose projects and derives their aggregate status from project-labeled containers.</summary>
    /// <remarks>By default, Docker's non-<c>All</c> container listing determines project inclusion, so paused or restarting containers remain visible when Docker includes them. Set <see cref="ComposeListOptions.All"/> to include projects with containers excluded by that listing.</remarks>
    Task<IReadOnlyList<Stack>> ListAsync(ComposeListOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Lists running processes inside the project's running service containers.</summary>
    /// <remarks>
    /// Uses the Docker Engine process-list API and returns one <see cref="ContainerProcSummary"/>
    /// per running container of the selected services. Non-running containers are omitted.
    /// An empty <c>Services</c> list selects no services and returns an empty listing;
    /// <c>null</c> selects every project service.
    /// </remarks>
    Task<IReadOnlyList<ContainerProcSummary>> TopAsync(ComposeProjectContext context, ComposeTopOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Lists images used by the project's services.</summary>
    Task<IReadOnlyList<ImageSummary>> ImagesAsync(ComposeProjectContext context, ComposeImagesOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Resolves the host address and published port for a container port of a service.</summary>
    /// <remarks>Returns the first binding for the selected protocol on the selected running container, including a port dynamically assigned by Docker. A container-only declaration has no host binding.</remarks>
    /// <exception cref="InvalidOperationException">The selected port is not published.</exception>
    Task<(string Host, int Port)> PortAsync(ComposeProjectContext context, string serviceName, int containerPort, ComposePortOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Streams project container logs to an <see cref="ILogConsumer"/>, or writes combined text to the console when none is supplied.</summary>
    /// <remarks>Without Follow, console snapshots group stdout before stderr. With Follow, the console prints completed lines as they arrive. Callback lines retain stream identity and per-stream order in either mode. Caller cancellation is propagated.</remarks>
    Task LogsAsync(ComposeProjectContext context, ComposeLogsOptions? options = null, ILogConsumer? consumer = null, CancellationToken cancellationToken = default);

    /// <summary>Streams Docker Engine events for the project's resources as compose events.</summary>
    /// <remarks>
    /// Subscribes to container, network, and volume Docker events and yields live events until
    /// cancellation. Only project-owned resources are reported: containers are matched by the
    /// Compose project label, and networks/volumes by their exact Compose resource name within
    /// the matching type (Docker allows a network and a volume to share a name).
    /// Service-labeled events honor the profile-selected service set. Events without a Compose
    /// service label are reported with a null <see cref="ComposeEvent.Service"/> and are excluded
    /// whenever <see cref="ComposeEventsOptions.Services"/> is a non-null list. An empty
    /// <c>Services</c> list yields an empty stream; <c>null</c> selects every project service.
    /// Set <see cref="ComposeEventsOptions.OnSubscribed"/> to wait until the subscription is
    /// established before racing a lifecycle operation against the stream.
    /// </remarks>
    IAsyncEnumerable<ComposeEvent> EventsAsync(ComposeProjectContext context, ComposeEventsOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Adjusts replica counts per service and reports the resulting service status.</summary>
    /// <remarks>External volumes require the same checks as <see cref="UpAsync"/>.
    /// A published range for one target port is rejected before resource creation on Windows daemons.</remarks>
    Task<IReadOnlyList<ServiceStatus>> ScaleAsync(ComposeProjectContext context, ComposeScaleOptions options, CancellationToken cancellationToken = default);

    /// <summary>Waits for the project's containers to exit and collects their exit codes.</summary>
    Task<WaitResult> WaitAsync(ComposeProjectContext context, ComposeWaitOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Reports build-context file changes for the project's selected services.</summary>
    /// <remarks>
    /// By default, reports each service's explicit build-context directory once, on its first change,
    /// and completes after all watched services have reported. Set <see cref="ComposeWatchOptions.Continuous"/>
    /// to include implicit build contexts and receive repeated changes with absolute entry paths.
    /// Monitors contexts concurrently; shared contexts notify every associated service. Missing directories
    /// and watcher failures throw. No eligible services completes immediately. Cancellation throws without
    /// a synthetic event. Does not start, rebuild, synchronize, or interpret <c>develop.watch</c>.
    /// </remarks>
    IAsyncEnumerable<WatchEvent> WatchAsync(ComposeProjectContext context, ComposeWatchOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Exports a service container's filesystem to a local archive.</summary>
    /// <remarks>
    /// Uses the Docker Engine export endpoint and supports replica selection via the options
    /// rather than assuming the replica-1 container name. On Windows and Linux, publishes only
    /// a complete archive by replacing the output path with a new owner-only file. The previous
    /// file's permissions, ownership and hard links are not transferred. Use a trusted output
    /// directory on a local filesystem that supports atomic replacement.
    /// </remarks>
    /// <exception cref="ComposeExportCommitOutcomeUnknownException">
    /// The output replacement did not report success. Inspect the output before retrying.
    /// </exception>
    Task ExportAsync(ComposeProjectContext context, ComposeExportOptions options, CancellationToken cancellationToken = default);

    /// <summary>Commits a service container to a new image and returns the image reference.</summary>
    /// <remarks>
    /// Uses the Docker Engine commit endpoint. Honors author, message, Dockerfile-style changes,
    /// pause, and replica selection via <c>ComposeCommitOptions.Index</c>. Returns the image
    /// reference recorded on the new image (the resolved <c>Reference</c>).
    /// </remarks>
    Task<string> CommitAsync(ComposeProjectContext context, ComposeCommitOptions options, CancellationToken cancellationToken = default);

    /// <summary>Renders the project's service dependency graph as Graphviz DOT text.</summary>
    Task<string> VizAsync(ComposeProjectContext context, CancellationToken cancellationToken = default);

    /// <summary>Returns a project summary and optionally a normalized YAML snapshot of selected services.</summary>
    /// <remarks>
    /// <see cref="ComposeProjectConfig.RenderedYaml"/> is null by default. If
    /// <see cref="ComposeGenerateOptions.IncludeRenderedYaml"/> is enabled, it contains fields retained after
    /// interpolation and env_file resolution, including potentially sensitive environment values and
    /// volume driver options. Unmodeled source fields are omitted. Generation uses active profiles
    /// unless services are explicitly selected, and does not inspect Docker resources or write files.
    /// </remarks>
    Task<ComposeProjectConfig> GenerateAsync(ComposeProjectContext context, ComposeGenerateOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Lists volumes owned by the project.</summary>
    Task<IReadOnlyList<VolumesSummary>> VolumesAsync(ComposeProjectContext context, ComposeVolumesOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Loads and returns the project's configuration without touching Docker resources.</summary>
    /// <remarks>The result includes value-free diagnostics for unknown, unsupported, or partially applied non-default fields. Strict validation rejects them before any Docker operation. Multi-file loading currently replaces same-named services instead of applying the full Compose merge rules.</remarks>
    ComposeProjectConfig LoadProject(ComposeProjectContext context);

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
    Task<IReadOnlyList<PublishResult>> PublishAsync(ComposeProjectContext context, string repository, ComposePublishOptions? options = null, CancellationToken cancellationToken = default);
}
// ReSharper restore UnusedParameter.Global
// ReSharper restore UnusedMethodReturnValue.Global
// ReSharper restore UnusedMemberInSuper.Global
// ReSharper restore UnusedMember.Global
