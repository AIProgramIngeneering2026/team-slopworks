using System.Net;

namespace TeamSlopworks.Infrastructure.Processing;

public sealed record OcrHttpResponse(
    HttpStatusCode StatusCode,
    string? ContentType,
    string? ContractVersion,
    string Body);
