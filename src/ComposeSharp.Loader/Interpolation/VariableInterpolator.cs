// Rider inspection rationale: TryGetValue is retained because the lookup and fallback decision are intentionally explicit.
// ReSharper disable CanSimplifyDictionaryTryGetValueWithGetValueOrDefault
// Rider inspection rationale: The current branch shape is retained to keep interpolation behavior easy to follow.
// ReSharper disable MergeConditionalExpression
// Rider inspection rationale: This parameter is part of a public interface contract and is consumed by implementations or callers outside this solution.
// ReSharper disable UnusedParameter.Global
using System.Text;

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
        ArgumentNullException.ThrowIfNull(text);
        var result = new StringBuilder(text.Length);
        Stack<(int Start, int End)>? continuations = null;
        var index = 0;
        var limit = text.Length;

        while (true)
        {
            if (index == limit)
            {
                if (continuations is null || !continuations.TryPop(out var continuation))
                    return result.ToString();

                (index, limit) = continuation;
                continue;
            }

            if (text[index] != '$' || index + 1 == limit)
            {
                result.Append(text[index++]);
                continue;
            }

            var next = text[index + 1];
            if (next == '$')
            {
                result.Append('$');
                index += 2;
                continue;
            }

            var braced = next == '{';
            var nameStart = index + (braced ? 2 : 1);
            if (nameStart == limit || !IsNameStart(text[nameStart]))
            {
                result.Append(text[index++]);
                continue;
            }

            var nameEnd = nameStart + 1;
            while (nameEnd < limit && IsNamePart(text[nameEnd]))
                nameEnd++;

            var name = text[nameStart..nameEnd];
            if (!braced)
            {
                result.Append(ResolveVariable(name, dotenv, environmentOverrides));
                index = nameEnd;
                continue;
            }

            if (nameEnd < limit && text[nameEnd] == '}')
            {
                result.Append(ResolveVariable(name, dotenv, environmentOverrides));
                index = nameEnd + 1;
                continue;
            }

            var operatorEnd = nameEnd;
            var colon = operatorEnd < limit && text[operatorEnd] == ':';
            if (colon)
                operatorEnd++;

            if (operatorEnd == limit || text[operatorEnd] is not ('-' or '+' or '?'))
            {
                result.Append(text[index++]);
                continue;
            }

            var operandStart = operatorEnd + 1;
            var operandEnd = FindClosingBrace(text, operandStart, limit);
            if (operandEnd < 0)
            {
                result.Append(text[index++]);
                continue;
            }

            var value = ResolveVariable(name, dotenv, environmentOverrides);
            var isSet = value is not null && (!colon || value.Length != 0);
            var operation = text[operatorEnd];
            index = operandEnd + 1;

            if (operation == '?' && !isSet)
                ThrowRequiredVariable(name, text[operandStart..operandEnd]);

            if ((operation == '-' && !isSet) || (operation == '+' && isSet))
            {
                // Evaluate only the selected operand, without using the call stack for nesting.
                (continuations ??= new()).Push((index, limit));
                (index, limit) = (operandStart, operandEnd);
            }
            else if (operation != '+')
            {
                result.Append(value);
            }
        }
    }

    private static int FindClosingBrace(string text, int start, int limit)
    {
        // Plain opening braces are literal; a braced reference keeps its closing brace, even when escaped.
        var depth = 1;
        for (var index = start; index < limit; index++)
        {
            if (text[index] == '$' && index + 1 < limit && text[index + 1] == '{')
            {
                depth++;
                index++;
            }
            else if (text[index] == '}' && --depth == 0)
            {
                return index;
            }
        }

        return -1;
    }

    private static bool IsNameStart(char value) =>
        value is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or '_';

    private static bool IsNamePart(char value) => IsNameStart(value) || value is >= '0' and <= '9';

    private static void ThrowRequiredVariable(string name, string message)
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
                    // Process environment assignments are applied in enumeration order, so the last
                    // Windows alias must win when an ordinal dictionary contains multiple casings.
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
