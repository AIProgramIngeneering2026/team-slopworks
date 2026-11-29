namespace TeamSlopworks.Infrastructure.Processing;

public sealed class WorkerOptions
{
    public const string SectionName = "Worker";

    public int PollIntervalMs { get; set; } = 100;

    public bool Enabled { get; set; } = true;
}
