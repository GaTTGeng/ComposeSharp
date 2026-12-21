// Rider inspection rationale: TryGetValue is retained because the lookup and fallback decision are intentionally explicit.
// ReSharper disable CanSimplifyDictionaryTryGetValueWithGetValueOrDefault
// ReSharper disable MergeConditionalExpression
// ReSharper disable UnusedParameter.Global
namespace ComposeSharp.Loader.Interpolation;

/// <summary>
/// Compose-style variable interpolation for raw YAML text, applied before parsing.
/// Supports <c>$NAME</c>, <c>${NAME}</c>, <c>$$</c> escaping, and the Compose default
/// operators (<c>:-</c>, <c>-</c>, <c>:?</c>, <c>?</c>, <c>:+</c>, <c>+</c>).
/// </summary>
public static class VariableInterpolator
{
    /// <summary>
    /// Expands Compose-style variables in YAML text.
    /// Process environment variables take precedence over values from the project's <c>.env</c> file.
    /// Per-service <c>env_file</c> entries are container environment inputs and are deliberately not
    /// interpolation sources.
    /// </summary>
    /// <param name="text">Raw YAML text to expand.</param>
    /// <param name="dotenv">Values from the project's <c>.env</c> file, used only when the process environment has no value.</param>
    /// <param name="strict">Reserved for stricter unresolved-variable behavior; currently has no effect.</param>
    public static string Expand(
        string text,
        IReadOnlyDictionary<string, string> dotenv,
        bool strict = false)
    {
        return Expand(text, dotenv, strict, environmentOverrides: null);
    }

    internal static string Expand(
        string text,
        IReadOnlyDictionary<string, string> dotenv,
        bool strict,
        IReadOnlyDictionary<string, string>? environmentOverrides)
    {
        var result = new System.Text.StringBuilder(text.Length);
        for (var index = 0; index < text.Length;)
        {
            if (text[index] != '$')
            {
                result.Append(text[index++]);
                continue;
            }

            if (index + 1 < text.Length && text[index + 1] == '$')
            {
                result.Append('$');
                index += 2;
                continue;
            }

            if (index + 1 < text.Length && text[index + 1] == '{' &&
                TryReadBracedExpression(text, index, out var expression, out var end))
            {
                result.Append(ResolveExpression(expression, dotenv, strict, environmentOverrides));
                index = end + 1;
                continue;
            }

            if (index + 1 < text.Length && IsNameStart(text[index + 1]))
            {
                var nameEnd = index + 2;
                while (nameEnd < text.Length && IsNamePart(text[nameEnd]))
                    nameEnd++;

                var name = text[(index + 1)..nameEnd];
                result.Append(ResolveVariable(name, dotenv, environmentOverrides) ?? string.Empty);
                index = nameEnd;
                continue;
            }

            result.Append('$');
            index++;
        }

        return result.ToString();
    }

    private static string ResolveExpression(
        string expression,
        IReadOnlyDictionary<string, string> dotenv,
        bool strict,
        IReadOnlyDictionary<string, string>? environmentOverrides)
    {
        var nameEnd = 0;
        while (nameEnd < expression.Length && IsNamePart(expression[nameEnd]))
            nameEnd++;

        if (nameEnd == 0 || !IsNameStart(expression[0]))
            return "${" + expression + "}";

        var name = expression[..nameEnd];
        var remainder = expression[nameEnd..];
        var op = string.Empty;
        var defaultValue = string.Empty;

        foreach (var candidate in new[] { ":-", ":?", ":+", "-", "?", "+" })
        {
            if (remainder.StartsWith(candidate, StringComparison.Ordinal))
            {
                op = candidate;
                defaultValue = remainder[candidate.Length..];
                break;
            }
        }

        if (remainder.Length != 0 && op.Length == 0)
            return "${" + expression + "}";

        var value = ResolveVariable(name, dotenv, environmentOverrides);
        return op switch
        {
            ":-" => string.IsNullOrEmpty(value) ? Expand(defaultValue, dotenv, strict, environmentOverrides) : value,
            "-" => value is null ? Expand(defaultValue, dotenv, strict, environmentOverrides) : value,
            ":?" => string.IsNullOrEmpty(value) ? ThrowRequiredVariable(name, defaultValue) : value,
            "?" => value is null ? ThrowRequiredVariable(name, defaultValue) : value,
            ":+" => string.IsNullOrEmpty(value) ? string.Empty : Expand(defaultValue, dotenv, strict, environmentOverrides),
            "+" => value is null ? string.Empty : Expand(defaultValue, dotenv, strict, environmentOverrides),
            _ => value ?? string.Empty
        };
    }

    private static bool TryReadBracedExpression(string text, int start, out string expression, out int end)
    {
        var depth = 1;
        for (var index = start + 2; index < text.Length; index++)
        {
            if (text[index] == '
                depth++;
                index++;
                continue;
            }

            if (text[index] == '}' && --depth == 0)
            {
                expression = text[(start + 2)..index];
                end = index;
                return true;
            }
        }

        expression = string.Empty;
        end = -1;
        return false;
    }

    private static bool IsNameStart(char value) => value is >= 'A' and <= 'Z' ||
                                                    value is >= 'a' and <= 'z' ||
                                                    value == '_';

    private static bool IsNamePart(char value) => IsNameStart(value) || value is >= '0' and <= '9';

    private static string ThrowRequiredVariable(string name, string message)
        => throw new InvalidOperationException($"Variable '{name}' is required{(string.IsNullOrWhiteSpace(message) ? string.Empty : $": {message}")}");

    private static string? ResolveVariable(
        string name,
        IReadOnlyDictionary<string, string> dotenv,
        IReadOnlyDictionary<string, string>? environmentOverrides)
    {
        // Per-call values replace process environment values, preserving MergeWithEnv precedence without global mutation.
        if (TryGetEnvironmentOverride(environmentOverrides, name, out var overrideValue))
            return overrideValue;

        var value = Environment.GetEnvironmentVariable(name);
        if (value is not null) return value;
        return dotenv.TryGetValue(name, out var dotEnvValue) ? dotEnvValue : null;
    }

    private static bool TryGetEnvironmentOverride(
        IReadOnlyDictionary<string, string>? environmentOverrides,
        string name,
        out string value)
    {
        if (environmentOverrides is not null)
        {
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            var found = false;
            var matchedValue = string.Empty;

            foreach (var (key, candidate) in environmentOverrides)
            {
                if (string.Equals(key, name, comparison))
                {
                    matchedValue = candidate;
                    found = true;
                }
            }

            if (found)
            {
                value = matchedValue;
                return true;
            }
        }

        value = null!;
        return false;
    }
}
// ReSharper restore UnusedParameter.Global
// ReSharper restore MergeConditionalExpression
// ReSharper restore CanSimplifyDictionaryTryGetValueWithGetValueOrDefault
 && index + 1 < text.Length && text[index + 1] == '
                depth++;
                index++;
                continue;
            }

            if (text[index] == '}' && --depth == 0)
            {
                expression = text[(start + 2)..index];
                end = index;
                return true;
            }
        }

        expression = string.Empty;
        end = -1;
        return false;
    }

    private static bool IsNameStart(char value) => value is >= 'A' and <= 'Z' ||
                                                    value is >= 'a' and <= 'z' ||
                                                    value == '_';

    private static bool IsNamePart(char value) => IsNameStart(value) || value is >= '0' and <= '9';

    private static string ThrowRequiredVariable(string name, string message)
        => throw new InvalidOperationException($"Variable '{name}' is required{(string.IsNullOrWhiteSpace(message) ? string.Empty : $": {message}")}");

    private static string? ResolveVariable(
        string name,
        IReadOnlyDictionary<string, string> dotenv,
        IReadOnlyDictionary<string, string>? environmentOverrides)
    {
        // Per-call values replace process environment values, preserving MergeWithEnv precedence without global mutation.
        if (TryGetEnvironmentOverride(environmentOverrides, name, out var overrideValue))
            return overrideValue;

        var value = Environment.GetEnvironmentVariable(name);
        if (value is not null) return value;
        return dotenv.TryGetValue(name, out var dotEnvValue) ? dotEnvValue : null;
    }

    private static bool TryGetEnvironmentOverride(
        IReadOnlyDictionary<string, string>? environmentOverrides,
        string name,
        out string value)
    {
        if (environmentOverrides is not null)
        {
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            var found = false;
            var matchedValue = string.Empty;

            foreach (var (key, candidate) in environmentOverrides)
            {
                if (string.Equals(key, name, comparison))
                {
                    matchedValue = candidate;
                    found = true;
                }
            }

            if (found)
            {
                value = matchedValue;
                return true;
            }
        }

        value = null!;
        return false;
    }
}
// ReSharper restore UnusedParameter.Global
// ReSharper restore MergeConditionalExpression
// ReSharper restore CanSimplifyDictionaryTryGetValueWithGetValueOrDefault
)
            {
                index++;
                continue;
            }

            if (text[index] == '
                depth++;
                index++;
                continue;
            }

            if (text[index] == '}' && --depth == 0)
            {
                expression = text[(start + 2)..index];
                end = index;
                return true;
            }
        }

        expression = string.Empty;
        end = -1;
        return false;
    }

    private static bool IsNameStart(char value) => value is >= 'A' and <= 'Z' ||
                                                    value is >= 'a' and <= 'z' ||
                                                    value == '_';

    private static bool IsNamePart(char value) => IsNameStart(value) || value is >= '0' and <= '9';

    private static string ThrowRequiredVariable(string name, string message)
        => throw new InvalidOperationException($"Variable '{name}' is required{(string.IsNullOrWhiteSpace(message) ? string.Empty : $": {message}")}");

    private static string? ResolveVariable(
        string name,
        IReadOnlyDictionary<string, string> dotenv,
        IReadOnlyDictionary<string, string>? environmentOverrides)
    {
        // Per-call values replace process environment values, preserving MergeWithEnv precedence without global mutation.
        if (TryGetEnvironmentOverride(environmentOverrides, name, out var overrideValue))
            return overrideValue;

        var value = Environment.GetEnvironmentVariable(name);
        if (value is not null) return value;
        return dotenv.TryGetValue(name, out var dotEnvValue) ? dotEnvValue : null;
    }

    private static bool TryGetEnvironmentOverride(
        IReadOnlyDictionary<string, string>? environmentOverrides,
        string name,
        out string value)
    {
        if (environmentOverrides is not null)
        {
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            var found = false;
            var matchedValue = string.Empty;

            foreach (var (key, candidate) in environmentOverrides)
            {
                if (string.Equals(key, name, comparison))
                {
                    matchedValue = candidate;
                    found = true;
                }
            }

            if (found)
            {
                value = matchedValue;
                return true;
            }
        }

        value = null!;
        return false;
    }
}
// ReSharper restore UnusedParameter.Global
// ReSharper restore MergeConditionalExpression
// ReSharper restore CanSimplifyDictionaryTryGetValueWithGetValueOrDefault
 && index + 1 < text.Length && text[index + 1] == '{')
            {
                depth++;
                index++;
                continue;
            }

            if (text[index] == '}' && --depth == 0)
            {
                expression = text[(start + 2)..index];
                end = index;
                return true;
            }
        }

        expression = string.Empty;
        end = -1;
        return false;
    }

    private static bool IsNameStart(char value) => value is >= 'A' and <= 'Z' ||
                                                    value is >= 'a' and <= 'z' ||
                                                    value == '_';

    private static bool IsNamePart(char value) => IsNameStart(value) || value is >= '0' and <= '9';

    private static string ThrowRequiredVariable(string name, string message)
        => throw new InvalidOperationException($"Variable '{name}' is required{(string.IsNullOrWhiteSpace(message) ? string.Empty : $": {message}")}");

    private static string? ResolveVariable(
        string name,
        IReadOnlyDictionary<string, string> dotenv,
        IReadOnlyDictionary<string, string>? environmentOverrides)
    {
        // Per-call values replace process environment values, preserving MergeWithEnv precedence without global mutation.
        if (TryGetEnvironmentOverride(environmentOverrides, name, out var overrideValue))
            return overrideValue;

        var value = Environment.GetEnvironmentVariable(name);
        if (value is not null) return value;
        return dotenv.TryGetValue(name, out var dotEnvValue) ? dotEnvValue : null;
    }

    private static bool TryGetEnvironmentOverride(
        IReadOnlyDictionary<string, string>? environmentOverrides,
        string name,
        out string value)
    {
        if (environmentOverrides is not null)
        {
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            var found = false;
            var matchedValue = string.Empty;

            foreach (var (key, candidate) in environmentOverrides)
            {
                if (string.Equals(key, name, comparison))
                {
                    matchedValue = candidate;
                    found = true;
                }
            }

            if (found)
            {
                value = matchedValue;
                return true;
            }
        }

        value = null!;
        return false;
    }
}
// ReSharper restore UnusedParameter.Global
// ReSharper restore MergeConditionalExpression
// ReSharper restore CanSimplifyDictionaryTryGetValueWithGetValueOrDefault
