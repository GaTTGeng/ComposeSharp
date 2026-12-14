# Generation and watch contracts

## GenerateAsync

`GenerateAsync` returns a local project summary by default, as in 3.0.0. Both the default call and `LoadProject` leave `RenderedYaml` null. Neither operation connects to Docker or writes files. To include a YAML snapshot, set `ComposeGenerateOptions.IncludeRenderedYaml` explicitly. The rendered result may contain sensitive values, including when logged or serialized as a whole.

```csharp
var generated = await service.GenerateAsync(context,
    new ComposeGenerateOptions
    {
        IncludeRenderedYaml = true,
        ProjectName = "preview",
        Services = ["web"]
    }, cancellationToken);
var yaml = generated.RenderedYaml; // Review before sharing; avoid logging the result.
```

Generation uses active profiles when `Services` is null. Explicit service names bypass profile filtering; an empty list selects no services, and unknown names throw. Selecting services does not add their dependencies. Short `depends_on` lists stay lists; long entries retain `condition`, `required` and `restart` with defaults made explicit. The output name override affects only the returned summary and YAML, and does not change resource ownership. Summary-only results preserve the context’s working directory; rendered results report the resolved Compose file directory for relative paths. Summary-only calls ignore legacy `Containers`, which never filtered the summary in 3.0.0. With YAML enabled, nonempty `Containers` selections throw `NotSupportedException`; use `Services` to restrict service selection. Generation does not reconstruct configuration from containers.

The YAML is a normalized snapshot of the loader's typed model. Service fields, build and healthcheck settings, retained deploy values, and top-level resource names are rendered. Environment interpolation has already occurred, and `env_file` values are folded into `environment` rather than keeping an external file reference. Service mounts are rendered in long syntax with absolute bind sources; managed volume declarations retain drivers, options and labels. External declarations retain `external: true` and any explicit `name`; service mounts still reference the logical key. Resolved environment values and volume driver options may contain secrets. Other relative paths remain relative to the original Compose file directory; moving the output changes how relative paths resolve.

This snapshot inherits loader limitations from the [field matrix](compose-field-matrix.md). In particular, it cannot recover network, secret or config options beyond names, mapping-shaped `develop`, arbitrary unknown fields, or original scalar versus list command syntax. The unsupported `develop` field is omitted, including scalar values. Retained loader-specific build and deploy shapes are preserved rather than implying full Compose Specification support. Reduced secret/config definitions contain names only and cannot provision their original contents. Use the output for inspection of supported model data; it is not a compatibility guarantee for deployment through Docker Compose CLI.

## WatchAsync

`WatchAsync` watches local directories recursively without Docker or `UpAsync`. It registers all eligible contexts before waiting for changes.

- **First change (default):** Only services with an explicit build context are watched. Each reports its absolute context directory once in `WatchEvent.Path`. Enumeration completes after every watched service has reported. Pass a cancellation token to bound the wait if a context may never change.
- **Continuous (`Continuous = true`):** Include builds without an explicit context, using `context_directory` or the Compose directory as a fallback. `Path` is the absolute path of the changed entry (the new path for a rename). Notifications may repeat until cancellation or disposal.

```csharp
await foreach (var change in service.WatchAsync(context,
    new ComposeWatchOptions { Services = ["web", "worker"], Continuous = true }, cancellationToken))
{
    Console.WriteLine($"{change.ServiceName}: {change.Action} {change.Path}");
}
```

Both modes report creates, writes, deletes and renames with `Action = "rebuild"`. The caller decides whether to rebuild. Services sharing a context receive notifications in ordinal service-name order. Ordering across contexts depends on the filesystem.

Null `Services` uses active profiles. Explicit service names bypass profile filtering; an empty list observes nothing and unknown names throw. Services without a build definition are ignored. Missing directories throw with service/path context before observation starts. If no contexts qualify, the stream completes immediately.

Both modes propagate watcher errors. First-change mode queues at most one notification per service. Continuous mode throws if its 1,024-event queue overflows, so callers can restart observation and reconcile rather than assume changes were delivered. Cancellation propagates an `OperationCanceledException` without a synthetic rebuild event. Disposing the iterator releases all watchers.

`NoUp` and `Quiet` are retained compatibility no-ops: the API always observes without starting services or printing progress. `Prune = true` throws `NotSupportedException` before observation. No rebuild, file synchronization, pruning, `develop.watch` actions, or `.dockerignore` filtering is implemented.

## Evidence

Focused tests cover generated model snapshots and filesystem observation without a Docker daemon:

- [Generation tests](../tests/ComposeSharp.Tests/GenerateConfigurationTests.cs).
- [Watch tests](../tests/ComposeSharp.Tests/BuildContextWatcherTests.cs).

These checks run on .NET 8, 9, and 10. Docker lifecycle behavior remains covered separately by the [integration suite](../tests/ComposeSharp.IntegrationTests/ComposeServiceIntegrationTests.cs).
