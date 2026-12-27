using TeamSlopworks.Application.Tools;

namespace TeamSlopworks.Application.Analysis;

public sealed class MockJobAdvisorTool(IJobAdvisorResponder responder) : ITool<JobAnalysisToolInput, string>
{
    public const string ToolName = "job_advisor";

    private readonly IJobAdvisorResponder _responder = responder ?? throw new ArgumentNullException(nameof(responder));

    public string Name => ToolName;

    public Task<ToolResult<string>> ExecuteAsync(JobAnalysisToolInput input, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (input is null)
        {
            return Task.FromResult<ToolResult<string>>(
                new ToolResult<string>.Failure(new ToolError("invalid_parameters", "Input must not be null.")));
        }

        return _responder.RespondAsync(input, cancellationToken);
    }
}
