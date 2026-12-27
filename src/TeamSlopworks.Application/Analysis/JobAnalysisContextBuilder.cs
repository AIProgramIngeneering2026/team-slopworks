using TeamSlopworks.Application.Storage;
using TeamSlopworks.Domain;

namespace TeamSlopworks.Application.Analysis;

public static class JobAnalysisContextBuilder
{
    public const int DefaultAttemptNumber = 1;

    public static JobAnalysisToolInput Build(JobRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(record.Job);

        var state = record.Job.State;

        return state.Status switch
        {
            JobStatus.Done => new JobAnalysisToolInput(
                record.Id,
                DefaultAttemptNumber,
                "done",
                record.Language,
                state.Result?.WordCount ?? 0,
                state.Result?.CharacterCount ?? 0,
                ErrorCode: null),
            JobStatus.Failed => new JobAnalysisToolInput(
                record.Id,
                DefaultAttemptNumber,
                "failed",
                record.Language,
                WordCount: null,
                CharacterCount: null,
                ErrorCode: string.IsNullOrWhiteSpace(state.Failure?.Code)
                    ? "processing_failed"
                    : state.Failure.Code),
            _ => throw new InvalidOperationException(
                $"Job '{record.Id}' must be completed (Done or Failed) to build analysis input, but was {state.Status}.")
        };
    }
}
