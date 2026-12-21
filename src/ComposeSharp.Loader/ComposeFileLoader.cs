// Rider inspection rationale: The current condition shape is retained for readability of the merge decision.
// ReSharper disable MergeIntoPattern
// Rider inspection rationale: The default value is intentional and keeps the current fallback semantics explicit.
// ReSharper disable PreferConcreteValueOverDefault
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using ComposeSharp.Loader.Interpolation;
using ComposeSharp.Loader.Models;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;

namespace ComposeSharp.Loader;

/// <summary>
/// Loads Compose-shaped YAML into typed <see cref="Models"/> with interpolation, validation,
/// and multi-file overlay support.
/// Parsing works on plain YAML mappings so diagnostics can carry source-file provenance;
/// unsupported Compose constructs are retained where modeled and rejected only when unsafe to guess.
/// </summary>
public sealed partial class ComposeFileLoader
{
    /// <summary>
    /// Loads one Compose file, resolving default file names when the given name does not exist.
    /// </summary>
    public ComposeProject Load(string workingDirectory, string composeFileName)
    {
        // Pipeline: resolve the file, load/interpolate/parse it with provenance, then map to models.
        var composePath = ResolveComposePath(workingDirectory, composeFileName);
        var document = LoadDocument(composePath);
        return ParseProject(composePath, document.Root, document.Provenance);
    }

    /// <summary>
    /// Loads and merges Compose files in order: the first file is the base document and each
    /// later file is an overlay.
    /// </summary>
    /// <remarks>
    /// The merge is an incremental subset of Compose merge semantics (see docs/merge-semantics.md),
    /// not the full Compose Specification: mappings merge recursively and same-named services are
    /// merged field by field rather than wholesale-replaced, but <c>command</c>, <c>entrypoint</c>,
    /// and <c>healthcheck.test</c> replace rather than merge. With multiple files the last
    /// matching port or service volume declaration replaces the whole entry at its first
    /// position, including duplicates in the base file. Volumes match by container target.
    /// Single-file loading still rejects duplicate mount targets. The <c>!reset</c> and
    /// <c>!override</c> tags are rejected.
    /// Paths and validation errors are reported against the file that
    /// contributed the offending value.
    /// </remarks>
    public ComposeProject LoadMerged(string workingDirectory, IReadOnlyList<string> composeFiles)
    {
        return LoadMergedCore(workingDirectory, composeFiles, environmentOverrides: null);
    }

    /// <summary>
    /// Loads and merges Compose files using per-call interpolation values ahead of the process
    /// environment and each file's adjacent <c>.env</c> values.
    /// </summary>
    internal ComposeProject LoadMergedWithEnvironment(
        string workingDirectory,
        IReadOnlyList<string> composeFiles,
        IReadOnlyDictionary<string, string> environmentOverrides)
    {
        return LoadMergedCore(workingDirectory, composeFiles, environmentOverrides);
    }

    private ComposeProject LoadMergedCore(
        string workingDirectory,
        IReadOnlyList<string> composeFiles,
        IReadOnlyDictionary<string, string>? environmentOverrides)
    {
        if (composeFiles.Count == 0)
            throw new ArgumentException("At least one compose file is required.");
        if (composeFiles.Count == 1)
        {
            var composePath = ResolveComposePath(workingDirectory, composeFiles[0]);
            var document = LoadDocument(composePath, environmentOverrides);
            return ParseProject(composePath, document.Root, document.Provenance);
        }

        // Stage: fold every file into one document, then validate and map once at the end.
        // The first file seeds the base map; each later file overlays it with its own provenance.
        Dictionary<object, object?>? mergedRoot = null;
        string? primaryComposePath = null;
        Dictionary<string, string>? provenance = null;
        foreach (var file in composeFiles)
        {
            var composePath = ResolveComposePath(workingDirectory, file);
            // Each file is interpolated against the .env beside it before merging, so overlays
            // never see the base file's variables and vice versa.
            var document = LoadDocument(composePath, environmentOverrides, mergeBasePath: primaryComposePath ?? composePath);
            if (mergedRoot is null)
            {
                mergedRoot = document.Root;
                primaryComposePath = composePath;
                provenance = document.Provenance;
            }
            else
            {
                var baseRoot = mergedRoot;
                mergedRoot = MergeDocuments(baseRoot, document.Root, composePath);
                provenance = MergeProvenance(
                    baseRoot, document.Root, mergedRoot, provenance!, document.Provenance);
            }
        }

        // The primary file owns path resolution and carries the service definitions' display paths.
        return ParseProject(primaryComposePath!, mergedRoot!, provenance!);
    }

    /// <summary>
    /// Reads one Compose file: loads the adjacent <c>.env</c>, interpolates variables,
    /// rejects unsupported merge tags, and deserializes the YAML mapping with provenance.
    /// </summary>
    private static LoadedDocument LoadDocument(
        string composePath,
        IReadOnlyDictionary<string, string>? environmentOverrides = null,
        string? mergeBasePath = null)
    {
        // Stage: .env load -> variable interpolation -> merge-tag rejection -> YAML map + provenance.
        // The project .env (adjacent to the compose file) is an interpolation source only;
        // per-service env_file entries are container inputs and are handled later in ParseService.
        var env = LoadDotEnv(Path.Combine(Path.GetDirectoryName(composePath)!, ".env"));
        var raw = File.ReadAllText(composePath);
        string expanded;
        try
        {
            expanded = VariableInterpolator.Expand(
                raw, env, strict: false, environmentOverrides: environmentOverrides);
        }
        catch (InvalidOperationException exception)
        {
            // Interpolation runs before parsing, so only the document path is meaningful here.
            throw new ComposeValidationException(
                composePath, "$", $"interpolation failed: {exception.Message}", innerException: exception);
        }
        try
        {
            RejectUnsupportedMergeTags(expanded, composePath);
            var deserializer = new DeserializerBuilder().Build();
            var root = deserializer.Deserialize<Dictionary<object, object?>>(expanded)
                       ?? throw new ComposeValidationException(composePath, "$", "the document is empty.");

            if (mergeBasePath is not null)
                NormalizeServiceListsForMerge(root, mergeBasePath);
            // Provenance is built from the deserialized tree, so every member and list index gets a path.
            return new LoadedDocument(root, BuildProvenance(root, composePath));
        }
        catch (YamlException exception)
        {
            // YamlDotNet coordinates are preserved verbatim so callers can point at the exact node.
            throw new ComposeValidationException(
                composePath,
                "$",
                "the YAML document is malformed.",
                line: exception.Start.Line,
                column: exception.Start.Column,
                innerException: exception);
        }
    }

    private static void NormalizeServiceListsForMerge(Dictionary<object, object?> root, string mergeBasePath)
    {
        if (!TryGetValue(root, "services", out var servicesValue) || servicesValue is not Dictionary<object, object?> services)
            return;
        foreach (var serviceValue in services.Values)
        {
            if (serviceValue is not Dictionary<object, object?> service)
                continue;
            // The base and newly introduced lists never pass through MergeList.
            // Normalize them before recording provenance, including overlaps exposed by ranges.
            if (service.TryGetValue("volumes", out var mounts) && mounts is List<object?> { Count: > 1 } entries)
                service["volumes"] = NormalizeVolumeTargets(entries, mergeBasePath);

            if (!TryGetValue(service, "ports", out var portsValue) || portsValue is not List<object?> ports)
                continue;
            var expanded = new List<object?>();
            var positions = new Dictionary<string, int>(StringComparer.Ordinal);

            void AddPort(ComposePort port, object? entry)
            {
                var key = PortMergeKey([port]);
                if (positions.TryGetValue(key, out var index))
                    expanded[index] = entry;
                else
                {
                    positions.Add(key, expanded.Count);
                    expanded.Add(entry);
                }
            }

            foreach (var item in ports)
            {
                try
                {
                    var parsed = ComposePortParser.Parse(item);
                    if (parsed.Count == 1)
                    {
                        AddPort(parsed[0], item);
                        continue;
                    }
                    foreach (var port in parsed)
                    {
                        var entry = new Dictionary<object, object?>
                        {
                            ["target"] = port.ContainerPort.Split('/')[0],
                            ["protocol"] = port.Protocol
                        };
                        if (port.HostPort is not null) entry["published"] = port.HostPort;
                        if (port.HostIp is not null) entry["host_ip"] = port.HostIp;
                        if (port.Name is not null) entry["name"] = port.Name;
                        AddPort(port, entry);
                    }
                }
                catch (PortParseException)
                {
                    // An invalid declaration cannot replace or disappear behind a valid one.
                    expanded.Add(item);
                }
            }
            service["ports"] = expanded;
        }
    }

    /// <summary>
    /// Validates the merged document and maps it onto the typed project model.
    /// Top-level networks/secrets/configs reduce to name lists; service maps become
    /// <see cref="ServiceDefinition"/> instances.
    /// </summary>
    private ComposeProject ParseProject(
        string composePath,
        Dictionary<object, object?> root,
        IReadOnlyDictionary<string, string> provenance)
    {
        // Stage: structural validation first (so bad shapes fail with provenance), then model mapping.
        var validation = new ValidationContext(composePath, provenance);
        ValidateProject(root, validation);
        var diagnostics = CollectProjectDiagnostics(root, validation);
        var servicesMap = (Dictionary<object, object?>)root["services"]!;

        var volumes = ReadVolumeDefinitions(root, validation);
        var networks = ParseNameList(root, "networks");
        var secrets = ParseNameList(root, "secrets");
        var configs = ParseNameList(root, "configs");
        var extensions = ParseExtensions(root);

        var services = new List<ServiceDefinition>();
        var publishedPortRanges = new List<ComposeProjectDiagnostic>();
        foreach (var (serviceNameObj, serviceValue) in servicesMap)
        {
            var serviceName = serviceNameObj.ToString()!;
            var map = (Dictionary<object, object?>)serviceValue!;

            var servicePath = $"services.{serviceName}";
            var serviceContext = validation.ForService(serviceName, servicePath, AppendPathSegment("services", serviceName));
            var mounts = ReadMounts(map, servicePath, serviceContext);
            var dependencies = ReadDependencies(map, servicePath, serviceContext);
            services.Add(ParseService(serviceName, map, composePath, dependencies.Names) with
            {
                Mounts = mounts,
                DependencyOptions = dependencies.Options
            });
            if (TryGetValue(map, "ports", out var portsValue) && portsValue is List<object?> ports)
            {
                for (var index = 0; index < ports.Count; index++)
                {
                    if (ComposePortParser.Parse(ports[index]).All(port => port.HostPort?.Contains('-') != true)) continue;
                    var portPath = $"{servicePath}.ports[{index}]";
                    publishedPortRanges.Add(new ComposeProjectDiagnostic(serviceContext.SourceFor(portPath), portPath,
                        serviceName, "unsupported-field", "Windows Docker NAT does not support a published range for one target port."));
                }
            }
        }

        return new ComposeProject(
            Path.GetDirectoryName(composePath)!,
            services,
            volumes.Keys.ToList(),
            networks,
            secrets,
            configs,
            extensions)
        {
            ComposeFilePath = composePath,
            VolumeDefinitions = volumes,
            Diagnostics = diagnostics,
            PublishedPortRanges = publishedPortRanges
        };
    }

    private static readonly HashSet<string> KnownProjectFields = new(StringComparer.Ordinal)
    {
        "name", "version", "services", "volumes", "networks", "secrets", "configs"
    };

    private static readonly HashSet<string> KnownServiceFields = new(StringComparer.Ordinal)
    {
        "image", "build", "container_name", "command", "entrypoint", "environment", "env_file", "ports",
        "volumes", "restart", "healthcheck", "depends_on", "networks", "extra_hosts", "privileged",
        "network_mode", "ipc", "shm_size", "profiles", "deploy", "secrets", "configs", "labels", "logging",
        "hostname", "domainname", "user", "working_dir", "tty", "stdin_open", "stop_signal", "stop_grace_period",
        "read_only", "tmpfs", "cap_add", "cap_drop", "devices", "sysctls", "security_opt", "init", "platform",
        "pull_policy", "dns", "dns_search", "pid", "mac_address", "cgroup_parent", "extends", "develop", "links",
        "cpu_shares", "cpu_quota", "cpuset", "mem_limit", "memswap_limit", "mem_reservation", "oom_kill_disable",
        "oom_score_adj", "group_add", "annotations"
    };

    private static readonly HashSet<string> UnsupportedServiceFields = new(StringComparer.Ordinal)
    {
        "secrets", "configs", "logging", "stop_signal", "stop_grace_period", "sysctls",
        "pull_policy", "dns", "dns_search", "links", "cpu_quota", "oom_kill_disable", "oom_score_adj",
        "annotations", "extends", "develop"
    };

    private static readonly HashSet<string> KnownBuildFields = new(StringComparer.Ordinal)
    {
        "context", "dockerfile", "args", "cache_from", "cache_to", "target", "tags", "labels",
        "network", "extra_hosts", "privileged", "shm_size", "platforms", "pull", "no_cache",
        "context_directory", "secrets", "ssh", "additional_contexts"
    };

    private static IReadOnlyList<ComposeProjectDiagnostic> CollectProjectDiagnostics(
        Dictionary<object, object?> root,
        ValidationContext context)
    {
        var diagnostics = new List<ComposeProjectDiagnostic>();
        foreach (var (keyNode, value) in root)
        {
            var key = keyNode.ToString() ?? string.Empty;
            if (key == "name" && IsMeaningful(value))
            {
                AddDiagnostic(diagnostics, context, "name", null,
                    "partially-supported-field", "The project name is supplied by ComposeProjectContext and this field does not change resource labels.");
                continue;
            }

            if (!KnownProjectFields.Contains(key) && !key.StartsWith("x-", StringComparison.Ordinal) && IsMeaningful(value))
            {
                AddDiagnostic(diagnostics, context, AppendPathSegment(string.Empty, key), null,
                    "unsupported-field", "This project field is not recognized and has no engine behavior.");
            }
        }

        var services = (Dictionary<object, object?>)root["services"]!;
        var projectNetworks = ParseNameList(root, "networks");
        foreach (var (nameNode, value) in services)
        {
            var serviceName = nameNode.ToString() ?? string.Empty;
            var displayPath = $"services.{serviceName}";
            var serviceContext = context.ForService(
                serviceName, displayPath, AppendPathSegment("services", serviceName));
            if (value is not Dictionary<object, object?> service)
                continue;

            foreach (var (keyNode, fieldValue) in service)
            {
                var key = keyNode.ToString() ?? string.Empty;
                var path = $"{displayPath}.{key}";
                if (!KnownServiceFields.Contains(key) && !key.StartsWith("x-", StringComparison.Ordinal) && IsMeaningful(fieldValue))
                {
                    AddDiagnostic(diagnostics, serviceContext,
                        AppendPathSegment(serviceContext.DisplayServicePath!, key), serviceName,
                        "unsupported-field", "This service field is not recognized and has no engine behavior.");
                    continue;
                }

                if (UnsupportedServiceFields.Contains(key) && IsMeaningful(fieldValue) &&
                    !IsDefaultUnsupportedFieldValue(key, fieldValue))
                {
                    var diagnosticPath = GetUnsupportedFieldDiagnosticPath(serviceContext, path, fieldValue);
                    AddDiagnostic(diagnostics, serviceContext, diagnosticPath, serviceName,
                        "unsupported-field", "This service field is retained or parsed but is not applied to Docker resources.");
                }

                if (key == "platform" && IsMeaningful(fieldValue))
                {
                    var unapplied = IsServicePlatformUnapplied(service);
                    AddDiagnostic(diagnostics, serviceContext, path, serviceName,
                        unapplied ? "unsupported-field" : "partially-supported-field",
                        "The service platform is not applied to image pulls or container creation.");
                }
            }

            AddPartialDiagnostics(service, projectNetworks, serviceName, displayPath, serviceContext, diagnostics);
        }

        AddProjectResourceDiagnostics(root, "networks", context, diagnostics);
        AddUnappliedProjectResourceDiagnostics(root, "secrets", context, diagnostics);
        AddUnappliedProjectResourceDiagnostics(root, "configs", context, diagnostics);

        return diagnostics;
    }

    private static void AddPartialDiagnostics(
        Dictionary<object, object?> service,
        IReadOnlyList<string> projectNetworks,
        string serviceName,
        string servicePath,
        ValidationContext context,
        List<ComposeProjectDiagnostic> diagnostics)
    {
        if (TryGetValue(service, "init", out var init) && IsFalse(init))
            AddDiagnostic(diagnostics, context, $"{servicePath}.init", serviceName,
                "partially-supported-field", "Explicitly disabling init is not applied; the daemon default is used.");

        foreach (var field in new[] { "command", "entrypoint" })
        {
            if (TryGetValue(service, field, out var command) &&
                (command is string { Length: 0 } || command is List<object?> { Count: 0 }))
                AddDiagnostic(diagnostics, context, $"{servicePath}.{field}", serviceName,
                    "partially-supported-field", "An explicit empty command does not clear the image default.");
            else if (command is string { Length: > 0 })
                AddDiagnostic(diagnostics, context, $"{servicePath}.{field}", serviceName,
                    "partially-supported-field", "Scalar commands are passed as one argument instead of shell-split arguments.");
        }

        if (TryGetValue(service, "depends_on", out var dependencies) && dependencies is Dictionary<object, object?> dependencyMap)
        {
            foreach (var (dependencyName, dependencyValue) in dependencyMap)
            {
                if (dependencyValue is not Dictionary<object, object?> options) continue;
                var path = AppendPathSegment($"{servicePath}.depends_on", dependencyName.ToString()!);
                foreach (var (field, fieldValue) in options)
                {
                    var key = field.ToString()!;
                    if (key is "condition" or "required" or "restart" ||
                        key.StartsWith("x-", StringComparison.Ordinal) || !IsMeaningful(fieldValue))
                        continue;
                    AddDiagnostic(diagnostics, context, AppendPathSegment(path, key), serviceName,
                        "unsupported-field", "This dependency option is not applied.");
                }
            }
        }

        if (TryGetValue(service, "environment", out var environment))
        {
            if (environment is List<object?> environmentList)
            {
                for (var i = 0; i < environmentList.Count; i++)
                {
                    if (environmentList[i] is string entry && !string.IsNullOrWhiteSpace(entry) && !entry.Contains('='))
                        AddDiagnostic(diagnostics, context, $"{servicePath}.environment[{i}]", serviceName,
                            "partially-supported-field", "Environment passthrough is not resolved from the calling process; use an explicit value.");
                }
            }
            else if (environment is Dictionary<object, object?> environmentMap)
            {
                foreach (var (name, value) in environmentMap)
                {
                    if (value is null)
                        AddDiagnostic(diagnostics, context, AppendPathSegment($"{servicePath}.environment", name.ToString()!), serviceName,
                            "partially-supported-field", "Environment passthrough is not resolved from the calling process; use an explicit value.");
                }
            }
        }

        if (TryGetValue(service, "env_file", out var envFiles) && envFiles is List<object?> envFileList)
        {
            for (var i = 0; i < envFileList.Count; i++)
            {
                if (envFileList[i] is Dictionary<object, object?>)
                    AddDiagnostic(diagnostics, context, $"{servicePath}.env_file[{i}]", serviceName,
                        "partially-supported-field", "Long-form environment file options are not applied; use short syntax.");
            }
        }

        if (TryGetValue(service, "deploy", out var deployValue) && deployValue is Dictionary<object, object?> deploy)
        {
            if (GetInt(deploy, "replicas") > 1 &&
                TryGetValue(service, "container_name", out var containerName) && IsMeaningful(containerName))
            {
                var namePath = $"{servicePath}.container_name";
                var replicasPath = $"{servicePath}.deploy.replicas";
                var path = context.SourceFor(namePath) == context.SourceFor(servicePath) &&
                           context.SourceFor(replicasPath) != context.SourceFor(servicePath)
                    ? replicasPath : namePath;
                AddDiagnostic(diagnostics, context, path, serviceName,
                    "partially-supported-field", "A custom container name is not used when the service has multiple replicas.");
            }

            foreach (var (field, value) in deploy)
            {
                var deployField = field.ToString() ?? string.Empty;
                if (deployField != "replicas" && !deployField.StartsWith("x-", StringComparison.Ordinal) &&
                    IsMeaningful(value))
                    AddDiagnostic(diagnostics, context, $"{servicePath}.deploy.{field}", serviceName,
                        "partially-supported-field", "Only deploy.replicas affects service operations.");
            }
        }

        if (TryGetValue(service, "build", out var buildValue) && buildValue is Dictionary<object, object?> build &&
            TryGetValue(build, "cache_to", out var cacheTo) && IsMeaningful(cacheTo))
        {
            AddDiagnostic(diagnostics, context, $"{servicePath}.build.cache_to", serviceName,
                "partially-supported-field", "Build cache export is not applied.");
        }

        if (TryGetValue(service, "build", out buildValue) && buildValue is Dictionary<object, object?> buildOptions)
        {
            if (TryGetValue(buildOptions, "platforms", out var platforms) && platforms is List<object?> platformList && platformList.Count > 1)
                AddDiagnostic(diagnostics, context, $"{servicePath}.build.platforms", serviceName,
                    "partially-supported-field", "Docker Engine build requests support one platform at a time.");

            foreach (var field in new[] { "secrets", "ssh", "additional_contexts", "privileged" })
            {
                if (TryGetValue(buildOptions, field, out var value) && IsMeaningful(value) &&
                    !(field == "privileged" && IsFalse(value)))
                    AddDiagnostic(diagnostics, context, $"{servicePath}.build.{field}", serviceName,
                        field == "privileged" ? "partially-supported-field" : "unsupported-field",
                        field == "privileged"
                            ? "This build option is retained but not applied to Docker."
                            : "This build option is not retained by the loader or applied to Docker.");
            }

            foreach (var (fieldNode, value) in buildOptions)
            {
                var field = fieldNode.ToString() ?? string.Empty;
                if (!KnownBuildFields.Contains(field) && !field.StartsWith("x-", StringComparison.Ordinal) &&
                    IsMeaningful(value))
                    AddDiagnostic(diagnostics, context,
                        AppendPathSegment($"{servicePath}.build", field), serviceName,
                        "unsupported-field", "This build option is not retained by the loader or applied to Docker.");
            }
        }

        if (TryGetValue(service, "healthcheck", out var healthcheckValue) &&
            healthcheckValue is Dictionary<object, object?> healthcheck)
        {
            if (TryGetValue(healthcheck, "start_interval", out var startInterval) && IsMeaningful(startInterval))
                AddDiagnostic(diagnostics, context, $"{servicePath}.healthcheck.start_interval", serviceName,
                    "unsupported-field", "Health check start_interval is not retained or applied.");

            foreach (var (keyNode, value) in healthcheck)
            {
                var key = keyNode.ToString() ?? string.Empty;
                if (key is not ("test" or "interval" or "timeout" or "start_period" or "start_interval" or "retries" or "disable") &&
                    !key.StartsWith("x-", StringComparison.Ordinal) && IsMeaningful(value))
                    AddDiagnostic(diagnostics, context, AppendPathSegment($"{servicePath}.healthcheck", key), serviceName,
                        "unsupported-field", "This health check field is not retained or applied.");
            }
        }

        foreach (var field in new[] { "network_mode", "ipc", "pid" })
        {
            if (TryGetValue(service, field, out var mode) && mode is string modeText &&
                modeText.StartsWith("service:", StringComparison.Ordinal))
                AddDiagnostic(diagnostics, context, $"{servicePath}.{field}", serviceName,
                    "partially-supported-field", "Service-container references are not resolved to a service container.");
        }

        if (TryGetValue(service, "extra_hosts", out var extraHosts) && extraHosts is Dictionary<object, object?> hostMap && hostMap.Count > 0)
            AddDiagnostic(diagnostics, context, $"{servicePath}.extra_hosts", serviceName,
                "partially-supported-field", "Mapping syntax loses host addresses and is not supported.");

        if (projectNetworks.Count > 0 &&
            !string.Equals(projectNetworks[0], "default", StringComparison.OrdinalIgnoreCase) &&
            GetStringList(service, "networks").Count == 0 && GetString(service, "network_mode") is null)
        {
            AddDiagnostic(diagnostics, context, $"{servicePath}.networks", serviceName,
                "partially-supported-field", "Services without an explicit network attach to the first project network instead of the implicit default network.");
        }

        if (TryGetValue(service, "networks", out var networks) && networks is List<object?> networkList && networkList.Count > 1)
        {
            AddDiagnostic(diagnostics, context, $"{servicePath}.networks", serviceName,
                "partially-supported-field", "Only the first declared network is attached to the service.");
        }

        if (networks is Dictionary<object, object?> networkMap)
        {
            if (networkMap.Count > 1)
                AddDiagnostic(diagnostics, context, $"{servicePath}.networks", serviceName,
                    "partially-supported-field", "Only the first declared network is attached to the service.");

            foreach (var (networkName, options) in networkMap)
            {
                if (IsMeaningfulWithoutExtensions(options))
                    AddDiagnostic(diagnostics, context, AppendPathSegment($"{servicePath}.networks", networkName.ToString()!), serviceName,
                        "partially-supported-field", "Per-network options and multiple network attachments are not applied.");
            }
        }

        if (TryGetValue(service, "devices", out var devices) && devices is List<object?> deviceList)
        {
            for (var i = 0; i < deviceList.Count; i++)
            {
                if (deviceList[i] is string device && device.Count(character => character == ':') >= 2)
                    AddDiagnostic(diagnostics, context, $"{servicePath}.devices[{i}]", serviceName,
                        "partially-supported-field", "Device permission suffixes are not modeled correctly.");
            }
        }
    }

    private static void AddProjectResourceDiagnostics(
        Dictionary<object, object?> root,
        string section,
        ValidationContext context,
        List<ComposeProjectDiagnostic> diagnostics)
    {
        if (!TryGetValue(root, section, out var value) || value is not Dictionary<object, object?> resources)
            return;

        foreach (var (name, definition) in resources)
        {
            var path = GetResourceDiagnosticPath(AppendPathSegment(section, name.ToString()!), definition, context);
            if (path is not null)
                AddDiagnostic(diagnostics, context, path, null,
                    "partially-supported-field", "Only the resource name is retained; resource options are not applied.");
        }
    }

    private static bool IsServicePlatformUnapplied(Dictionary<object, object?> service)
    {
        if (!TryGetValue(service, "build", out var build) || !IsMeaningful(build))
            return true;

        return build is Dictionary<object, object?> buildOptions &&
               TryGetValue(buildOptions, "platforms", out var platforms) && IsMeaningful(platforms);
    }

    private static string GetUnsupportedFieldDiagnosticPath(
        ValidationContext context,
        string path,
        object? value)
    {
        var source = context.SourceFor(path);
        return FindMeaningfulDescendantPaths(path, value)
            .FirstOrDefault(descendant => context.SourceFor(descendant) != source) ?? path;
    }

    private static IEnumerable<string> FindMeaningfulDescendantPaths(string path, object? value)
    {
        switch (value)
        {
            case Dictionary<object, object?> map:
                foreach (var (key, child) in map)
                {
                    foreach (var descendant in FindMeaningfulDescendantPaths(
                                 AppendPathSegment(path, key.ToString() ?? string.Empty), child))
                        yield return descendant;
                }
                break;
            case List<object?> list:
                for (var i = 0; i < list.Count; i++)
                {
                    foreach (var descendant in FindMeaningfulDescendantPaths($"{path}[{i}]", list[i]))
                        yield return descendant;
                }
                break;
            default:
                if (IsMeaningful(value))
                    yield return path;
                break;
        }
    }

    private static bool IsDefaultUnsupportedFieldValue(string field, object? value)
    {
        if (field is "privileged" or "oom_kill_disable")
            return IsFalse(value);
        if (field is not ("cpu_quota" or "oom_score_adj"))
            return false;

        return value switch
        {
            byte number => number == 0,
            sbyte number => number == 0,
            short number => number == 0,
            ushort number => number == 0,
            int number => number == 0,
            uint number => number == 0,
            long number => number == 0,
            ulong number => number == 0,
            float number => number == 0,
            double number => number == 0,
            decimal number => number == 0,
            string text => decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var number) && number == 0,
            _ => false
        };
    }

    /// <summary>
    /// Selects a resource diagnostic path from unapplied options, retaining the resource path
    /// when those options share its source. Default values and extensions cannot change attribution.
    /// </summary>
    private static string? GetResourceDiagnosticPath(
        string path, object? definition, ValidationContext context)
    {
        if (definition is not Dictionary<object, object?> options)
            return IsMeaningful(definition) ? path : null;

        var source = context.SourceFor(path);
        var hasUnappliedOption = false;
        foreach (var (key, value) in options)
        {
            if (IsExtensionField(key) ||
                (Equals(key.ToString(), "external") && IsFalse(value)) ||
                !IsMeaningful(value))
                continue;

            hasUnappliedOption = true;
            var optionPath = GetUnsupportedFieldDiagnosticPath(context, AppendPathSegment(path, key.ToString()!), value);
            if (context.SourceFor(optionPath) != source)
                return optionPath;
        }

        return hasUnappliedOption ? path : null;
    }

    private static bool IsMeaningfulWithoutExtensions(object? value) => value switch
    {
        Dictionary<object, object?> map => map.Any(option =>
            !IsExtensionField(option.Key) && IsMeaningful(option.Value)),
        _ => IsMeaningful(value)
    };

    private static bool IsExtensionField(object key) =>
        (key.ToString() ?? string.Empty).StartsWith("x-", StringComparison.Ordinal);

    private static bool IsFalse(object? value) => value switch
    {
        bool boolean => !boolean,
        string text => bool.TryParse(text, out var parsed) && !parsed,
        _ => false
    };

    private static void AddUnappliedProjectResourceDiagnostics(
        Dictionary<object, object?> root,
        string section,
        ValidationContext context,
        List<ComposeProjectDiagnostic> diagnostics)
    {
        if (!TryGetValue(root, section, out var value) || value is not Dictionary<object, object?> resources)
            return;

        foreach (var (name, definition) in resources)
        {
            var path = GetResourceDiagnosticPath(AppendPathSegment(section, name.ToString()!), definition, context);
            if (path is not null)
                AddDiagnostic(diagnostics, context, path, null,
                    "unsupported-field", "Project resources are named in the loaded model but are not provisioned or mounted.");
        }
    }

    private static void AddDiagnostic(
        List<ComposeProjectDiagnostic> diagnostics,
        ValidationContext context,
        string path,
        string? serviceName,
        string code,
        string message)
    {
        diagnostics.Add(new ComposeProjectDiagnostic(context.SourceFor(path), path, serviceName, code, message));
    }

    private static bool IsMeaningful(object? value) => value switch
    {
        null => false,
        bool boolean => boolean,
        string text => text.Length > 0,
        Dictionary<object, object?> map => map.Values.Any(IsMeaningful),
        List<object?> list => list.Any(IsMeaningful),
        _ => true
    };

    /// <summary>A deserialized YAML document with its source provenance map.</summary>
    /// <param name="Root">Deserialized YAML mapping tree.</param>
    /// <param name="Provenance">Property path to source Compose file mapping for diagnostics.</param>
    private sealed record LoadedDocument(
        Dictionary<object, object?> Root,
        Dictionary<string, string> Provenance);

    /// <summary>
    /// Validation state that resolves a property path back to the Compose file that contributed it,
    /// so errors name the overlay file when an overlay introduced the bad value.
    /// </summary>
    private sealed record ValidationContext(
        string PrimarySource,
        IReadOnlyDictionary<string, string> Provenance,
        string? ServiceName = null,
        string? DisplayServicePath = null,
        string? ProvenanceServicePath = null)
    {
        /// <summary>
        /// Returns the source file for a display path, walking up list indices and members
        /// until a recorded path is found; falls back to the primary file.
        /// </summary>
        public string SourceFor(string path)
        {
            // Strip trailing [index] / .member segments until a recorded path is found;
            // unrecorded detail inherits the source of its nearest recorded ancestor.
            var candidate = ToProvenancePath(path);
            while (!string.IsNullOrEmpty(candidate))
            {
                if (Provenance.TryGetValue(candidate, out var source))
                    return source;

                var list = candidate.LastIndexOf('[');
                var member = candidate.LastIndexOf('.');
                candidate = list > member ? candidate[..list] : member >= 0 ? candidate[..member] : string.Empty;
            }

            return PrimarySource;
        }

        /// <summary>
        /// Narrows the context to one service. Display and provenance paths diverge when the
        /// service name needs escaping in provenance keys (dots, quotes, and similar).
        /// </summary>
        public ValidationContext ForService(
            string serviceName,
            string displayServicePath,
            string provenanceServicePath) => this with
            {
                ServiceName = serviceName,
                DisplayServicePath = displayServicePath,
                ProvenanceServicePath = provenanceServicePath
            };

        private string ToProvenancePath(string displayPath)
        {
            if (DisplayServicePath is null || ProvenanceServicePath is null ||
                !displayPath.StartsWith(DisplayServicePath, StringComparison.Ordinal))
            {
                return displayPath;
            }

            var suffix = displayPath[DisplayServicePath.Length..];
            return suffix.Length == 0 || suffix[0] is '.' or '['
                ? $"{ProvenanceServicePath}{suffix}"
                : displayPath;
        }
    }

    /// <summary>
    /// Records which Compose file contributed each property path in a single document,
    /// using <c>.</c> members, <c>[index]</c> list items, and <c>["key"]</c> for escaped keys.
    /// </summary>
    private static Dictionary<string, string> BuildProvenance(
        Dictionary<object, object?> root,
        string composePath)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal) { ["$"] = composePath };
        AddProvenance(root, string.Empty, composePath, result);
        return result;
    }

    private static void AddProvenance(
        object? node,
        string path,
        string composePath,
        Dictionary<string, string> result)
    {
        // Depth-first walk: each map member and list index records its own path, then recurses
        // so nested values get full paths rather than inheriting only the root entry.
        switch (node)
        {
            case Dictionary<object, object?> map:
                foreach (var (key, value) in map)
                {
                    var memberPath = AppendPathSegment(path, key.ToString()!);
                    result[memberPath] = composePath;
                    AddProvenance(value, memberPath, composePath, result);
                }
                break;
            case List<object?> list:
                for (var index = 0; index < list.Count; index++)
                {
                    var itemPath = $"{path}[{index}]";
                    result[itemPath] = composePath;
                    AddProvenance(list[index], itemPath, composePath, result);
                }
                break;
        }
    }

    /// <summary>
    /// Rebuilds provenance after an overlay merge: overlay-contributed nodes are re-attributed
    /// to the overlay file so later diagnostics name the file that introduced the value.
    /// </summary>
    private static Dictionary<string, string> MergeProvenance(
        Dictionary<object, object?> baseDocument,
        Dictionary<object, object?> overlay,
        Dictionary<object, object?> mergedDocument,
        IReadOnlyDictionary<string, string> baseProvenance,
        IReadOnlyDictionary<string, string> overlayProvenance)
    {
        var result = new Dictionary<string, string>(baseProvenance, StringComparer.Ordinal);
        ApplyOverlayProvenance(
            baseDocument, overlay, mergedDocument, string.Empty, result, overlayProvenance);
        return result;
    }

    private static void ApplyOverlayProvenance(
        Dictionary<object, object?> baseMap,
        Dictionary<object, object?> overlayMap,
        Dictionary<object, object?> mergedMap,
        string path,
        Dictionary<string, string> result,
        IReadOnlyDictionary<string, string> overlayProvenance)
    {
        foreach (var (keyNode, overlayValue) in overlayMap)
        {
            var key = keyNode.ToString()!;
            var memberPath = AppendPathSegment(path, key);
            TryGetValue(mergedMap, key, out var mergedValue);
            if (!TryGetValue(baseMap, key, out var baseValue))
            {
                // Key only in the overlay: the overlay owns the whole subtree.
                ReplaceProvenance(result, overlayProvenance, memberPath, memberPath);
                continue;
            }

            // Shared maps recurse so nested overlay changes are re-attributed node by node.
            if (baseValue is Dictionary<object, object?> baseChild &&
                overlayValue is Dictionary<object, object?> overlayChild &&
                mergedValue is Dictionary<object, object?> mergedChild)
            {
                ApplyOverlayProvenance(
                    baseChild, overlayChild, mergedChild, memberPath, result, overlayProvenance);
                continue;
            }

            if (baseValue is List<object?> &&
                overlayValue is List<object?> overlayList &&
                mergedValue is List<object?> mergedList &&
                !ReplacementListFields.Contains(GetLeaf(memberPath)) &&
                !memberPath.EndsWith(".healthcheck.test", StringComparison.Ordinal))
            {
                // Merged lists interleave entries from both files, so overlay indices must be
                // remapped onto merged indices via the same merge key MergeList uses.
                for (var overlayIndex = 0; overlayIndex < overlayList.Count; overlayIndex++)
                {
                    var keyValue = GetListMergeKey(overlayList[overlayIndex], memberPath);
                    var mergedIndex = mergedList.FindIndex(item =>
                        string.Equals(GetListMergeKey(item, memberPath), keyValue, StringComparison.Ordinal));
                    if (mergedIndex >= 0)
                    {
                        ReplaceProvenance(
                            result,
                            overlayProvenance,
                            $"{memberPath}[{overlayIndex}]",
                            $"{memberPath}[{mergedIndex}]");
                    }
                }
                continue;
            }

            // Scalar replacement, shape change, or wholesale-replace list: overlay takes the path.
            ReplaceProvenance(result, overlayProvenance, memberPath, memberPath);
        }
    }

    /// <summary>
    /// Replaces provenance at (and below) <paramref name="targetPrefix"/> with the overlay
    /// entries at (and below) <paramref name="sourcePrefix"/>, rebasing path suffixes.
    /// </summary>
    private static void ReplaceProvenance(
        Dictionary<string, string> target,
        IReadOnlyDictionary<string, string> source,
        string sourcePrefix,
        string targetPrefix)
    {
        // Drop stale entries under the target first, then rebase overlay paths onto the merged tree.
        foreach (var key in target.Keys
                     .Where(key => IsPathAtOrBelow(key, targetPrefix))
                     .ToList())
        {
            target.Remove(key);
        }

        foreach (var (path, composePath) in source.Where(pair => IsPathAtOrBelow(pair.Key, sourcePrefix)))
        {
            var suffix = path[sourcePrefix.Length..];
            target[$"{targetPrefix}{suffix}"] = composePath;
        }
    }

    private static bool IsPathAtOrBelow(string path, string prefix)
        => string.Equals(path, prefix, StringComparison.Ordinal) ||
           path.StartsWith($"{prefix}.", StringComparison.Ordinal) ||
           path.StartsWith($"{prefix}[", StringComparison.Ordinal);

    /// <summary>
    /// Appends a path segment, using <c>["escaped"]</c> form for keys that are not plain
    /// identifiers so dotted service names cannot masquerade as nested members in provenance paths.
    /// </summary>
    private static string AppendPathSegment(string path, string segment)
    {
        if (segment.Length > 0 && segment.All(character => char.IsLetterOrDigit(character) || character is '_' or '-'))
            return string.IsNullOrEmpty(path) ? segment : $"{path}.{segment}";

        var escaped = segment.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);
        return $"{path}[\"{escaped}\"]";
    }

    /// <summary>
    /// Structural validation of the project root: requires a services mapping and checks each
    /// service has an image or build. Runs before typed parsing so malformed shapes fail with
    /// provenance-rich diagnostics rather than cast errors.
    /// </summary>
    private static void ValidateProject(Dictionary<object, object?> root, ValidationContext context)
    {
        // Require services first; without it the per-service walk below has nothing to anchor on.
        if (!TryGetValue(root, "services", out var servicesValue))
            throw Validation(context, "services", "the required services mapping is missing.");
        if (servicesValue is not Dictionary<object, object?> services)
            throw Validation(context, "services", $"expected a YAML mapping, but found {DescribeNode(servicesValue)}.");

        // Top-level resource sections only need to be mappings when present.
        ValidateMountMap(root, "volumes", "volumes", context);
        foreach (var projectMap in new[] { "networks", "secrets", "configs" })
            ValidateOptionalMap(root, projectMap, projectMap, context);

        foreach (var (nameNode, serviceValue) in services)
        {
            var serviceName = nameNode.ToString() ?? string.Empty;
            var servicePath = $"services.{serviceName}";
            // Display path stays readable while the provenance path escapes odd service names.
            var serviceContext = context.ForService(
                serviceName,
                servicePath,
                AppendPathSegment("services", serviceName));
            if (serviceValue is not Dictionary<object, object?> service)
                throw Validation(serviceContext, servicePath, $"expected a YAML mapping, but found {DescribeNode(serviceValue)}.");

            ValidateService(service, servicePath, serviceContext);
        }
    }

    /// <summary>
    /// Validates one service's field shapes and typed values (durations, byte sizes, booleans).
    /// Reports the deepest provenance-owned path so multi-file loads blame the right file.
    /// </summary>
    private static void ValidateService(
        Dictionary<object, object?> service,
        string path,
        ValidationContext context)
    {
        // Stage 1: presence rules (image/build) and top-level field shapes.
        ValidateOptionalScalar(service, "image", $"{path}.image", context);
        ValidateBuild(service, path, context);
        ValidateOptionalScalar(service, "restart", $"{path}.restart", context);
        var restart = GetString(service, "restart");
        if (restart?.Contains(':') == true)
        {
            var parts = restart.Split(':');
            if (parts.Length != 2 || !parts[0].Equals("on-failure", StringComparison.OrdinalIgnoreCase) ||
                !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out _))
                throw Validation(context, $"{path}.restart",
                    "restart retry count must use 'on-failure:N' with N between 0 and 2147483647.");
        }

        var hasImage = TryGetValue(service, "image", out var image) && image is not null;
        var hasBuild = TryGetValue(service, "build", out var build) && build is not null;
        if (!hasImage && !hasBuild)
        {
            var imagePath = $"{path}.image";
            var buildPath = $"{path}.build";
            var serviceSource = context.SourceFor(path);
            // If an overlay owns the image/build path (it replaced or removed the base value),
            // point at that path instead of the service root so the overlay is blamed.
            var failurePath = context.SourceFor(imagePath) != serviceSource
                ? imagePath
                : context.SourceFor(buildPath) != serviceSource
                    ? buildPath
                    : path;
            throw Validation(context, failurePath, "the service must specify either 'image' or 'build'.");
        }

        ValidateListOrMap(service, "environment", $"{path}.environment", context);
        ValidatePorts(service, path, context);
        ValidateOptionalMap(service, "deploy", $"{path}.deploy", context);
        ValidateOptionalMap(service, "healthcheck", $"{path}.healthcheck", context);
        ValidateOptionalMap(service, "logging", $"{path}.logging", context);
        ValidateScalarOrMap(service, "extends", $"{path}.extends", context);

        // Stage 2: nested blocks get shape checks and typed conversions one level at a time,
        // so a bad leaf reports its own provenance path rather than the parent map's.
        ValidateOptionalMapPath(service, "deploy", $"{path}.deploy", context, deploy =>
        {
            ValidateOptionalMap(deploy, "resources", $"{path}.deploy.resources", context);
            ValidateOptionalMap(deploy, "restart_policy", $"{path}.deploy.restart_policy", context);
            ValidateOptionalMap(deploy, "placement", $"{path}.deploy.placement", context);
            ValidateOptionalMap(deploy, "update_config", $"{path}.deploy.update_config", context);
            ValidateOptionalMap(deploy, "rollback_config", $"{path}.deploy.rollback_config", context);
            ValidateInteger(deploy, "replicas", $"{path}.deploy.replicas", context);

            ValidateOptionalMapPath(deploy, "resources", $"{path}.deploy.resources", context, resources =>
            {
                ValidateOptionalMap(resources, "limits", $"{path}.deploy.resources.limits", context);
                ValidateOptionalMap(resources, "reservations", $"{path}.deploy.resources.reservations", context);
                ValidateOptionalMapPath(resources, "limits", $"{path}.deploy.resources.limits", context, limits =>
                {
                    ValidateBytes(limits, "memory", $"{path}.deploy.resources.limits.memory", context);
                });
                ValidateOptionalMapPath(resources, "reservations", $"{path}.deploy.resources.reservations", context,
                    reservations => ValidateBytes(
                        reservations, "memory", $"{path}.deploy.resources.reservations.memory", context));
            });

            ValidateOptionalMapPath(deploy, "restart_policy", $"{path}.deploy.restart_policy", context, policy =>
            {
                ValidateInteger(policy, "max_retries", $"{path}.deploy.restart_policy.max_retries", context);
                ValidateDurations(policy, $"{path}.deploy.restart_policy", context, "delay", "window", "period");
            });
            ValidateOptionalMapPath(deploy, "update_config", $"{path}.deploy.update_config", context, update =>
            {
                ValidateDurations(update, $"{path}.deploy.update_config", context, "delay", "monitor");
                ValidateDouble(update, "max_failure_ratio", $"{path}.deploy.update_config.max_failure_ratio", context);
            });
            ValidateOptionalMapPath(deploy, "rollback_config", $"{path}.deploy.rollback_config", context, rollback =>
            {
                ValidateDurations(rollback, $"{path}.deploy.rollback_config", context, "delay", "monitor");
                ValidateDouble(rollback, "max_failure_ratio", $"{path}.deploy.rollback_config.max_failure_ratio", context);
            });
        });

        ValidateOptionalMapPath(service, "healthcheck", $"{path}.healthcheck", context, healthcheck =>
        {
            ValidateBoolean(healthcheck, "disable", $"{path}.healthcheck.disable", context);
            ValidateInteger(healthcheck, "retries", $"{path}.healthcheck.retries", context);
            ValidateDurations(healthcheck, $"{path}.healthcheck", context, "interval", "timeout", "start_period");
        });

        // Stage 3: flat service-level scalars checked as durations, byte sizes, or booleans.
        ValidateDurations(service, path, context, "stop_grace_period");
        foreach (var byteField in new[] { "shm_size", "mem_limit", "memswap_limit", "mem_reservation" })
            ValidateBytes(service, byteField, $"{path}.{byteField}", context);
        foreach (var booleanField in new[]
                 {
                     "privileged", "tty", "stdin_open", "read_only", "init", "oom_kill_disable"
                 })
            ValidateBoolean(service, booleanField, $"{path}.{booleanField}", context);
    }

    private static void ValidateBuild(Dictionary<object, object?> service, string path, ValidationContext context)
    {
        if (!TryGetValue(service, "build", out var build) || build is null)
            return;
        if (IsScalar(build))
            return;
        if (build is not Dictionary<object, object?> buildMap)
            throw Validation(context, $"{path}.build", $"expected a scalar or YAML mapping, but found {DescribeNode(build)}.");

        ValidateBoolean(buildMap, "privileged", $"{path}.build.privileged", context);
        ValidateBoolean(buildMap, "pull", $"{path}.build.pull", context);
        ValidateBoolean(buildMap, "no_cache", $"{path}.build.no_cache", context);
    }

    private static void ValidatePorts(Dictionary<object, object?> service, string path, ValidationContext context)
    {
        if (!TryGetValue(service, "ports", out var value) || value is null)
            return;
        var portsPath = $"{path}.ports";
        if (value is not List<object?> ports)
            throw Validation(context, portsPath, $"expected a YAML list, but found {DescribeNode(value)}.");

        if (ports.Count > 0 && GetString(service, "network_mode") == "host")
            throw Validation(context, portsPath, "port publishing cannot be combined with host network mode.");

        var bindings = new Dictionary<(string Protocol, string HostPort), List<ComposePort>>();
        for (var index = 0; index < ports.Count; index++)
        {
            var itemPath = $"{portsPath}[{index}]";
            try
            {
                var parsed = ComposePortParser.Parse(ports[index]);
                foreach (var port in parsed)
                {
                    if (port.HostPort is null or "0" || port.HostPort.Contains('-')) continue;
                    var key = (port.Protocol, port.HostPort);
                    if (!bindings.TryGetValue(key, out var previous))
                        bindings[key] = previous = [];
                    if (ComposePortParser.Conflicts(previous, port))
                        throw new PortParseException("", "host port conflicts with another binding in this service.");
                    previous.Add(port);
                }
            }
            catch (PortParseException exception)
            {
                throw Validation(context, itemPath + (ports[index] is Dictionary<object, object?> ? exception.Path : ""), exception.Message);
            }
        }
    }

    private static void ValidateOptionalMapPath(
        Dictionary<object, object?> map,
        string key,
        string path,
        ValidationContext context,
        Action<Dictionary<object, object?>> validate)
    {
        // Shape gate runs before the nested validator so a wrong type fails on the map path itself.
        if (!TryGetValue(map, key, out var value) || value is null)
            return;
        if (value is not Dictionary<object, object?> child)
            throw Validation(context, path, $"expected a YAML mapping, but found {DescribeNode(value)}.");
        validate(child);
    }

    private static void ValidateOptionalMap(
        Dictionary<object, object?> map,
        string key,
        string path,
        ValidationContext context)
        => ValidateOptionalMapPath(map, key, path, context, _ => { });

    private static void ValidateListOrMap(
        Dictionary<object, object?> map,
        string key,
        string path,
        ValidationContext context)
    {
        if (!TryGetValue(map, key, out var value) || value is null)
            return;
        if (value is not List<object?> && value is not Dictionary<object, object?>)
            throw Validation(context, path, $"expected a YAML list or mapping, but found {DescribeNode(value)}.");
    }

    private static void ValidateScalarOrMap(
        Dictionary<object, object?> map,
        string key,
        string path,
        ValidationContext context)
    {
        if (!TryGetValue(map, key, out var value) || value is null)
            return;
        if (!IsScalar(value) && value is not Dictionary<object, object?>)
            throw Validation(context, path, $"expected a scalar or YAML mapping, but found {DescribeNode(value)}.");
    }

    private static void ValidateOptionalScalar(
        Dictionary<object, object?> map,
        string key,
        string path,
        ValidationContext context)
    {
        if (TryGetValue(map, key, out var value) && value is not null && !IsScalar(value))
            throw Validation(context, path, $"expected a scalar, but found {DescribeNode(value)}.");
    }

    private static void ValidateDurations(
        Dictionary<object, object?> map,
        string parentPath,
        ValidationContext context,
        params string[] keys)
    {
        // Absent keys are fine; present values must be scalars the duration parser accepts.
        foreach (var key in keys)
        {
            if (!TryGetValue(map, key, out var value) || value is null)
                continue;
            var path = $"{parentPath}.{key}";
            if (!IsScalar(value) || !TryParseDuration(value.ToString(), out _))
                throw ConversionValidation(context, path, "a supported duration");
        }
    }

    private static void ValidateBytes(
        Dictionary<object, object?> map,
        string key,
        string path,
        ValidationContext context)
    {
        // Byte fields accept plain integers or k/m/g units; anything else is a conversion failure.
        if (!TryGetValue(map, key, out var value) || value is null)
            return;
        if (!IsScalar(value) || !TryParseBytes(value.ToString(), out _))
            throw ConversionValidation(context, path, "a supported byte value");
    }

    // Boolean/integer/double validators share one shape: missing is fine, present must be a
    // parseable scalar, and failures attach source + service via ConversionValidation.
    private static void ValidateBoolean(
        Dictionary<object, object?> map,
        string key,
        string path,
        ValidationContext context)
    {
        if (!TryGetValue(map, key, out var value) || value is null)
            return;
        if (!IsScalar(value) || !bool.TryParse(value.ToString(), out _))
            throw ConversionValidation(context, path, "a boolean value");
    }

    private static void ValidateInteger(
        Dictionary<object, object?> map,
        string key,
        string path,
        ValidationContext context)
    {
        if (!TryGetValue(map, key, out var value) || value is null)
            return;
        if (!IsScalar(value) || !int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            throw ConversionValidation(context, path, "an integer value");
    }

    private static void ValidateDouble(
        Dictionary<object, object?> map,
        string key,
        string path,
        ValidationContext context)
    {
        if (!TryGetValue(map, key, out var value) || value is null)
            return;
        if (!IsScalar(value) || !double.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            throw ConversionValidation(context, path, "a numeric value");
    }

    /// <summary>
    /// Builds a shape/type validation failure, attributing it to the provenance source of
    /// <paramref name="path"/> and attaching the service name when one is in scope.
    /// </summary>
    private static ComposeValidationException Validation(ValidationContext context, string path, string message)
        => new(context.SourceFor(path), path, message, context.ServiceName);

    /// <summary>
    /// Builds a scalar-conversion failure without exposing a potentially interpolated secret.
    /// </summary>
    private static ComposeValidationException ConversionValidation(
        ValidationContext context,
        string path,
        string expected)
    {
        var conversionException = new FormatException($"Value could not be converted to {expected}.");
        return new ComposeValidationException(
            context.SourceFor(path),
            path,
            $"Value is not {expected}.",
            context.ServiceName,
            innerException: conversionException);
    }

    private static bool IsScalar(object? value)
        => value is not Dictionary<object, object?> && value is not List<object?>;

    private static string DescribeNode(object? value) => value switch
    {
        null => "null",
        Dictionary<object, object?> => "a YAML mapping",
        List<object?> => "a YAML list",
        _ => $"scalar '{value}'"
    };

    /// <summary>
    /// Resolves a compose file name, falling back to the conventional names
    /// (<c>compose.yml</c>, <c>compose.yaml</c>, <c>docker-compose.yaml</c>, <c>docker-compose.yml</c>).
    /// </summary>
    private static string ResolveComposePath(string workingDirectory, string composeFileName)
    {
        // Exact name wins; only when it is missing do the conventional file names apply.
        var composePath = Path.GetFullPath(Path.Combine(workingDirectory, composeFileName));
        if (File.Exists(composePath)) return composePath;

        var candidates = new[] { "compose.yml", "compose.yaml", "docker-compose.yaml", "docker-compose.yml" };
        foreach (var candidate in candidates)
        {
            var path = Path.GetFullPath(Path.Combine(workingDirectory, candidate));
            if (File.Exists(path)) return path;
        }

        throw new FileNotFoundException("Compose file was not found.", composePath);
    }

    // Multi-file merge policy (docs/merge-semantics.md): the first file is the base and each
    // later file is an overlay. This is an incremental subset of Compose merge semantics, not
    // full Compose Specification compatibility. Mappings merge recursively — including
    // same-named services, which merge field by field rather than wholesale-replacing — while
    // command/entrypoint and healthcheck.test always take the overlay list.
    private static readonly HashSet<string> ReplacementListFields = new(StringComparer.Ordinal)
    {
        "command",
        "entrypoint"
    };

    /// <summary>Merges an overlay document onto a base document under the documented merge policy.</summary>
    private static Dictionary<object, object?> MergeDocuments(
        Dictionary<object, object?> baseDocument,
        Dictionary<object, object?> overlay,
        string overlayPath)
    {
        return MergeMap(baseDocument, overlay, "", overlayPath);
    }

    /// <summary>
    /// Merges overlay keys into a clone of the base map. Keys absent from the base are taken
    /// whole; shared keys recurse through <see cref="MergeNode"/>.
    /// </summary>
    private static Dictionary<object, object?> MergeMap(
        Dictionary<object, object?> baseMap,
        Dictionary<object, object?> overlay,
        string path,
        string overlayPath)
    {
        // Clone first so neither input document is mutated by the merge.
        var merged = CloneMap(baseMap);
        foreach (var (keyObject, overlayValue) in overlay)
        {
            var key = keyObject.ToString() ?? throw new NotSupportedException(
                $"Compose map keys in '{overlayPath}' must be strings.");
            var memberPath = AppendPathSegment(path, key);

            // New keys are taken whole; shared keys recurse through MergeNode for pair-wise rules.
            if (!TryGetValue(merged, key, out var baseValue))
            {
                merged[key] = CloneNode(overlayValue);
                continue;
            }

            merged[key] = MergeNode(baseValue, overlayValue, memberPath, overlayPath);
        }

        return merged;
    }

    /// <summary>
    /// Dispatches on the pair of YAML shapes: maps merge recursively, lists merge by key,
    /// and everything else takes the overlay value.
    /// </summary>
    private static object? MergeNode(object? baseValue, object? overlayValue, string path, string overlayPath)
    {
        if (baseValue is Dictionary<object, object?> baseMap && overlayValue is Dictionary<object, object?> overlayMap)
            return MergeMap(baseMap, overlayMap, path, overlayPath);

        if (baseValue is List<object?> baseList && overlayValue is List<object?> overlayList)
            return MergeList(baseList, overlayList, path);

        // Scalars, null values, and changes between YAML shapes deliberately replace the earlier value.
        return CloneNode(overlayValue);
    }

    /// <summary>
    /// Merges lists by identity key: an overlay entry with a matching key replaces the base
    /// entry in place; new keys are appended. Fields in <see cref="ReplacementListFields"/> and
    /// <c>healthcheck.test</c> replace wholesale instead, matching Compose.
    /// </summary>
    private static List<object?> MergeList(List<object?> baseList, List<object?> overlayList, string path)
    {
        // Replacement fields short-circuit: the overlay list wins wholesale, no key matching.
        if (ReplacementListFields.Contains(GetLeaf(path)) || path.EndsWith(".healthcheck.test", StringComparison.Ordinal))
            return CloneList(overlayList);

        // Keyed merge: overlay entries match base entries by identity key and replace in place;
        // unmatched overlay keys are appended after the base entries.
        var merged = CloneList(baseList);
        foreach (var item in overlayList)
        {
            var key = GetListMergeKey(item, path);
            var existingIndex = merged.FindIndex(existing =>
                string.Equals(GetListMergeKey(existing, path), key, StringComparison.Ordinal));
            if (existingIndex >= 0)
                merged[existingIndex] = CloneNode(item);
            else
                merged.Add(CloneNode(item));
        }

        return merged;
    }

    // ContainerPort includes the protocol; descriptive names do not affect identity.
    private static string PortMergeKey(IEnumerable<ComposePort> ports) =>
        JsonSerializer.Serialize(ports.Select(port =>
            new[] { port.HostIp, port.HostPort, port.ContainerPort }).ToArray());

    /// <summary>
    /// Computes the identity key used to match list entries across files:
    /// dictionary-style entries key on the name before the separator,
    /// volumes/secrets/configs key on the container target path, and other lists key on the
    /// whole entry.
    /// </summary>
    private static string GetListMergeKey(object? item, string path)
    {
        var text = item?.ToString() ?? string.Empty;
        var leaf = GetLeaf(path);
        if (leaf == "ports")
        {
            try
            {
                return PortMergeKey(ComposePortParser.Parse(item));
            }
            catch (PortParseException)
            {
                // Keep malformed entries available to the provenance-aware validation pass.
                return item is Dictionary<object, object?> invalid
                    ? JsonSerializer.Serialize(invalid.OrderBy(entry => entry.Key.ToString(), StringComparer.Ordinal)
                        .Select(entry => new[] { entry.Key.ToString(), entry.Value?.ToString() }).ToArray())
                    : text;
            }
        }
        if ((leaf is "environment" or "labels" or "sysctls" or "args" or "extra_hosts" or "annotations") &&
            item is not Dictionary<object, object?>)
        {
            // extra_hosts also allow host:ip, so ':' is a fallback separator there only.
            var separator = GetDictionaryEntrySeparator(text, leaf == "extra_hosts");
            return separator < 0 ? text : text[..separator];
        }

        if (leaf is "volumes" or "secrets" or "configs")
        {
            if (item is Dictionary<object, object?> map && TryGetValue(map, "target", out var target))
                return target?.ToString() ?? text;

            if (leaf == "volumes") return SplitShortMount(text).Target;
            var shortSyntaxTarget = GetShortSyntaxTarget(text);
            if (shortSyntaxTarget is not null)
                return shortSyntaxTarget;
        }

        return text;
    }

    /// <summary>
    /// Extracts the container-side target from a short volume/secret/config string.
    /// Windows drive letters introduce an extra colon that must not be mistaken for the
    /// source:target separator, so single-letter drive prefixes are skipped deliberately.
    /// </summary>
    private static string? GetShortSyntaxTarget(string value)
    {
        var firstSeparator = value.IndexOf(':');
        if (firstSeparator < 0)
            return null;

        if (firstSeparator == 1 && char.IsLetter(value[0]) && value.Length > 2 &&
            (value[2] == '\\' || value[2] == '/'))
        {
            var drivePathSeparator = value.IndexOf(':', firstSeparator + 1);
            if (drivePathSeparator >= 0)
                firstSeparator = drivePathSeparator;
            else if (value[2] == '\\')
                return value;
        }

        var targetStart = firstSeparator + 1;
        var modeSeparator = value.IndexOf(':', targetStart);
        if (modeSeparator == targetStart + 1 && char.IsLetter(value[targetStart]) && modeSeparator + 1 < value.Length &&
            (value[modeSeparator + 1] == '\\' || value[modeSeparator + 1] == '/'))
        {
            modeSeparator = value.IndexOf(':', modeSeparator + 1);
        }
        return modeSeparator < 0 ? value[targetStart..] : value[targetStart..modeSeparator];
    }

    /// <summary>
    /// Finds the name/value separator of a dictionary-style list entry: '=' is preferred;
    /// ':' is only accepted when <paramref name="allowColonSeparator"/> (extra_hosts' host:ip form).
    /// </summary>
    private static int GetDictionaryEntrySeparator(string value, bool allowColonSeparator)
    {
        var separator = value.IndexOf('=');
        return separator >= 0 || !allowColonSeparator ? separator : value.IndexOf(':');
    }

    private static string GetLeaf(string path)
    {
        // Leaf name only: merge policy keys off the field name, not the full path.
        var separator = path.LastIndexOf('.');
        return separator < 0 ? path : path[(separator + 1)..];
    }

    private static bool TryGetValue(Dictionary<object, object?> map, string key, out object? value)
    {
        // Linear scan with ToString comparison: YAML keys may arrive as non-string scalars.
        foreach (var (candidate, candidateValue) in map)
        {
            if (string.Equals(candidate.ToString(), key, StringComparison.Ordinal))
            {
                value = candidateValue;
                return true;
            }
        }

        value = null;
        return false;
    }

    private static Dictionary<object, object?> CloneMap(Dictionary<object, object?> map)
        => map.ToDictionary(pair => pair.Key, pair => CloneNode(pair.Value));

    private static List<object?> CloneList(List<object?> list)
        => list.Select(CloneNode).ToList();

    private static object? CloneNode(object? value) => value switch
    {
        Dictionary<object, object?> map => CloneMap(map),
        List<object?> list => CloneList(list),
        _ => value
    };

    /// <summary>
    /// Rejects the Compose merge tags <c>!reset</c> and <c>!override</c>. These are not supported
    /// by the documented merge policy, and failing loudly is safer than silently applying the
    /// wrong interpretation; the error names the offending source file.
    /// </summary>
    private static void RejectUnsupportedMergeTags(string yaml, string composePath)
    {
        // Inspect the raw event stream because tags are dropped once YAML is deserialized.
        var parser = new Parser(new StringReader(yaml));
        while (parser.MoveNext())
        {
            if (parser.Current is not NodeEvent node || node.Tag.ToString() is not ("!reset" or "!override"))
                continue;

            throw new NotSupportedException(
                $"Compose merge tag '{node.Tag}' in '{composePath}' is not supported. " +
                "Use the documented scalar, mapping, and list merge rules instead.");
        }
    }

    /// <summary>
    /// Maps one validated service YAML mapping onto <see cref="ServiceDefinition"/>.
    /// Retains more Compose fields than the engine applies; see docs/compose-field-matrix.md.
    /// </summary>
    private ServiceDefinition ParseService(
        string serviceName,
        Dictionary<object, object?> map,
        string composePath,
        IReadOnlyList<string> dependencies)
    {
        var image = GetString(map, "image");
        var build = ParseBuildConfig(map);

        if (image is null && build is null)
            throw new NotSupportedException($"Service '{serviceName}' must specify either 'image' or 'build'.");

        // env_file entries are container environment inputs: their values are read here and
        // inlined into Environment. They are deliberately NOT interpolation sources for the
        // YAML text (only the project's .env next to the compose file is), and inline
        // `environment` entries are appended after so they win on duplicate keys when applied.
        var serviceEnv = new List<string>();
        foreach (var envFile in GetStringList(map, "env_file"))
        {
            var envFilePath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(composePath)!, envFile));
            serviceEnv.AddRange(LoadDotEnv(envFilePath).Select(kv => $"{kv.Key}={kv.Value}"));
        }
        serviceEnv.AddRange(ReadEnvironment(map));

        // Profiles are retained as data; service selection by profile happens in the engine.
        var profiles = GetStringList(map, "profiles");
        var deploy = ParseDeployConfig(map);
        var logging = ParseLoggingConfig(map);
        var (extendsService, extendsFile) = ParseExtends(map);

        // command/entrypoint pass through GetStringList, so scalar shell-form strings become
        // one-element lists and list-form exec commands stay as written.
        return new ServiceDefinition(
            Name: serviceName,
            Image: image,
            Build: build,
            ContainerName: GetString(map, "container_name"),
            Command: GetStringList(map, "command"),
            Entrypoint: GetStringList(map, "entrypoint"),
            Environment: serviceEnv,
            Ports: ReadPorts(map),
            Volumes: map.GetValueOrDefault("volumes") is List<object?> entries ? entries.OfType<string>().ToList() : [],
            Restart: GetString(map, "restart"),
            Healthcheck: ReadHealthcheck(map),
            DependsOn: dependencies,
            Networks: GetStringList(map, "networks"),
            ExtraHosts: GetStringList(map, "extra_hosts"),
            Privileged: GetBool(map, "privileged") ?? false,
            NetworkMode: GetString(map, "network_mode"),
            Ipc: GetString(map, "ipc"),
            ShmSize: GetLongBytes(map, "shm_size"),
            Profiles: profiles,
            Deploy: deploy,
            Secrets: GetStringList(map, "secrets"),
            Configs: GetStringList(map, "configs"),
            Labels: GetStringDictionary(map, "labels"),
            Logging: logging,
            Hostname: GetString(map, "hostname"),
            Domainname: GetString(map, "domainname"),
            User: GetString(map, "user"),
            WorkingDir: GetString(map, "working_dir"),
            Tty: GetBool(map, "tty") ?? false,
            StdinOpen: GetBool(map, "stdin_open") ?? false,
            StopSignal: GetString(map, "stop_signal"),
            StopGracePeriod: ParseDuration(GetString(map, "stop_grace_period")),
            ReadOnly: GetBool(map, "read_only") ?? false,
            Tmpfs: GetStringList(map, "tmpfs"),
            CapAdd: GetStringList(map, "cap_add"),
            CapDrop: GetStringList(map, "cap_drop"),
            Devices: GetStringList(map, "devices"),
            Sysctls: GetStringDictionary(map, "sysctls"),
            SecurityOpt: GetStringList(map, "security_opt"),
            Init: GetBool(map, "init"),
            Platform: GetString(map, "platform"),
            PullPolicy: GetString(map, "pull_policy"),
            Dns: GetStringList(map, "dns"),
            DnsSearch: GetStringList(map, "dns_search"),
            Pid: GetString(map, "pid"),
            MacAddress: GetString(map, "mac_address"),
            CgroupParent: GetString(map, "cgroup_parent"),
            ExtendsService: extendsService,
            ExtendsFile: extendsFile,
            Develop: GetString(map, "develop"),
            EnvFile: GetStringList(map, "env_file"),
            Links: GetStringList(map, "links"),
            CpuShares: GetString(map, "cpu_shares"),
            CpuQuota: GetString(map, "cpu_quota"),
            Cpuset: GetString(map, "cpuset"),
            Memory: GetLongBytes(map, "mem_limit"),
            MemorySwap: GetLongBytes(map, "memswap_limit"),
            MemoryReservation: GetLongBytes(map, "mem_reservation"),
            // Retained as 1 only when true; an explicit false collapses to "unset" by design.
            OomKillDisable: GetBool(map, "oom_kill_disable") ?? false ? 1L : null,
            OomScoreAdj: GetString(map, "oom_score_adj"),
            GroupAdd: GetStringList(map, "group_add"),
            // Keep the suffix for callers inspecting the loaded model; the engine applies Restart verbatim.
            RestartMaxRetries: GetString(map, "restart")?.Contains(":") == true
                ? GetString(map, "restart")!.Split(':').Last()
                : null,
            Annotations: GetStringDictionary(map, "annotations"));
    }

    /// <summary>
    /// Parses <c>build</c> in either form: a scalar is shorthand for the build context path,
    /// a mapping carries the full build configuration.
    /// </summary>
    private static BuildConfig? ParseBuildConfig(Dictionary<object, object?> map)
    {
        if (!map.TryGetValue("build", out var buildValue) || buildValue is null)
            return null;

        if (buildValue is string context)
            return new BuildConfig(Context: context, Dockerfile: null, Args: null, CacheFrom: null, CacheTo: null,
                Target: null, Tags: null, Labels: null, Network: null, ExtraHosts: null, Privileged: null, ShmSize: null,
                Platforms: null, Pull: null, NoCache: null, ContextDirectory: null);

        if (buildValue is Dictionary<object, object?> buildMap)
        {
            return new BuildConfig(
                Context: GetString(buildMap, "context"),
                Dockerfile: GetString(buildMap, "dockerfile"),
                Args: GetBuildArgs(buildMap),
                CacheFrom: GetStringListOrNull(buildMap, "cache_from"),
                CacheTo: GetStringListOrNull(buildMap, "cache_to"),
                Target: GetString(buildMap, "target"),
                Tags: GetStringListOrNull(buildMap, "tags"),
                Labels: GetStringDictionaryOrNull(buildMap, "labels"),
                Network: GetString(buildMap, "network"),
                ExtraHosts: GetStringDictionaryOrNull(buildMap, "extra_hosts"),
                Privileged: GetBool(buildMap, "privileged"),
                ShmSize: GetString(buildMap, "shm_size"),
                Platforms: GetStringListOrNull(buildMap, "platforms"),
                Pull: GetBool(buildMap, "pull"),
                NoCache: GetBool(buildMap, "no_cache"),
                ContextDirectory: GetString(buildMap, "context_directory"));
        }

        return null;
    }

    /// <summary>
    /// Parses the <c>deploy</c> block. Only <c>replicas</c> is applied by the engine today;
    /// the remaining settings are retained for inspection.
    /// </summary>
    private static DeployConfig? ParseDeployConfig(Dictionary<object, object?> map)
    {
        if (!map.TryGetValue("deploy", out var deployValue) || deployValue is not Dictionary<object, object?> deployMap)
            return null;

        return new DeployConfig(
            Replicas: GetInt(deployMap, "replicas"),
            Resources: ParseResourceConfig(deployMap),
            RestartPolicy: ParseRestartPolicyConfig(deployMap),
            Placement: ParsePlacementConfig(deployMap),
            UpdateConfig: ParseUpdateConfig(deployMap),
            RollbackConfig: ParseRollbackConfig(deployMap),
            Labels: GetStringDictionaryOrNull(deployMap, "labels"),
            Mode: GetString(deployMap, "mode"),
            EndpointMode: ParseEndpointModeConfig(deployMap));
    }

    private static ResourceConfig? ParseResourceConfig(Dictionary<object, object?> deployMap)
    {
        if (!deployMap.TryGetValue("resources", out var resValue) || resValue is not Dictionary<object, object?> resMap)
            return null;

        return new ResourceConfig(
            Limits: ParseLimitsConfig(resMap),
            Reservations: ParseReservationConfig(resMap));
    }

    private static LimitsConfig? ParseLimitsConfig(Dictionary<object, object?> resMap)
    {
        if (!resMap.TryGetValue("limits", out var val) || val is not Dictionary<object, object?> m)
            return null;
        return new LimitsConfig(Memory: GetLongBytes(m, "memory"), NanoCpus: GetString(m, "nano_cpus"), CpuCount: GetInt(m, "cpus"));
    }

    private static ReservationConfig? ParseReservationConfig(Dictionary<object, object?> resMap)
    {
        if (!resMap.TryGetValue("reservations", out var val) || val is not Dictionary<object, object?> m)
            return null;
        return new ReservationConfig(Memory: GetLongBytes(m, "memory"), NanoCpus: GetString(m, "nano_cpus"));
    }

    private static RestartPolicyConfig? ParseRestartPolicyConfig(Dictionary<object, object?> deployMap)
    {
        if (!deployMap.TryGetValue("restart_policy", out var val) || val is not Dictionary<object, object?> m)
            return null;
        return new RestartPolicyConfig(
            Condition: GetString(m, "condition"),
            MaxRetries: GetInt(m, "max_retries"),
            Delay: ParseDuration(GetString(m, "delay")),
            Window: ParseDuration(GetString(m, "window")),
            Period: ParseDuration(GetString(m, "period")));
    }

    private static PlacementConfig? ParsePlacementConfig(Dictionary<object, object?> deployMap)
    {
        if (!deployMap.TryGetValue("placement", out var val) || val is not Dictionary<object, object?> m)
            return null;
        return new PlacementConfig(Constraints: GetStringListOrNull(m, "constraints"));
    }

    private static UpdateConfig? ParseUpdateConfig(Dictionary<object, object?> deployMap)
    {
        if (!deployMap.TryGetValue("update_config", out var val) || val is not Dictionary<object, object?> m)
            return null;
        return new UpdateConfig(
            Parallelism: GetString(m, "parallelism"),
            Delay: ParseDuration(GetString(m, "delay")),
            Order: GetString(m, "order"),
            Monitor: ParseDuration(GetString(m, "monitor")),
            FailureAction: GetString(m, "failure_action"),
            MaxFailureRatio: GetDouble(m, "max_failure_ratio"));
    }

    private static RollbackConfig? ParseRollbackConfig(Dictionary<object, object?> deployMap)
    {
        if (!deployMap.TryGetValue("rollback_config", out var val) || val is not Dictionary<object, object?> m)
            return null;
        return new RollbackConfig(
            Parallelism: GetString(m, "parallelism"),
            Delay: ParseDuration(GetString(m, "delay")),
            Order: GetString(m, "order"),
            Monitor: ParseDuration(GetString(m, "monitor")),
            FailureAction: GetString(m, "failure_action"),
            MaxFailureRatio: GetDouble(m, "max_failure_ratio"));
    }

    private static EndpointModeConfig? ParseEndpointModeConfig(Dictionary<object, object?> deployMap)
    {
        if (!deployMap.TryGetValue("endpoint_mode", out var val) || val is not Dictionary<object, object?> m)
            return null;
        return new EndpointModeConfig(Mode: GetString(m, "mode"));
    }

    private static LoggingConfig? ParseLoggingConfig(Dictionary<object, object?> map)
    {
        if (!map.TryGetValue("logging", out var val) || val is not Dictionary<object, object?> m)
            return null;
        return new LoggingConfig(Driver: GetString(m, "driver"), Options: GetStringDictionaryOrNull(m, "options"));
    }

    /// <summary>
    /// Reads <c>extends</c> in string or mapping form. The reference is recorded only:
    /// it is never resolved or merged, and a service built solely on <c>extends</c> still
    /// needs its own image or build.
    /// </summary>
    private static (string? Service, string? File) ParseExtends(Dictionary<object, object?> map)
    {
        if (!map.TryGetValue("extends", out var val) || val is null)
            return (null, null);

        if (val is Dictionary<object, object?> m)
            return (GetString(m, "service"), GetString(m, "file"));

        if (val is string serviceName)
            return (serviceName, null);

        return (null, null);
    }

    private static (List<string> Names, Dictionary<string, ComposeDependency> Options) ReadDependencies(
        Dictionary<object, object?> service, string servicePath, ValidationContext context)
    {
        var path = servicePath + ".depends_on";
        var names = new List<string>();
        var options = new Dictionary<string, ComposeDependency>(StringComparer.OrdinalIgnoreCase);
        switch (service.GetValueOrDefault("depends_on"))
        {
            case null:
                break;
            case List<object?> list:
                for (var index = 0; index < list.Count; index++)
                {
                    if (list[index] is not string name || string.IsNullOrWhiteSpace(name))
                        throw Validation(context, $"{path}[{index}]", "expected a dependency service name.");
                    names.Add(name);
                }
                break;
            case Dictionary<object, object?> map:
                foreach (var (key, value) in map)
                {
                    if (key is not string name || string.IsNullOrWhiteSpace(name))
                        throw Validation(context, path, "expected a dependency service name.");
                    var entryPath = AppendPathSegment(path, name);
                    if (value is not Dictionary<object, object?> fields)
                        throw Validation(context, entryPath, "expected a dependency options mapping.");
                    var condition = fields.GetValueOrDefault("condition", "service_started") as string;
                    if (condition is not ("service_started" or "service_healthy" or "service_completed_successfully"))
                        throw Validation(context, entryPath + ".condition",
                            "expected service_started, service_healthy or service_completed_successfully.");
                    ValidateBoolean(fields, "required", entryPath + ".required", context);
                    ValidateBoolean(fields, "restart", entryPath + ".restart", context);
                    var dependency = new ComposeDependency(condition,
                        GetBool(fields, "required") ?? true, GetBool(fields, "restart") ?? false);
                    if (!options.TryAdd(name, dependency))
                        throw Validation(context, entryPath, "duplicate dependency service name.");
                    names.Add(name);
                }
                break;
            default:
                throw Validation(context, path, "expected a dependency list or mapping.");
        }
        return (names, options);
    }

    /// <summary>
    /// Parses a dotenv-style file into a case-insensitive map. Used both for the project's
    /// <c>.env</c> (an interpolation source) and for <c>env_file</c> entries (container inputs).
    /// A missing file yields an empty map.
    /// </summary>
    private static Dictionary<string, string> LoadDotEnv(string path)
    {
        // Stage: skip blanks/comments, strip an optional `export ` prefix, then split on the
        // first '='; later duplicate keys overwrite earlier ones in the result map.
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path)) return result;

        foreach (var rawLine in File.ReadAllLines(path))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.StartsWith("export ", StringComparison.Ordinal)) line = line[7..].TrimStart();
            var idx = line.IndexOf('=');
            if (idx <= 0) continue;
            var key = line[..idx].Trim();
            var value = ParseDotEnvValue(line[(idx + 1)..]);
            result[key] = value;
        }
        return result;
    }

    /// <summary>
    /// Unquotes a dotenv value. Double quotes unescape <c>\"</c>, single quotes are literal,
    /// and unquoted values drop trailing <c> #comment</c> tails — the common dotenv conventions.
    /// </summary>
    private static string ParseDotEnvValue(string rawValue)
    {
        var value = rawValue.Trim();
        // Double-quoted keeps escapes; single-quoted is literal; neither strips inline comments.
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            return value[1..^1].Replace("\\\"", "\"", StringComparison.Ordinal);
        if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'')
            return value[1..^1];

        // Unquoted values treat a ` #...` tail as a comment; `#` glued to the value is kept.
        var commentIndex = value.IndexOf(" #", StringComparison.Ordinal);
        return commentIndex >= 0 ? value[..commentIndex].TrimEnd() : value;
    }

    /// <summary>
    /// Flattens the inline <c>environment</c> block, preserving list entries and converting mapping entries to <c>KEY=VALUE</c> strings.
    /// </summary>
    /// <remarks>
    /// Bare list names remain unresolved and null mapping values become empty assignments.
    /// These passthrough forms produce partial-support diagnostics rather than inheriting process values.
    /// </remarks>
    private static List<string> ReadEnvironment(Dictionary<object, object?> map)
    {
        if (!map.TryGetValue("environment", out var value) || value is null) return [];

        if (value is List<object?> list)
            return list.Select(x => x?.ToString() ?? "").Where(x => !string.IsNullOrWhiteSpace(x)).ToList();

        if (value is Dictionary<object, object?> dict)
            return dict.Select(kv => $"{kv.Key}={kv.Value}").ToList();

        throw new NotSupportedException("environment must be a list or map.");
    }

    private static List<ComposePort> ReadPorts(Dictionary<object, object?> map)
    {
        return TryGetValue(map, "ports", out var value) && value is List<object?> ports
            ? ports.SelectMany(ComposePortParser.Parse).ToList()
            : [];
    }

    /// <summary>
    /// Parses a <c>healthcheck</c> mapping. A scalar <c>test</c> is normalized to
    /// <c>["CMD-SHELL", ...]</c>, matching Compose's shell-form semantics.
    /// </summary>
    private static ComposeHealthcheck? ReadHealthcheck(Dictionary<object, object?> map)
    {
        var healthMap = GetMap(map, "healthcheck");
        if (healthMap is null) return null;

        // test: list form is exec/CMD as written; scalar form is shell syntax and gets CMD-SHELL.
        var disabled = GetBool(healthMap, "disable") ?? false;
        IReadOnlyList<string> test = TryGetValue(healthMap, "test", out var testValue) && testValue is string testString
            ? ["CMD-SHELL", testString]
            : GetStringList(healthMap, "test");

        return new ComposeHealthcheck(
            disabled, test,
            ParseDuration(GetString(healthMap, "interval")),
            ParseDuration(GetString(healthMap, "timeout")),
            GetInt(healthMap, "retries"),
            ParseDuration(GetString(healthMap, "start_period")));
    }

    /// <summary>
    /// Parses a duration string, returning null when the value is absent or unsupported.
    /// </summary>
    internal static TimeSpan? ParseDuration(string? value)
    {
        return TryParseDuration(value, out var parsed) ? parsed : null;
    }

    /// <summary>
    /// Accepts .NET <see cref="TimeSpan"/> syntax or a single whole-number unit
    /// (<c>ms</c>/<c>s</c>/<c>m</c>/<c>h</c>). Fractional and multi-component Compose durations
    /// are a documented limitation and are rejected rather than approximated.
    /// </summary>
    private static bool TryParseDuration(string? value, out TimeSpan parsed)
    {
        // Prefer .NET TimeSpan syntax, then fall back to a single whole number + unit suffix.
        if (!string.IsNullOrWhiteSpace(value) &&
            TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out parsed))
            return true;

        var match = Regex.Match(value ?? string.Empty, @"^(?<num>\d+)(?<unit>ms|s|m|h)$", RegexOptions.IgnoreCase);
        if (!match.Success ||
            !long.TryParse(match.Groups["num"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
        {
            parsed = default;
            return false;
        }

        try
        {
            // Unit switch converts to TimeSpan; overflow on huge numbers is a parse failure.
            parsed = match.Groups["unit"].Value.ToLowerInvariant() switch
            {
                "ms" => TimeSpan.FromMilliseconds(number),
                "s" => TimeSpan.FromSeconds(number),
                "m" => TimeSpan.FromMinutes(number),
                "h" => TimeSpan.FromHours(number),
                _ => default
            };
            return true;
        }
        catch (OverflowException)
        {
            parsed = default;
            return false;
        }
    }

    /// <summary>
    /// Extracts the declared names of a top-level resource mapping (volumes, networks, secrets, configs).
    /// </summary>
    private static IReadOnlyList<string> ParseNameList(Dictionary<object, object?> root, string key)
    {
        if (!root.TryGetValue(key, out var value) || value is not Dictionary<object, object?> dict)
            return [];
        return dict.Keys.Select(x => x.ToString()!).ToList();
    }

    /// <summary>
    /// Collects string-valued <c>x-*</c> extension fields at the document root.
    /// Non-string extensions are skipped: they carry no engine meaning and would only
    /// complicate the typed surface.
    /// </summary>
    private static IReadOnlyDictionary<string, string> ParseExtensions(Dictionary<object, object?> root)
    {
        var result = new Dictionary<string, string>();
        foreach (var kv in root)
        {
            var key = kv.Key.ToString()!;
            if (key.StartsWith("x-") && kv.Value is string s)
                result[key] = s;
        }
        return result;
    }

    private static Dictionary<object, object?>? GetMap(Dictionary<object, object?> map, string key)
        => map.TryGetValue(key, out var value) ? value as Dictionary<object, object?> : null;

    private static string? GetString(Dictionary<object, object?> map, string key)
        => map.TryGetValue(key, out var value) ? value?.ToString() : null;

    private static bool? GetBool(Dictionary<object, object?> map, string key)
        => map.TryGetValue(key, out var value) && bool.TryParse(value?.ToString(), out var parsed) ? parsed : null;

    private static int? GetInt(Dictionary<object, object?> map, string key)
        => map.TryGetValue(key, out var value) && int.TryParse(value?.ToString(), out var parsed) ? parsed : null;

    private static double? GetDouble(Dictionary<object, object?> map, string key)
        => map.TryGetValue(key, out var value) && double.TryParse(value?.ToString(), out var parsed) ? parsed : null;

    private static long? GetLongBytes(Dictionary<object, object?> map, string key)
        => map.TryGetValue(key, out var value) ? ParseBytes(value?.ToString()) : null;

    private static long? ParseBytes(string? value)
    {
        return TryParseBytes(value, out var parsed) ? parsed : null;
    }

    /// <summary>
    /// Accepts plain integer bytes or a whole number with a binary <c>k</c>/<c>m</c>/<c>g</c> unit
    /// (optional trailing <c>b</c>). Decimal byte values are a documented limitation.
    /// </summary>
    private static bool TryParseBytes(string? value, out long parsed)
    {
        // Plain integer bytes parse first; the unit form is only tried when that fails.
        if (!string.IsNullOrWhiteSpace(value) &&
            long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
            return true;

        var match = Regex.Match(value ?? string.Empty, @"^(?<num>\d+)(?<unit>[kmg])b?$", RegexOptions.IgnoreCase);
        if (!match.Success ||
            !long.TryParse(match.Groups["num"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
        {
            parsed = default;
            return false;
        }

        // Binary multipliers (1024-based); overflow is reported as a failed parse.
        var multiplier = match.Groups["unit"].Value.ToLowerInvariant() switch
        {
            "k" => 1024L,
            "m" => 1024L * 1024,
            "g" => 1024L * 1024 * 1024,
            _ => 0L
        };
        try
        {
            parsed = checked(number * multiplier);
            return true;
        }
        catch (OverflowException)
        {
            parsed = default;
            return false;
        }
    }

    // YAML-shape-tolerant getters below: lists accept scalar-or-mapping forms Compose allows
    // (e.g. environment as list of KEY=VAL strings or a mapping), and missing keys yield
    // empty/null rather than throwing so optional fields stay optional.

    private static List<string> GetStringList(Dictionary<object, object?> map, string key)
    {
        if (!map.TryGetValue(key, out var value) || value is null) return [];

        if (value is List<object?> list)
            return list.Select(x => x?.ToString() ?? "").Where(x => !string.IsNullOrWhiteSpace(x)).ToList();

        if (value is Dictionary<object, object?> dict)
            return dict.Keys.Select(x => x.ToString()!).ToList();

        var text = value.ToString();
        return string.IsNullOrWhiteSpace(text) ? [] : [text];
    }

    private static IReadOnlyList<string>? GetStringListOrNull(Dictionary<object, object?> map, string key)
    {
        var list = GetStringList(map, key);
        return list.Count > 0 ? list : null;
    }

    /// <summary>
    /// Reads a mapping-shaped string dictionary, also accepting list entries like
    /// <c>KEY=VAL</c> (<c>host:ip</c> for <c>extra_hosts</c>) with separator-less entries kept as keys.
    /// </summary>
    private static IReadOnlyDictionary<string, string> GetStringDictionary(Dictionary<object, object?> map, string key)
    {
        if (!map.TryGetValue(key, out var value) || value is null)
            return new Dictionary<string, string>();

        if (value is Dictionary<object, object?> dict)
            return dict.ToDictionary(kv => kv.Key.ToString()!, kv => kv.Value?.ToString() ?? "");

        if (value is List<object?> list)
        {
            return list
                .Select(item => item?.ToString() ?? string.Empty)
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Select(item =>
                {
                    var separator = GetDictionaryEntrySeparator(item, key == "extra_hosts");
                    return separator < 0
                        ? new KeyValuePair<string, string>(item, string.Empty)
                        : new KeyValuePair<string, string>(item[..separator], item[(separator + 1)..]);
                })
                .ToDictionary(pair => pair.Key, pair => pair.Value);
        }

        return new Dictionary<string, string>();
    }

    private static IReadOnlyDictionary<string, string>? GetStringDictionaryOrNull(Dictionary<object, object?> map, string key)
    {
        var dict = GetStringDictionary(map, key);
        return dict.Count > 0 ? dict : null;
    }

    /// <summary>
    /// Reads build args as a mapping or a list of <c>KEY=VAL</c> strings. A list entry without
    /// a separator becomes a valueless arg (inherit from the process environment at build time).
    /// </summary>
    private static IReadOnlyDictionary<string, string?>? GetBuildArgs(Dictionary<object, object?> map)
    {
        if (!map.TryGetValue("args", out var value) || value is null)
            return null;

        if (value is Dictionary<object, object?> dictionary)
        {
            return dictionary.ToDictionary(
                pair => pair.Key.ToString()!,
                pair => pair.Value?.ToString());
        }

        if (value is List<object?> list)
        {
            return list
                .Select(item => item?.ToString() ?? string.Empty)
                .Where(item => !string.IsNullOrWhiteSpace(item))
                .Select(item =>
                {
                    var separator = GetDictionaryEntrySeparator(item, false);
                    return separator < 0
                        ? new KeyValuePair<string, string?>(item, null)
                        : new KeyValuePair<string, string?>(item[..separator], item[(separator + 1)..]);
                })
                .ToDictionary(pair => pair.Key, pair => pair.Value);
        }

        return null;
    }
}
// ReSharper restore PreferConcreteValueOverDefault
// ReSharper restore MergeIntoPattern
