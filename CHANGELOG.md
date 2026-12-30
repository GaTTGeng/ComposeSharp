# Changelog

All notable changes to ComposeSharp are documented in this file.

This project follows [Semantic Versioning](https://semver.org/).

## [Unreleased]

### Fixed

- `LogsAsync` respects `Follow` for both console output and callbacks, and propagates caller cancellation.

## [4.0.0] - 2026-12-21

### Breaking changes

- ComposeSharp 4.0.0 targets only `net10.0` across all four packages. Applications targeting .NET 8 or 9 must retarget before upgrading or remain on a compatible 3.x release.
- On .NET 10, `ComposeFileMerger.MergeWithEnv` preserves explicit empty overrides rather than falling back to `.env` as on .NET 8.

### Fixed

- Build, pull, push, stop, kill, remove, pause, unpause, logs, status, image listing, and wait treat an explicitly empty service selection as a no-op without opening a Docker client. Omitted selections and named services keep their previous behavior.
- `LoadProject` and `GenerateAsync` report the absolute path of the Compose file actually loaded, including conventional-name fallback.

## [3.1.0] - 2026-12-14

### Added

- `ComposeService.PreviewDown` classifies supplied container and volume snapshots against local project settings without contacting Docker. It does not perform teardown.
- `LoadProject` and `GenerateAsync` expose value-free diagnostics for unknown, unsupported, and partially applied Compose fields; strict validation rejects them before Docker Engine operations.
- `UpAsync`, `CreateAsync`, and `StartAsync` honor long-form `depends_on` conditions for running, healthy and successfully completed replicas, with optional dependencies and per-dependency timeouts. Explicit service lists retain their scope: only services matching an exact, case-sensitive name are started or awaited, and an empty list is a no-op. Cycles within the selection and, for full-project startup, missing or inactive required dependencies fail before resource creation. Short syntax retains its effective health-check behavior.
- `GenerateAsync` preserves long-form dependency conditions and flags. Invalid conditions fail validation before Docker access.
- `GenerateAsync` keeps its summary-only default. Set `ComposeGenerateOptions.IncludeRenderedYaml` to include a normalized snapshot with potentially sensitive resolved values. Both modes support service selection and an output project-name override. Legacy `Containers` selections are ignored for summaries and rejected when nonempty for YAML rendering.
- Service mounts can reference existing `external: true` volumes by their logical key or explicit Docker `name`. ComposeSharp checks availability before provisioning, preserves external references in generated YAML and retains them during teardown with the Compose file present.
- `TopAsync` returns real process listings for running project service containers through the Docker Engine process-list API.
- `ComposeEventsOptions.OnSubscribed` signals when the Docker event subscription has been issued so callers can avoid racing lifecycle operations against the stream.

### Changed

- `DownAsync` reverses the selected dependency order. `RestartAsync` propagates explicit restarts to running dependents with `restart: true` unless `NoDeps` is set. Empty service selections no longer target every service in either operation.
- Service mounts now distinguish binds, named and anonymous volumes, and tmpfs. Bind sources resolve from the first file and must already exist. Project volumes apply driver, options and labels; unsupported mount settings fail at load time instead of silently changing meaning.
- Port declarations support long syntax, ranges and multiple host bindings. As in 3.0.0, omitting the host port exposes the target without publishing it. To request dynamic publication, specify `0` explicitly, for example `127.0.0.1:0:80`; publishing without a host IP may bind all interfaces.
- `ComposeFileMerger.MergeWithEnv` now applies explicit interpolation overrides per call without mutating process-wide environment variables, honors platform-specific key matching, and preserves runtime-specific empty-value behavior.
- `ListAsync` derives project status from all labeled containers and follows Docker's default container listing for project inclusion unless `All` is enabled.
- `WatchAsync` now monitors contexts concurrently and notifies every service sharing a directory. It still reports the first change per explicit build context for each service by default. Set `ComposeWatchOptions.Continuous = true` to receive repeated entry paths, including for implicit contexts. Missing directories and watcher failures are reported. Unsupported pruning fails explicitly.
- `EventsAsync` now consumes the Docker event stream filtered by the project label instead of polling container state on an interval.

### Fixed

- `ComposeSharp.DependencyInjection` now uses Microsoft.Extensions abstractions 10.0.16 with native .NET 8, 9 and 10 assets, avoiding unsupported-framework warnings for .NET 8 and 9 consumers.
- Multi-file loading now keeps the last service mount for each container target at its first position, even in the base file or a list first introduced by an overlay. Single-file loading still rejects duplicate targets.
- Multi-file loading retains distinct long-form port mappings and matches equivalent short and long declarations. Duplicate bindings in the base file or a newly introduced port list now keep the last declaration in the first position.
- Windows daemons reject unsupported published port ranges before project resources are created.
- A custom container name with multiple configured replicas produces a diagnostic and is rejected in strict validation mode.
- Explicit empty commands and disabled init produce diagnostics when their requested behavior is not applied.
- Scalar conversion errors no longer expose interpolated values in exception messages or inner exceptions.
- Service `platform` produces a partial-support diagnostic when used as a build fallback because image pulls and container creation do not apply it.
- Unknown non-empty healthcheck fields produce diagnostics and are rejected in strict validation mode.
- Project networks use Docker Engine's default local driver (`bridge` on Linux daemons, `nat` on Windows container daemons). An explicit driver, including `bridge`, produces a diagnostic and fails strict validation.
- Short port mappings preserve explicit host IP addresses in Docker bindings and generated configuration.
- `LogsAsync` callbacks preserve stdout and stderr identity and per-stream line ordering.
- Resource diagnostics identify the overlay option that introduced unapplied behavior, without attributing errors to default values or extension metadata.
- Validation diagnoses unresolved environment passthrough entries in list and mapping syntax, and strict mode rejects them before Docker access.
- Validation reports implicit service-network fallback to custom project networks and rejects it in strict mode before Docker access.
- Service-network option diagnostics escape network names and identify the contributing overlay file correctly.
- Dependency checks treat scalar `healthcheck.test: NONE` as an enabled shell command. Use the list form `[NONE]` to disable the check.
- Scalar health checks are normalized before Docker creation, diagnostics identify unapplied build options and network attachments, and strict validation covers direct Engine operations.
- Validation diagnoses multiple build platforms, preserves escaped resource-name provenance, and recognizes the service platform as a build fallback.
- Validation diagnoses unretained build options, ignores default zero resource values, and attributes merged-map diagnostics to overlay values.
- Validation ignores build extension metadata and false boolean defaults, and diagnoses unsupported long-form `env_file` entries.
- Validation ignores nested extension metadata.
- Service-level `on-failure:N` restart policies preserve the Docker retry limit and reject malformed suffixes with contextual validation errors.
- `WaitAsync` collects container exit codes without concurrent dictionary writes and chooses its aggregate code deterministically by ordinal container ID.
- `ListAsync` keeps projects with paused or restarting containers in the default listing, following Docker's non-`All` container results.
- `StartAsync` reports Docker start failures and excludes retained one-off containers from dependency starts and readiness checks.
- `StartAsync` bases dependency health readiness on each existing container's inspected health configuration.
- `UpAsync` and `CreateAsync` preserve retained one-off containers while reconciling dependency services.
- Dependency readiness waits while a container is paused or restarting, even when Docker reports it as running.
- Canceling `WatchAsync` propagates cancellation without emitting a false rebuild notification.

## [3.0.0] - 2026-10-09

### Added

- Build services through Docker Engine with a generated build-context archive, `.dockerignore` handling, build feedback, and cancellation-aware archive creation.
- Copy files to and from service containers and export container filesystems through Docker Engine archive endpoints, including replica selection and archive metadata handling.
- Load common Compose project and service configuration, interpolate variables from the process environment and project `.env`, load service `env_file` values into container environments, merge multiple Compose files using the documented incremental rules, and report contextual validation errors.
- Apply Compose profiles consistently when selecting services for supported project operations, and document parsed versus applied Compose fields in the compatibility matrix.
- Commit service containers as images and publish tagged service images to registries with per-service outcomes.

### Changed

- `StopAsync` waits for containers to reach a terminal state and reports polling failures and timeouts.
- Loader merge behavior, supported Compose fields, and current engine limitations are now documented in dedicated compatibility and merge guides.

### Breaking changes

- `IComposeService.PublishAsync` now returns `Task<IReadOnlyList<PublishResult>>` instead of `Task`. Source call sites that await it or accept a `Task` return remain compatible; consumers compiled against the earlier binary signature must rebuild to use the new assembly.

## [2.0.0] - 2026-07-20

### Added

- Published the open-source SDK repository foundation: NuGet metadata, source-link and symbol packages, CI, trusted-publishing release workflow, contribution guidance, and security/support policies.
- Documented the Api, Loader, Engine, and DependencyInjection packages with .NET and Docker Engine requirements.

[Unreleased]: https://github.com/GaTTGeng/ComposeSharp/compare/4.0.0...HEAD
[4.0.0]: https://github.com/GaTTGeng/ComposeSharp/compare/3.1.0...4.0.0
[3.1.0]: https://github.com/GaTTGeng/ComposeSharp/compare/3.0.0...3.1.0
[3.0.0]: https://github.com/GaTTGeng/ComposeSharp/compare/2.0.0...3.0.0
[2.0.0]: https://github.com/GaTTGeng/ComposeSharp/releases/tag/2.0.0
