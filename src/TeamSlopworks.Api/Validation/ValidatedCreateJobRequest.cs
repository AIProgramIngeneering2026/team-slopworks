using TeamSlopworks.Api.Errors;

namespace TeamSlopworks.Api.Validation;

public sealed record ValidatedCreateJobRequest(
    string IdempotencyKey,
    string Language,
    byte[] PdfBytes,
    string RequestHash);

public sealed record CreateJobValidationResult(
    ValidatedCreateJobRequest? Value,
    ApiProblemDetails? Error)
{
    public bool IsSuccess => Value is not null && Error is null;
}
