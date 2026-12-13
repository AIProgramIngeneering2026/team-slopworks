namespace TeamSlopworks.Infrastructure.Processing;

public sealed class OcrOptions
{
    public const string SectionName = "Ocr";

    public string? BaseUrl { get; set; }

    public int AttemptTimeoutMs { get; set; } = 5000;

    public int TotalTimeoutMs { get; set; } = 12000;

    public int MaxRetries { get; set; } = 1;

    public int RetryDelayMs { get; set; }
}
