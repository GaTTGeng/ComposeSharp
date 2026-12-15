# ComposeSharp Roadmap

This roadmap is a statement of engineering priorities, not a promise that every API shaped like a Docker Compose command has equivalent behavior today. Each milestone is represented on GitHub so that its individual issues, scope changes, and progress remain public.

## Next major: .NET 10 only

The next major release targets `net10.0` for all four packages and both test projects. Consumers on .NET 8 or 9 should remain on a compatible 3.x version until they can retarget.

## Completed: 2.0 — Public baseline

The first public release established the package boundary (`Api`, `Loader`, `Engine`, and `DependencyInjection`), .NET 8–10 targets, package documentation, CI, source packages, and the Trusted Publishing workflow and maintainer guidance. NuGet package ownership and each repository's Trusted Publishing policy remain release prerequisites; see [the maintainer release guide](maintainer-release.md). It also established the current label-based project model and Windows named-pipe default endpoint.

This is a usable baseline, not a compatibility certification.

## 2.1 — Compose model correctness

**Goal:** Make the transition from a Compose document to `ServiceDefinition` predictable, testable, and explicit about unsupported input.

### Exit criteria

- Fixture-based coverage for interpolation, `.env`, `env_file`, ports, health checks, profiles, resource values, and common YAML shapes.
- A documented and test-backed multi-file merge policy, with incremental movement toward Compose Specification semantics where practical.
- Profile selection applied consistently from `ComposeProjectContext`.
- Validation messages that name the relevant source file, service, and property.
- Documentation that distinguishes parsed fields from fields actually applied to Docker Engine; see the [Compose field support matrix](compose-field-matrix.md).

### Not a goal

Full Compose Specification parity in one release. Unsupported or partially applied fields should fail clearly or remain documented rather than silently claim parity.

## 2.2 — Docker Engine coverage

**Goal:** Replace command-shaped shortcuts with observable, cancellable Docker Engine behavior.

### Exit criteria

- Build, commit, copy, and export use Docker Engine APIs with focused coverage.
- `TopAsync` returns real process information.
- `EventsAsync` consumes Docker events instead of periodically polling containers.
- `WatchAsync` has a documented action model rather than only signalling the first change.
- `GenerateAsync` can emit a rendered project configuration on request.
- Remaining publish options have explicit, tested behavior or are removed from the public contract.

### Implemented contracts

Service-level `restart: on-failure:N` now preserves the Docker retry limit and rejects malformed suffixes with loader diagnostics; zero or omission means unlimited retries.

`GenerateAsync` returns a summary by default. Set `ComposeGenerateOptions.IncludeRenderedYaml` to include a normalized YAML snapshot of the retained model. It supports explicit service selection and an output project name, without Docker inspection or file writes. This is a subset model snapshot, not complete Compose CLI configuration output; see the [generation and watch contract](generate-watch.md).

`WatchAsync` monitors contexts concurrently. It reports the first change per service with an explicit build context by default. `ComposeWatchOptions.Continuous` opts into ongoing entry notifications, including implicit contexts. Both modes propagate cancellation and watcher failures. It remains a notification API: starting, rebuilding, synchronizing, pruning, and interpreting `develop.watch` are outside its contract.

### Not a goal

Reimplement every Docker Compose CLI UX feature. The public SDK should prioritize structured results, cancellation, and diagnostics over terminal output emulation.

## Reliable orchestration

**Goal:** Make repeated project reconciliation safe enough for applications that manage more than one development lifecycle.

An [offline planner](compose-field-matrix.md#service-reconciliation-planned) compares replica snapshots across a target and its dependency closure and distinguishes conditional restart hints from recreation. `UpAsync` still recreates regular service containers; executing a configuration-aware plan remains [#20](https://github.com/GaTTGeng/ComposeSharp/issues/20) work.

Service mounts now use typed Docker requests and project-labeled named volumes. [Multi-file loading](merge-semantics.md#volume-list-examples) matches supported service mounts by container target, including repeats within a single list. Pre-existing external volumes support optional unprefixed names. Custom names for managed volumes and atomic attachment across concurrent external removal are not supported. Broader cleanup reporting and orphan policies are tracked by [#21](https://github.com/GaTTGeng/ComposeSharp/issues/21).

Startup orders and waits for dependencies within the service selection. Explicit targets do not add other services; omitting the selection starts all active services. Both `depends_on` forms are supported, including long-form running, healthy or successful completion conditions and optional edges. Teardown reverses the selected graph. Restart propagation covers explicit `RestartAsync` calls, not runtime restarts or service recreation. See [dependency behavior](compose-field-matrix.md#dependency-behavior). Reporting and recovery after partial startup remain separate [#21](https://github.com/GaTTGeng/ComposeSharp/issues/21) work.

The field audit reports value-free diagnostics for unknown, unsupported, and partially applied Compose fields, including explicit empty command overrides and daemon-dependent defaults. Callers can inspect them through `LoadProject` or `GenerateAsync`, or select strict validation to reject the configuration before Docker Engine operations. See the [field matrix](compose-field-matrix.md) for diagnostic coverage and each field's actual behavior.

Port declarations support short and selected long syntax, ranges, explicit dynamic publication with `0` and multiple bindings. Omitting the host port keeps the target exposed only. Multi-file loading resolves duplicate port keys in each document before merging; see [merge semantics](merge-semantics.md). Unsupported port options are rejected before Docker operations; the field matrix documents the binding defaults and remaining limits.

The concrete `ComposeService` offers an [offline teardown preview](compose-field-matrix.md#offline-teardown-preview) from supplied container and volume snapshots. It does not report the results of `DownAsync`.

`ListAsync` derives each stack's status from all project-labeled container states. It reports `running`, `exited`, `partial`, or `unknown`; by default, Docker's non-`All` container listing determines which projects are included, while `All` includes projects with only stopped containers.

### Exit criteria

- Dependency-aware create/start sequencing and health-readiness behavior.
- Reconciliation that can distinguish an unchanged service from one that needs recreation.
- Clear handling for partial failure, cleanup, and orphaned project resources.
- Docker integration coverage on both Windows named pipes and Linux Unix sockets.
- Keep the [compatibility matrix](compose-field-matrix.md) and its test evidence current; complete cross-platform daemon coverage tracked by issue #22.

### Not a goal

Replacing Docker Compose as the universal operational interface. ComposeSharp remains an embeddable .NET library.

## How to influence the roadmap

Open an issue with a small Compose file, expected behavior, actual behavior, Docker Engine version, and ComposeSharp version. Compatibility reports should use the repository's dedicated Issue form. Issues are triaged into the GitHub milestones when they have a reproducible scope and a clear acceptance test.
