using System.Text.RegularExpressions;

namespace TeamSlopworks.Infrastructure.Diagnostics;

public static partial class LogRedactor
{
    internal const string Redacted = "[REDACTED]";
    private const int MaxLength = 200;

    public static string Sanitize(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var singleLine = ControlCharacters().Replace(Credentials().Replace(value, Redacted), " ");
        return singleLine.Length <= MaxLength ? singleLine : singleLine[..(MaxLength - 3)] + "...";
    }

    // Free-form diagnostics can contain document text without any recognizable marker.
    public static bool IsSafeErrorDetail(string? detail) => string.IsNullOrWhiteSpace(detail);

    [GeneratedRegex(
        """\b(?:Bearer\s+\S+|(?:password|pwd|secret|token|api[_-]?key|authorization)\s*[:=]\s*(?:Bearer\s+\S+|"[^"]*"|'[^']*'|[^\s;,"']+)|(?:sk-|ghp_|github_pat_)[A-Za-z0-9_-]+|eyJ[A-Za-z0-9_-]*(?:\.[A-Za-z0-9_-]+){0,2})""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Credentials();

    [GeneratedRegex(@"[\p{Cc}\u2028\u2029]")]
    private static partial Regex ControlCharacters();
}
