using System.Globalization;
using ComposeSharp.Api;
using ComposeSharp.Loader.Models;

namespace ComposeSharp.Loader;

public sealed partial class ComposeFileLoader
{
    private static Dictionary<string, ComposeVolume> ReadVolumeDefinitions(
        Dictionary<object, object?> root, ValidationContext context)
    {
        var result = new Dictionary<string, ComposeVolume>(StringComparer.Ordinal);
        if (GetMap(root, "volumes") is not { } volumes) return result;
        foreach (var (key, value) in volumes)
        {
            var name = key.ToString()!;
            var path = AppendPathSegment("volumes", name);
            ValidateVolumeName(name, path, context);
            if (value is not null and not Dictionary<object, object?>)
                throw Validation(context, path, "expected an empty volume declaration or a mapping.");
            var map = (Dictionary<object, object?>?)value ?? [];
            ValidateBoolean(map, "external", path + ".external", context);
            if (map.ContainsKey("external") && GetBool(map, "external") is null)
                throw Validation(context, path + ".external", "expected an explicit boolean.");
            if (GetBool(map, "external") == true)
            {
                CheckMountFields(map, path, context, "external", "name");
                string? externalName = null;
                if (map.TryGetValue("name", out var resource))
                {
                    if (resource is not string text)
                        throw Validation(context, path + ".name", "expected a volume name.");
                    ValidateVolumeName(text, path + ".name", context);
                    externalName = text;
                }
                result.Add(name, new ComposeVolume(name, true, null, null, null) { ExternalName = externalName });
                continue;
            }
            CheckMountFields(map, path, context, "external", "driver", "driver_opts", "labels");
            ValidateOptionalScalar(map, "driver", path + ".driver", context);
            var driver = GetString(map, "driver");
            if (driver is not null && string.IsNullOrWhiteSpace(driver))
                throw Validation(context, path + ".driver", "expected a non-empty volume driver.");

            foreach (var option in new[] { "driver_opts", "labels" })
            {
                ValidateMountMap(map, option, path + "." + option, context);
                if (GetMap(map, option) is not { } fields) continue;
                foreach (var (field, item) in fields)
                {
                    if (string.IsNullOrWhiteSpace(field.ToString()) || item is null || !IsScalar(item))
                        throw Validation(context, AppendPathSegment(path + "." + option, field.ToString()!),
                            "expected a non-empty key with a scalar value.");
                }
            }
            var labels = GetStringDictionaryOrNull(map, "labels");
            if (labels?.ContainsKey(ComposeConstants.ProjectLabel) == true)
                throw Validation(context, path + ".labels", "the project ownership label is reserved.");
            result.Add(name, new ComposeVolume(name, false, driver, labels, GetStringDictionaryOrNull(map, "driver_opts")));
        }
        return result;
    }

    private static List<object?> NormalizeVolumeTargets(List<object?> entries, string mergeBasePath)
    {
        var result = new List<object?>();
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        var context = new ValidationContext(mergeBasePath, new Dictionary<string, string>());
        foreach (var entry in entries)
        {
            string target;
            try
            {
                target = ReadMountEntry(entry, "volumes", context).Target;
            }
            catch (ComposeValidationException)
            {
                // Preserve malformed entries for validation. Never move a later replacement
                // ahead of one with the same target when this list overlays an existing list.
                positions.Remove(GetListMergeKey(entry, "volumes"));
                result.Add(entry);
                continue;
            }

            if (positions.TryGetValue(target, out var index))
                result[index] = entry;
            else
            {
                positions.Add(target, result.Count);
                result.Add(entry);
            }
        }
        return result;
    }

    private static ComposeMount ReadMountEntry(object? entry, string entryPath, ValidationContext context)
    {
        var map = entry switch
        {
            string text => ExpandShortMount(text, entryPath, context),
            Dictionary<object, object?> fields => fields,
            _ => throw Validation(context, entryPath, "expected a short or long mount.")
        };
        return ReadMount(map, entryPath, context);
    }

    private static IReadOnlyList<ComposeMount> ReadMounts(
        Dictionary<object, object?> service, string servicePath, ValidationContext context)
    {
        var mounts = new List<ComposeMount>();
        var targets = new HashSet<string>(StringComparer.Ordinal);
        var path = servicePath + ".volumes";
        if (service.TryGetValue("volumes", out var node) && node is not null)
        {
            if (node is not List<object?> entries)
                throw Validation(context, path, "expected a list of mounts.");
            for (var index = 0; index < entries.Count; index++)
            {
                var entryPath = $"{path}[{index}]";
                var mount = ReadMountEntry(entries[index], entryPath, context);
                if (!targets.Add(mount.Target))
                    throw Validation(context, entryPath + ".target", "duplicate mount target.");
                mounts.Add(mount);
            }
        }

        // The separate service tmpfs shorthand still goes to HostConfig.Tmpfs.
        if (service.TryGetValue("tmpfs", out var tmpfs) && tmpfs is not null)
        {
            var values = tmpfs is List<object?> list ? list : [tmpfs];
            for (var i = 0; i < values.Count; i++)
            {
                var tmpfsPath = servicePath + ".tmpfs" + (tmpfs is List<object?> ? $"[{i}]" : "");
                if (values[i] is not string text || !text.StartsWith('/') || text.Count(c => c == ':') > 1)
                    throw Validation(context, tmpfsPath, "expected a tmpfs path with optional mount flags.");
                if (!targets.Add(text.Split(':')[0]))
                    throw Validation(context, tmpfsPath, "duplicate mount target.");
            }
        }
        return mounts;
    }

    private static bool HasDrivePrefix(string path) =>
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '/' or '\\';

    // A single letter before :/target may be a volume name. Treat it as a drive
    // only when a second path follows, or the path uses Windows backslashes.
    private static (string? Source, string Target, string? Mode) SplitShortMount(string text)
    {
        var separator = text.IndexOf(':');
        if (HasDrivePrefix(text))
        {
            var next = text.IndexOf(':', 2);
            if (text[2] == '\\' || next >= 0 && text[(next + 1)..] is not ("ro" or "rw"))
                separator = next;
        }

        if (separator < 0) return (null, text, null);
        var target = text[(separator + 1)..];
        // In /data:ro the only separator introduces a mode, not a source.
        // Keep this split shared with target-based overlay matching.
        if (target is "ro" or "rw" && IsMountTarget(text[..separator]))
            return (null, text[..separator], target);
        var mode = target.IndexOf(':', HasDrivePrefix(target) ? 2 : 0);
        return mode < 0
            ? (text[..separator], target, null)
            : (text[..separator], target[..mode], target[(mode + 1)..]);
    }

    private static Dictionary<object, object?> ExpandShortMount(string text, string path, ValidationContext context)
    {
        var (source, target, mode) = SplitShortMount(text);
        if (mode is not (null or "ro" or "rw"))
            throw Validation(context, path, "only ro and rw short mount modes are supported.");
        var bind = source is not null && (source.StartsWith('.') || source.Contains('/') || source.Contains('\\'));
        var map = new Dictionary<object, object?>
        {
            ["type"] = bind ? "bind" : "volume",
            ["target"] = target,
            ["read_only"] = mode == "ro"
        };
        if (source is not null) map["source"] = source;
        return map;
    }

    private static ComposeMount ReadMount(Dictionary<object, object?> map, string path, ValidationContext context)
    {
        var type = GetString(map, "type") switch
        {
            "bind" => ComposeMountType.Bind,
            "volume" => ComposeMountType.Volume,
            "tmpfs" => ComposeMountType.Tmpfs,
            _ => throw Validation(context, path + ".type", "expected bind, volume or tmpfs.")
        };
        var kind = GetString(map, "type")!;
        CheckMountFields(map, path, context, "type", "source", "target", "read_only", kind);
        var target = GetString(map, "target");
        if (target is null || !IsMountTarget(target) || target.Contains('\0') ||
            target.AsSpan(HasDrivePrefix(target) ? 2 : 0).Contains(':'))
            throw Validation(context, path + ".target", "expected an absolute container path.");

        ValidateOptionalScalar(map, "source", path + ".source", context);
        var source = GetString(map, "source");
        if (map.ContainsKey("source") && (string.IsNullOrWhiteSpace(source) || source.Contains('\0')))
            throw Validation(context, path + ".source", "expected a non-empty source.");
        ValidateBoolean(map, "read_only", path + ".read_only", context);
        var readOnly = GetBool(map, "read_only") ?? false;
        var optionsPath = path + "." + kind;
        ValidateMountMap(map, kind, optionsPath, context);
        var options = GetMap(map, kind) ?? [];
        switch (type)
        {
            case ComposeMountType.Bind:
                if (source is null || source.StartsWith('~') || source.StartsWith('\\') ||
                    source.AsSpan(HasDrivePrefix(source) ? 2 : 0).Contains(':'))
                    throw Validation(context, path + ".source", "expected a bind path, not a home shorthand or UNC path.");
                if (!HasDrivePrefix(source) && !source.StartsWith('/'))
                {
                    try
                    {
                        source = Path.GetFullPath(source.Replace('\\', '/'), Path.GetDirectoryName(context.PrimarySource)!);
                    }
                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                    {
                        throw Validation(context, path + ".source", "could not resolve the relative bind source.");
                    }
                }
                CheckMountFields(options, optionsPath, context, "propagation", "create_host_path");
                ValidateBoolean(options, "create_host_path", optionsPath + ".create_host_path", context);
                if (GetBool(options, "create_host_path") == true)
                    throw Validation(context, optionsPath + ".create_host_path", "automatic host directory creation is not supported.");
                var propagation = GetString(options, "propagation");
                if (propagation is not (null or "private" or "rprivate" or "shared" or "rshared" or "slave" or "rslave"))
                    throw Validation(context, optionsPath + ".propagation", "unsupported bind propagation mode.");
                return new(type, source, target, readOnly, BindPropagation: propagation);

            case ComposeMountType.Volume:
                if (source is not null) ValidateVolumeName(source, path + ".source", context);
                CheckMountFields(options, optionsPath, context, "nocopy");
                ValidateBoolean(options, "nocopy", optionsPath + ".nocopy", context);
                return new(type, source, target, readOnly, VolumeNoCopy: GetBool(options, "nocopy") ?? false);

            default:
                if (source is not null)
                    throw Validation(context, path + ".source", "tmpfs must not specify a source.");
                CheckMountFields(options, optionsPath, context, "size");
                long? size = null;
                if (options.TryGetValue("size", out var value))
                {
                    if (!long.TryParse(value?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var bytes) || bytes <= 0)
                        throw Validation(context, optionsPath + ".size", "expected a positive byte count.");
                    size = bytes;
                }
                return new(type, null, target, readOnly, TmpfsSizeBytes: size);
        }
    }

    private static bool IsMountTarget(string target) =>
        target.StartsWith('/') ? target.Length > 1 : HasDrivePrefix(target) && target.Length > 3;

    private static void ValidateVolumeName(string name, string path, ValidationContext context)
    {
        if (name.Length == 0 || !char.IsAsciiLetterOrDigit(name[0]) ||
            name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '.' or '-')))
            throw Validation(context, path, "expected a volume name, not a host path.");
    }

    private static void ValidateMountMap(
        Dictionary<object, object?> map, string key, string path, ValidationContext context)
    {
        // Do not include scalar contents (notably interpolated driver options) in errors.
        if (map.TryGetValue(key, out var value) && value is not null and not Dictionary<object, object?>)
            throw Validation(context, path, "expected a YAML mapping.");
    }

    private static void CheckMountFields(
        Dictionary<object, object?> map, string path, ValidationContext context, params string[] supported)
    {
        foreach (var key in map.Keys)
        {
            if (!IsExtensionField(key) && !supported.Contains(key.ToString(), StringComparer.Ordinal))
                throw Validation(context, AppendPathSegment(path, key.ToString()!), "unsupported mount or volume option.");
        }
    }
}
