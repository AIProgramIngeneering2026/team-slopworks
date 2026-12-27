using TeamSlopworks.Application.Tools;

namespace TeamSlopworks.Application.Analysis;

public interface IJobAdvisorResponder
{
    Task<ToolResult<string>> RespondAsync(JobAnalysisToolInput input, CancellationToken cancellationToken);
}
