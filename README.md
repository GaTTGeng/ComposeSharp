# ComposeSharp

[![CI](https://github.com/GaTTGeng/ComposeSharp/actions/workflows/ci.yml/badge.svg)](https://github.com/GaTTGeng/ComposeSharp/actions/workflows/ci.yml)
[![Engine on NuGet](https://img.shields.io/nuget/v/ComposeSharp.Engine.svg)](https://www.nuget.org/packages/ComposeSharp.Engine)
[![License](https://img.shields.io/github/license/GaTTGeng/ComposeSharp.svg)](LICENSE)

[简体中文](README.zh-CN.md)

ComposeSharp is for .NET applications that need to *own* a Docker Compose project instead of starting `docker compose` as a child process. Give it a working directory and a Compose file; it reads the file, turns services into Docker Engine requests, and keeps the resources grouped with familiar `com.docker.compose.*` labels.

It is deliberately an SDK, not a command-line wrapper and not a promise of Docker Compose CLI parity. That distinction matters: the project is useful today for embedding a small Compose-shaped environment in an application, test harness, developer tool, or local control plane, while its compatibility work remains visible rather than hidden behind CLI-looking method names.

## The shape of the project

```
compose.yml + .env + env_file
            │
            ▼
   ComposeSharp.Loader
   typed services, ports, volumes, networks, deploy hints
            │
            ▼
   ComposeSharp.Engine
   Docker Engine containers, networks, volumes, labels
            │
            ▼
 IComposeService in your application
```

Project ownership is label-based. Containers created for `inventory` are named and queried as part of that project, so `PsAsync`, `DownAsync`, `ScaleAsync`, `LogsAsync`, and volume/network cleanup operate within a project boundary instead of scanning arbitrary Docker resources.

## Start here

Install the engine package when you want to load and run a project:

```powershell
dotnet add package ComposeSharp.Engine
```

```csharp
using ComposeSharp.Api;
using ComposeSharp.Engine;

var compose = new ComposeService();
var project = new ComposeProjectContext
{
    ProjectName = "inventory-dev",
    WorkingDirectory = @"C:\src\inventory"
};

// Resolves docker-compose.yml, compose.yml, compose.yaml, or docker-compose.yaml.
var config = compose.LoadProject(project);
Console.WriteLine(string.Join(", ", config.Services));

await compose.UpAsync(project, new ComposeUpOptions
{
    Pull = "always",
    Scale = new Dictionary<string, int> { ["api"] = 2 },
    LogConsumer = new ConsoleStatus()
});

var containers = await compose.PsAsync(project);
foreach (var container in containers)
    Console.WriteLine($"{container.Service}: {container.State}");

sealed class ConsoleStatus : ILogConsumer
{
    public void OnStatus(string serviceName, string message) =>
        Console.WriteLine($"[{serviceName}] {message}");
    public void OnLog(string serviceName, string message, bool isStdErr) =>
        Console.WriteLine($"[{serviceName}] {message}");
    public void OnLogComplete(string serviceName) { }
}
```

For an application that already uses `IServiceCollection`:

```powershell
dotnet add package ComposeSharp.DependencyInjection
```

```csharp
builder.Services.AddComposeSharp();
```

Resolve `IComposeService` from the container. `ComposeProjectContext` stays explicit at the call site, which keeps project names, working directories, registry credentials, and Docker endpoints visible in multi-project applications.

## Preview teardown from snapshots

With a concrete `ComposeService`, pass previously collected `ContainerSummary` and `VolumesSummary` lists. `PreviewDown` reads local configuration, not Docker. It is not a new requirement for `IComposeService` implementations.

```csharp
var preview = compose.PreviewDown(project, containerSnapshot, volumeSnapshot,
    new ComposeDownOptions { RemoveVolumes = true });
foreach (var volume in preview.Volumes)
    Console.WriteLine(volume.Disposition);
```

The flag above only previews the request. `Candidate` means the snapshot matches the loaded selection and ownership rules. An explicit service list retains project volumes, even if it names every service. Declared external volumes stay reserved. `Unknown` is **not** a retention guarantee: label-only teardown or a stale project-labeled volume can still be affected by `DownAsync`. The preview cannot discover omitted resources, resolve anonymous volume ownership or report networks and actual outcomes. See [scope and examples](docs/compose-field-matrix.md#offline-teardown-preview).

## What the loader understands

**Port publication.** As in 3.0.0, `ports: ["80"]` exposes the container port without asking Docker to publish it on the host. The same applies to `{target: 80}`, even with `host_ip` alone. This is a ComposeSharp default; do not assume the same behavior in other Compose implementations.

To request dynamic publication, use `"127.0.0.1:0:80"` or `{target: 80, published: "0", host_ip: "127.0.0.1"}`. For a fixed host port use `"127.0.0.1:8080:80"`. Omitting the IP on a published port uses the Docker network default and may bind all interfaces. `PortAsync` reports the first binding for the running container and protocol, or throws `InvalidOperationException` if the port is not published.

Short and long mappings preserve explicit IPv4 and IPv6 host addresses, TCP/UDP/SCTP protocols, and multiple host bindings. Target ranges expand to individual ports; a published range for one target lets Docker select a port in that range. Invalid ranges, conflicting fixed host bindings within a service, host network mode with ports, and unsupported long-form options are rejected during loading. A published range for one target is rejected before resource creation when the Docker daemon runs Windows, where NAT does not support it. Port names are retained for configuration snapshots; Swarm `mode`, `app_protocol`, and other long-form options are not supported.

The loader is intentionally useful even when you do not start containers. It reads `.env` and per-service `env_file` files, expands variables in YAML, and returns strongly typed services. It recognizes common service configuration including images, build definitions, commands, entrypoints, environment, ports, volumes, networks, health checks, restart policy, profiles, labels, logging, Linux capabilities, resource hints, secrets, configs, and selected `deploy` fields.

### Variable interpolation

When expanding YAML, ComposeSharp uses the process environment first and then the project `.env` file. A service's `env_file` contributes only to that container's environment; it is not an interpolation source. Unset variables expand to an empty value unless a `-`/`:-` default or `?`/`:?` required-value form is used. `$$` produces a literal `$`. Required-variable errors name both the variable and the Compose file.

`ComposeFileMerger.MergeWithEnv` applies its explicit overrides ahead of the process environment and `.env` values for that merge only. It does not change process-wide environment variables, so concurrent merges remain isolated and callers do not need to restore environment state.

### Service mounts

When merging several files, service `volumes` entries match by container target. The last supported entry replaces the whole mount at the first position, including repeats within the base file or a list introduced by an overlay. Single-file loading still rejects duplicate mount targets.

Use `ServiceDefinition.Mounts` for both short and long `volumes` entries; `ServiceDefinition.Volumes` contains only the original short strings. Bind sources must exist on the daemon host. Relative paths resolve against the first Compose file, including in overlays. Windows drive prefixes are preserved. Example:

```yaml
services:
  app:
    image: alpine
    volumes:
      - ./config:/config:ro
      - shared:/shared:ro
      - { type: volume, source: data, target: /data, volume: { nocopy: true } }
      - /anonymous
      - { type: tmpfs, target: /scratch, tmpfs: { size: 1048576 } }
volumes:
  shared: { external: true, name: existing-data }
  data:
    driver: local
```

`ComposeProject.VolumeDefinitions` retains project volume drivers, `driver_opts` and labels (mapping form). Managed volumes use the project prefix and ownership label, even when declared implicitly. Full `DownAsync` retains them unless `RemoveVolumes` is true. To remove still-attached anonymous volumes use `RemoveAsync` with `Volumes = true` before taking the project down. Custom managed names, unsupported options and invalid paths throw `ComposeValidationException` during loading in both modes. See the [field matrix](docs/compose-field-matrix.md) for the supported subset.

For `external: true`, the owner must supply an existing Docker volume. ComposeSharp uses the exact `name` (or the key if omitted), without a project prefix. Only external volumes accept `name`; they cannot set a driver, driver options or labels. ComposeSharp checks selected references before provisioning and again before creating each container. Keep the volume present throughout startup and use: Docker cannot inspect and attach atomically and may create a replacement if the owner removes it between calls.

ComposeSharp does not issue volume create or remove requests for external names. Keep the Compose file available during teardown: declared external volumes survive even `RemoveVolumes = true`. Without the file only project labels are available. Do not give an external volume the consuming project's label or reuse a managed name. External ownership does not imply read-only access; set `read_only` and `volume.nocopy` as needed.

### Loader diagnostics

Invalid input throws `ComposeValidationException`. Its message and structured properties identify the resolved source file and stable YAML property path, plus the service name for service-scoped failures. YAML parser failures also expose one-based line and column values when available and retain the original exception as `InnerException`. For example: `Invalid Compose input in 'C:\app\compose.yaml' at 'services.api.environment', service 'api': expected a YAML list or mapping, but found scalar 'invalid'.` When files are loaded with `LoadMerged`, diagnostics use the overlay source for invalid nodes introduced by an overlay.

`ComposeFileLoader.LoadMerged` accepts several files and applies an incremental, field-level merge: later scalars replace earlier values, mappings merge recursively, and lists append with focused replacement rules for service resources, ports, `command`, and `entrypoint`. For port declarations with the same normalized host IP, published port, target and protocol, the last declaration keeps the first position, even within the base file or a newly added list. Single-file loading still preserves each declaration. This is not Docker Compose's complete merge algorithm; see [the merge semantics](docs/merge-semantics.md) for the exact supported rules and unsupported YAML tags.

`ComposeProjectContext.Profiles` selects services consistently for project loading and service-scoped lifecycle, inspection, image, log, event, and watch operations. Services without `profiles` are always selected; a profiled service is selected when any of its profiles is active. An operation that explicitly names a service can select it even when its profile is not active. An empty selection is a no-op rather than a request to operate on every project container.

The loader can retain fields that the engine does not fully apply. `LoadProject` and `GenerateAsync` expose stable, value-free `Diagnostics` with the source file, property path, service name when relevant, and an `unsupported-field` or `partially-supported-field` code. The default `ComposeValidationMode.Report` continues with documented behavior; `ComposeValidationMode.Strict` rejects these fields before any Docker Engine operation. Unknown non-empty project, service, build, and healthcheck fields are also reported. A custom `container_name` with `deploy.replicas` greater than one produces a diagnostic because scaled containers use generated names. Operation-level scale overrides are not known during loading. Service `platform` produces a diagnostic even when used as a build fallback, because image pulls and container creation do not apply it. Long-form `env_file` entries, unknown dependency options, and ignored build options produce diagnostics; default zero resource values and false boolean defaults remain quiet except for `init: false`, which is diagnosed because the daemon default is used. Bare names in environment lists and null-valued environment mapping entries produce diagnostics because process-environment passthrough is not implemented; explicit empty-string assignments remain quiet. Scalar `healthcheck.test: NONE` is an enabled shell check unless explicitly disabled; list-form `[NONE]` disables the check. Other empty/default values and `x-*` extensions do not produce diagnostics. Explicit top-level network drivers produce diagnostics because the engine uses the daemon default, which varies by platform. Explicit empty `command` and `entrypoint` values also produce diagnostics because they do not clear image defaults. Scalar conversion errors omit values, including interpolated values, from the exception chain. Services without an explicit network or network mode also produce a partial-support diagnostic when the engine would attach them to a custom project network instead of the implicit default network. Diagnostics never include field values, which may contain credentials or secrets. Consult the [Compose field support matrix](docs/compose-field-matrix.md) for field behavior and diagnostic coverage before relying on a Compose property at runtime.

## What the engine does today

`restart: on-failure:N` applies the retry limit to Docker. Counts must be between 0 and 2147483647; zero or omission means unlimited retries. Malformed suffixes are rejected with source, service, and property diagnostics.

| Area | Current behavior |
| --- | --- |
| Project lifecycle | Creates project networks, creates/starts/removes labeled containers, lists project containers, removes project networks and optional volumes, and builds selected services through Docker Engine. |
| Service operations | Supports start, stop, restart, pause, unpause, kill, remove, run, exec, attach, pull, push, scale, wait, and port lookup. |
| Inspection | Provides project list with aggregate container status (projects excluded by Docker's default container listing require `All`), containers, images, volumes, logs, process listings via `TopAsync`, and a DOT graph via `VizAsync`. |
| Streaming | `LogsAsync` reports stdout and stderr identity in callbacks, preserving each stream’s line order. Without a consumer, snapshots group stdout before stderr. Set `Follow = true` for live lines in either mode; cancel the call to stop following. `EventsAsync` subscribes to the Docker event stream filtered by the project label. |
| File change signal | `WatchAsync` reports the first change per service with an explicit build context, then completes. Shared contexts notify every associated service. It does not start services, rebuild, or synchronize files. |

### Important implementation boundaries

These boundaries are part of the public contract today:

- `BuildAsync` sends a tarred local build context to the Docker Engine API. It applies `.dockerignore` or the selected Dockerfile's `.dockerignore`, preserves symbolic links and Unix file modes, skips ignored directory trees unless a negated rule can restore a descendant, stages an external Dockerfile safely, observes cancellation while creating the archive, and spools that archive to a temporary file rather than process memory. Valueless build arguments inherit their process-environment value when set. It supports a Dockerfile, tags, target, build arguments, labels, `cache_from`, network mode, extra hosts, shared-memory and memory limits, one platform, pull, and no-cache. `ComposeBuildOptions.LogConsumer` receives Docker build status messages, and build-stream errors fail the operation. BuildKit-specific `cache_to`, multiple platforms, `privileged`, `builder`, and progress-mode selection are not applied.
- `CopyAsync` uses Docker archive endpoints and `ExportAsync` streams a service container's filesystem tar through Docker Engine; both can target running, stopped, or created service containers. For copy operations, specify the container side as `service:/absolute/path` and the local side as a path; the container path is treated as a directory. Uploads target every matching service container unless `ComposeCopyOptions.Index` selects a 1-based replica; downloads select one replica. `ComposeCopyOptions.All` includes run-created one-off containers. `CopyResult.BytesCopied` reports aggregate file payload bytes across upload targets. Local symbolic links and symbolic links in downloaded archives are rejected; downloaded Unix file modes are preserved and hard-linked files are materialized as regular files.
- For file output with `ExportAsync` (like `docker compose export -o`), use a trusted directory on a local Windows or Linux filesystem with atomic rename and owner-only permissions. Linux requires kernel and libc support for `statx`; macOS is not supported. The output must be absent or a regular file; symbolic links, reparse points and special files are rejected. The archive is written to a restricted sibling file, then published by one replacement operation, with no copy or in-place truncation fallback. New output is mode `0600` on Linux or has a protected owner-only DACL on Windows. Existing ownership, ACLs and hard-link identity are not copied. Other links to the old file still see its old contents.
- A transfer failure or observed cancellation before replacement leaves the old output untouched and attempts to remove the temporary file. Cancellation is not checked after a successful replacement. Concurrent exports to a regular path are last-commit-wins; there is no lock or compare-and-swap. Do not use a directory where another actor can change directory entries or file types during the export. A failed replacement request can have an unknown outcome (for example on a network filesystem), reported as `ComposeExportCommitOutcomeUnknownException`; inspect the output before retrying. No rollback is attempted and a restricted temporary file may remain. This is not a power-loss durability guarantee.
- `CommitAsync` uses the Docker Engine commit endpoint and returns the image reference recorded on the new image. It honors author, message, Dockerfile-style `Changes`, `Pause`, and `ComposeCommitOptions.Index` replica selection.
- `TopAsync` uses the Docker Engine process-list API and returns one process listing per running service container. Non-running containers are omitted.
- `WaitAsync` returns an exit code for every awaited container. Its aggregate `Code` is the first non-zero exit code by ordinal container ID, independent of which wait completes first.
- `GenerateAsync` returns a project summary by default, like `LoadProject`. Set `ComposeGenerateOptions.IncludeRenderedYaml = true` to also populate `ComposeProjectConfig.RenderedYaml`. `Services` selects service names (including inactive profiles); an empty list selects none, and unknown names fail. `ProjectName` changes the output name only. Legacy `Containers` selections are ignored for summaries as in 3.0.0; rendering rejects nonempty selections because it does not inspect Docker containers.
- Generated YAML includes resolved service environment values, with `env_file` folded into `environment`; it may contain secrets. Volume options can also contain secrets. Review the entire rendered result before logging or sharing it. Bind paths are absolute; other relative paths remain relative to the source Compose directory. Unmodeled fields, and network, config and secret definitions beyond their names are unavailable. Loader-specific deploy shapes are retained, so this is a model snapshot rather than full Compose CLI configuration output. No files are written. See the [generation and watch contract](docs/generate-watch.md) for exact semantics.
- `WatchAsync` watches eligible contexts concurrently. By default, `rebuild` reports the absolute context directory once per service. The stream waits for every watched context to change, so pass a cancellation token if any may stay quiet. Set `ComposeWatchOptions.Continuous = true` to include implicit build contexts and report absolute entry paths for creates, writes, deletes, and renames until cancellation or disposal. OS notifications may repeat in this mode. Ordering across contexts is filesystem-dependent; shared contexts use ordinal service-name order. With no eligible services, either mode completes immediately. Unknown selections, missing contexts, watcher failures, and buffer overflow are surfaced as errors. Cancellation throws without emitting a synthetic change. `NoUp` and `Quiet` are compatibility no-ops; `Prune = true` throws. It does not interpret `develop.watch` or `.dockerignore`.
- `PublishAsync` tags every selected service image as `repository:serviceName` and pushes each tagged image using `ComposeProjectContext.RegistryAuth`. It returns a `PublishResult` per selected service covering tag and push outcomes instead of aborting on the first failure. `ComposePublishOptions.ResolveImageDigests`, `WithEnvironment`, `OcIVersion`, and `InsecureRegistry` are not applied.
- `UpAsync`, `CreateAsync` and `StartAsync` order and wait for dependencies only within the selection. If `app` depends on `db`, use `Services = ["app", "db"]` to start both. Names are case-sensitive: selecting `app` alone or with `DB` leaves `db` alone. Null selects all active services; an empty list does nothing. Short syntax still waits for healthy replicas when Docker has an effective health check (including one from the image), otherwise for running replicas. Long syntax supports `service_started` (default, ignores health), `service_healthy` (requires a check) and `service_completed_successfully` (exit zero). All regular replicas must qualify. Cycles within the selection fail, as do missing or inactive required dependencies at full-project startup; `required: false` warns on unavailable dependencies or timeout. Set `DependencyWaitTimeoutSeconds` for a per-dependency limit or cancel the operation.
- `DownAsync` reverses dependency order within the selection. Explicit `RestartAsync` calls propagate to running dependents with `restart: true` unless `NoDeps` is set. This does not change Docker restart policies or propagate automatic restarts. See [dependency behavior](docs/compose-field-matrix.md#dependency-behavior).
- The default Docker endpoints are `npipe://./pipe/docker_engine` on Windows and `unix:///var/run/docker.sock` on Unix. A custom `SocketPath` can use an `npipe://` or `unix://` URI.

If you need exact CLI behavior, BuildKit breadth, Compose watch synchronization, or a full Compose Specification merge/interpolation implementation, use Docker Compose CLI directly for now. Issues that demonstrate a minimal compatibility gap are especially valuable: [open one](https://github.com/GaTTGeng/ComposeSharp/issues/new?template=compose_compatibility_gap.yml).

## Upgrading from 3.1.0 to 4.0.0

ComposeSharp 4.0.0 requires a `net10.0` application. Change your project's `TargetFramework` to `net10.0` and upgrade all ComposeSharp packages you use together. Installing the .NET 10 SDK without retargeting the application is not enough. Keep using a compatible 3.x package if you cannot retarget.

On .NET 10, `ComposeFileMerger.MergeWithEnv` preserves an explicitly empty environment override rather than falling back to the value from `.env`. The dependency injection package uses Microsoft.Extensions 11.0.1; that is the dependency's package version, not a requirement for .NET 11.

## Upgrading from 3.0.0 to 3.1.0

The 3.1.0 release supports .NET 8, 9 and 10 across all four packages. If you stay on the 3.x line, upgrade the packages you use together. These defaults are unchanged in 3.1.0:

- To include a dependency in a targeted startup, list both names exactly, for example `Services = ["app", "db"]`. Selecting only `app` does not start or wait for `db`.
- `ports: ["80"]` does not publish a host port. For a dynamic loopback binding, use `127.0.0.1:0:80`.
- `WatchAsync` completes after the first change for each service with an explicit build context. Opt into repeated notifications with `ComposeWatchOptions.Continuous`.
- `GenerateAsync` returns a summary. Enable `ComposeGenerateOptions.IncludeRenderedYaml` only when you need resolved YAML, which may contain secrets.

Check these changes before upgrading: bind sources must already exist, `WatchAsync` rejects `Prune = true`, and `EventsAsync` now streams Docker events rather than polling container state. Strict validation rejects explicit network drivers, even `bridge`. See the [3.1.0 changelog](CHANGELOG.md#310---2026-12-14).

## Migration from 2.0.0

`IComposeService.PublishAsync` now returns per-service `PublishResult` values instead of `Task`. Source call sites that `await` the method, assign its result to `Task`, or pass it where a `Task`-returning method is accepted remain compatible. Rebuild binaries compiled against the earlier signature. Callers that need publish outcomes can inspect the returned results.

## Packages

| Package | Use it when you need… |
| --- | --- |
| [`ComposeSharp.Api`](https://www.nuget.org/packages/ComposeSharp.Api) | Contracts, options, results, callbacks, and `ComposeProjectContext`. |
| [`ComposeSharp.Loader`](https://www.nuget.org/packages/ComposeSharp.Loader) | Typed Compose-file loading without Docker access. |
| [`ComposeSharp.Engine`](https://www.nuget.org/packages/ComposeSharp.Engine) | The Docker Engine implementation of `IComposeService`. |
| [`ComposeSharp.DependencyInjection`](https://www.nuget.org/packages/ComposeSharp.DependencyInjection) | `AddComposeSharp()` for Microsoft dependency injection. |

Starting with 4.0.0, all four packages target .NET 10 only (`net10.0`). Retarget your application before upgrading. If you still need .NET 8 or 9, stay on a compatible 3.x release. Installing a newer SDK alone does not change your application's target framework.

The engine needs permission to reach Docker Engine; ComposeSharp does not manage Docker Desktop, daemon permissions, registry login state, or remote TLS configuration for you.

## Roadmap

The roadmap is organized around implementation honesty rather than pretending every CLI-shaped API is complete:

1. **2.1 — Compose model correctness.** Test-backed YAML interpolation and merge semantics, profile selection, service configuration mapping, and clear validation errors.
2. **2.2 — Docker Engine coverage.** Add real `top`, Docker event streaming, a meaningful watch action model, and project generation; complete and document the remaining publish options.
3. **Reliable orchestration.** Dependency ordering and readiness, safer reconciliation, richer diagnostics, and integration coverage across Linux and Windows Docker environments.

Details, acceptance criteria, and non-goals live in [docs/roadmap.md](docs/roadmap.md). The [Compose field support matrix](docs/compose-field-matrix.md) records parsed versus applied behavior. Work is tracked in [GitHub milestones](https://github.com/GaTTGeng/ComposeSharp/milestones).

## Build the repository

```powershell
dotnet restore ComposeSharp.sln
dotnet build ComposeSharp.sln --configuration Release --no-restore
dotnet test ComposeSharp.sln --configuration Release --no-build --no-restore
```

Integration tests exercise Docker only when `docker info` succeeds. Package artifacts can be produced with:

```powershell
dotnet pack ComposeSharp.sln --configuration Release --no-build --output artifacts/packages
```

## Participate

- [Contributing guide](CONTRIBUTING.md)
- [Support and design discussion](SUPPORT.md)
- [Security policy](SECURITY.md)
- [Changelog](CHANGELOG.md)

ComposeSharp is available under the [MIT License](LICENSE).
