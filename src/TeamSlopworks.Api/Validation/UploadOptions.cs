namespace TeamSlopworks.Api.Validation;

public sealed class UploadOptions
{
    public const string SectionName = "Upload";
    public long MaxRequestBodyBytes { get; set; } = 20 * 1024 * 1024;
    public int PollingIntervalSeconds { get; set; } = 2;
}
