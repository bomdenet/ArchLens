namespace ArchLens.Analysis;

/// <summary>
/// Matches namespace and symbol names against simple glob patterns (* and ?).
/// Example: "MyApp.Domain.*" matches "MyApp.Domain.Order" and "MyApp.Domain.Entities.Order".
/// </summary>
public static class GlobMatcher
{
    public static bool IsMatch(string? input, string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern) || pattern == "*")
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        int si = 0, pi = 0, starIdx = -1, matchIdx = 0;
        while (si < input.Length)
        {
            if (pi < pattern.Length && (pattern[pi] == '?' || char.ToUpperInvariant(pattern[pi]) == char.ToUpperInvariant(input[si])))
            {
                si++;
                pi++;
            }
            else if (pi < pattern.Length && pattern[pi] == '*')
            {
                starIdx = pi++;
                matchIdx = si;
            }
            else if (starIdx != -1)
            {
                pi = starIdx + 1;
                si = ++matchIdx;
            }
            else
            {
                return false;
            }
        }

        while (pi < pattern.Length && pattern[pi] == '*')
        {
            pi++;
        }

        return pi == pattern.Length;
    }

    public static bool MatchesAny(string? input, IEnumerable<string> patterns) =>
        patterns.Any(p => !string.IsNullOrWhiteSpace(p) && IsMatch(input, p));

    /// <summary>
    /// Rejects regex/bracket syntax such as '[' or ']' that is unsupported by ArchLens '*'/'?' globs
    /// and would otherwise silently match nothing.
    /// </summary>
    public static void ValidatePattern(string? pattern, string context)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return;
        }

        if (pattern.Contains('[', StringComparison.Ordinal) || pattern.Contains(']', StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Invalid glob pattern '{pattern}' in {context}: bracket expressions ('[' / ']') are not supported. Use '*' and '?' wildcards.");
        }
    }
}
