namespace TeamSlopworks.Infrastructure.Files;

public sealed class StorageOptions
{
    public const string SectionName = "Storage";

    public string Provider { get; set; } = "Sqlite";
    public string ConnectionString { get; set; } = "Data Source=data/slopworks.db";
    public string FilesDirectory { get; set; } = "data/files";
}
