using TeamSlopworks.Infrastructure.Diagnostics;

namespace TeamSlopworks.Infrastructure.Tests;

public sealed class LogRedactorTests
{
    [Theory]
    [InlineData("Bearer test-value", "[REDACTED]")]
    [InlineData("Authorization: Bearer test-value", "[REDACTED]")]
    [InlineData("Password=test-value", "[REDACTED]")]
    [InlineData("Token: test-value", "[REDACTED]")]
    [InlineData("ApiKey='test value'", "[REDACTED]")]
    [InlineData("Host=postgres;Password=my_secret;Database=test", "Host=postgres;[REDACTED];Database=test")]
    [InlineData("sk-test ghp_test eyJhbGciOi.test.signature", "[REDACTED] [REDACTED] [REDACTED]")]
    [InlineData("one\r\ntwo\u2028three", "one  two three")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void Sanitize_RedactsCredentialsAndControlCharacters(string? value, string expected)
    {
        Assert.Equal(expected, LogRedactor.Sanitize(value));
    }

    [Fact]
    public void Sanitize_CapsLengthAfterRedaction()
    {
        var result = LogRedactor.Sanitize($"Bearer hidden {new string('x', 250)}");

        Assert.Equal(200, result.Length);
        Assert.StartsWith("[REDACTED] ", result, StringComparison.Ordinal);
        Assert.EndsWith("...", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(" ", true)]
    [InlineData("Unmarked private document text", false)]
    public void IsSafeErrorDetail_DoesNotAllowUnstructuredContent(string? detail, bool expected)
    {
        Assert.Equal(expected, LogRedactor.IsSafeErrorDetail(detail));
    }
}
