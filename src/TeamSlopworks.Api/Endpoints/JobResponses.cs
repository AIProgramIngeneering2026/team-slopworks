using System.Text.Json.Serialization;
using TeamSlopworks.Api.Errors;
using TeamSlopworks.Application.Storage;
using TeamSlopworks.Domain;

namespace TeamSlopworks.Api.Endpoints;

public sealed record ProcessingResultResponse(string Text, long WordCount, long CharacterCount);

public sealed record JobResponse(
    Guid Id,
    string Status,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProcessingResultResponse? Result = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ApiProblemDetails? Error = null);

internal static class JobResponseMapper
{
    public static JobResponse ToResponse(JobRecord record, JobState state) => state.Status switch
    {
        JobStatus.Created => new(record.Id, "created"),
        JobStatus.Running => new(record.Id, "running"),
        JobStatus.Done when state.Result is { } result => new(record.Id, "done",
            Result: new(result.Text, result.WordCount, result.CharacterCount)),
        JobStatus.Failed when state.Failure is { } failure => new(record.Id, "failed",
            Error: ApiProblemResults.ToJobFailureProblem(record.Id, failure)),
        _ => throw new InvalidOperationException("The job snapshot is inconsistent.")
    };
}
