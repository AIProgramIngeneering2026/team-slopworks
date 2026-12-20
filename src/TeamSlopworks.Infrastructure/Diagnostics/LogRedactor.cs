namespace TeamSlopworks.Infrastructure.Diagnostics;

public static class LogRedactor
{
    public static string Sanitize(string? value) => value ?? string.Empty;
}
