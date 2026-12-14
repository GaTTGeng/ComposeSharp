using System.Security.Cryptography;
using System.Text.Json;
using ComposeSharp.Api;
using ComposeSharp.Loader.Models;

namespace ComposeSharp.Engine.Internal;

/// <summary>Versioned, keyed comparison of an applied service request, independent of replica count.</summary>
internal static class ServiceFingerprint
{
    // The caller must resolve the immutable local image after any build/pull and supply
    // a stable, private random key. Never fall back to a tag or an unkeyed secret digest.
    internal static string Compute(string projectName, ComposeProject project, ServiceDefinition service,
        string imageId, ReadOnlySpan<byte> key)
    {
        if (key.Length < 32)
            throw new ArgumentException("A fingerprint key of at least 32 bytes is required.", nameof(key));
        if (!IsResolvedImageId(imageId))
            throw new ArgumentException("A resolved SHA-256 image ID is required.", nameof(imageId));

        if (string.IsNullOrWhiteSpace(service.Image))
            throw new InvalidOperationException("The container request needs an image reference.");

        // Use the same mapping as creation. Managed labels and replica names are checked
        // separately, not fed back into the digest. Only user labels belong here.
        var request = ContainerLifecycle.BuildCreateParameters(projectName, project, service, string.Empty,
            service.Labels.ToDictionary());
        var host = request.HostConfig;
        // An empty binding list means exposed only. Explicit dynamic publication
        // instead has a binding with an empty host port in the create request.
        var ports = host.PortBindings?.ToDictionary() ?? [];
        foreach (var target in request.ExposedPorts.Keys)
            ports.TryAdd(target, []);
        // A fixed schema avoids hashing unrelated Docker model defaults. Sort maps
        // ordinally; keep meaningful sequences (including duplicate env keys) stable.
        var input = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Schema = "composesharp.service.v1",
            Project = projectName,
            service.Name,
            ImageId = imageId,
            request.Image, request.Cmd, request.Entrypoint,
            Env = request.Env.OrderBy(VariableName, StringComparer.OrdinalIgnoreCase),
            Labels = request.Labels.OrderBy(label => label.Key, StringComparer.Ordinal),
            request.Tty, request.OpenStdin, request.User, request.WorkingDir,
            request.Hostname, request.Domainname, request.MacAddress,
            request.Healthcheck,
            host.Init, host.RestartPolicy, host.NetworkMode, host.ExtraHosts,
            host.Privileged, host.IpcMode, host.ShmSize, host.ReadonlyRootfs,
            host.CapAdd, host.CapDrop, host.Devices, host.SecurityOpt, host.PidMode,
            host.CgroupParent, host.Memory, host.MemorySwap, host.MemoryReservation,
            host.CPUShares, host.CpusetCpus, host.GroupAdd,
            Tmpfs = host.Tmpfs?.OrderBy(pair => pair.Key, StringComparer.Ordinal),
            Mounts = host.Mounts.Select(mount => new
            {
                mount.Type, mount.Source, mount.Target, mount.ReadOnly,
                Propagation = mount.BindOptions?.Propagation,
                NoCopy = mount.VolumeOptions?.NoCopy,
                SizeBytes = mount.TmpfsOptions?.SizeBytes
            }),
            Ports = ports.Count == 0 ? null : ports.OrderBy(pair => pair.Key, StringComparer.Ordinal),
            Dependencies = service.DependsOn.Select(name => new
            {
                Name = name,
                Options = service.DependencyOptions.GetValueOrDefault(name)
            })
        });
        try
        {
            return "v1:" + Convert.ToHexString(HMACSHA256.HashData(key, input));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(input);
        }
    }

    internal static bool IsResolvedImageId(string? imageId) =>
        imageId is { Length: 71 } && imageId.StartsWith("sha256:", StringComparison.Ordinal) &&
        !imageId.AsSpan(7).ContainsAnyExcept("0123456789abcdef");

    internal static bool IsCurrentFormat(string? hash) =>
        hash is { Length: 67 } && hash.StartsWith("v1:", StringComparison.Ordinal) &&
        !hash.AsSpan(3).ContainsAnyExcept("0123456789ABCDEF");

    private static string VariableName(string assignment)
    {
        var separator = assignment.IndexOf('=');
        return separator >= 0 ? assignment[..separator] : assignment;
    }
}
