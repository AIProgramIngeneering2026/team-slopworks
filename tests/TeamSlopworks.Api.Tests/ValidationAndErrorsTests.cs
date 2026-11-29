using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using TeamSlopworks.Api.Errors;
using TeamSlopworks.Api.Validation;
using TeamSlopworks.Domain;

namespace TeamSlopworks.Api.Tests;

public sealed class ValidationAndErrorsTests
{
    [Fact]
    public async Task DefaultParametersProduceSameHash()
    {
        var pdf = "%PDF-dummy"u8.ToArray();
        var expectedHash = Convert.ToHexStringLower(SHA256.HashData("lang:ru\n%PDF-dummy"u8));

        foreach (var parameters in new[] { null, "{}", """{"language":"ru"}""" })
        {
            var request = await CreateRequestAsync(pdf, parameters);
            var result = await ValidateAsync(request);
            Assert.True(result.IsSuccess);
            Assert.Equal("ru", result.Value!.Language);
            Assert.Equal(expectedHash, result.Value.RequestHash);
        }
    }

    [Fact]
    public async Task ZipDisguisedAsPdfIsRejected()
    {
        var request = await CreateRequestAsync([0x50, 0x4b, 0x03, 0x04, 0x00]);
        AssertProblem(await ValidateAsync(request), 422, "unsupported_file_format", "file");
    }

    [Fact]
    public async Task EmptyFileIsRejected()
    {
        var request = await CreateRequestAsync([]);
        AssertProblem(await ValidateAsync(request), 422, "invalid_parameters", "file");
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("contains space", null)]
    [InlineData("first", "second")]
    public async Task InvalidKeyIsRejected(string? first, string? second)
    {
        var request = await CreateRequestAsync("%PDF-"u8.ToArray());
        request.Headers["Idempotency-Key"] = second is null
            ? new StringValues(first)
            : new StringValues([first!, second]);
        AssertProblem(await ValidateAsync(request), 422, "invalid_parameters", "Idempotency-Key");
    }

    [Theory]
    [InlineData("""{"language":"de"}""", 422, "invalid_parameters", "parameters.language")]
    [InlineData("""{"language":null}""", 422, "invalid_parameters", "parameters.language")]
    [InlineData("""{"extra":true}""", 422, "invalid_parameters", "parameters")]
    [InlineData("{", 400, "invalid_request", "parameters")]
    public async Task InvalidParametersAreRejected(string parameters, int status, string code, string field)
    {
        var request = await CreateRequestAsync("%PDF-"u8.ToArray(), parameters);
        AssertProblem(await ValidateAsync(request), status, code, field);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MultipartBodyLimitIncludesOverheadAndAllowsExactLimit(bool hasContentLength)
    {
        foreach (var exceedsLimit in new[] { true, false })
        {
            var request = await CreateRequestAsync("%PDF-"u8.ToArray());
            var maxBytes = request.Body.Length - (exceedsLimit ? 1 : 0);
            if (!hasContentLength)
            {
                request.ContentLength = null;
            }

            var result = await ValidateAsync(request, maxBytes);
            if (exceedsLimit)
            {
                AssertProblem(result, 413, "payload_too_large", "file");
            }
            else
            {
                Assert.True(result.IsSuccess);
            }
        }
    }

    [Theory]
    [InlineData("application/json")]
    [InlineData("application/x-www-form-urlencoded")]
    public async Task NonMultipartBodyIsRejected(string contentType)
    {
        var request = new DefaultHttpContext().Request;
        request.ContentType = contentType;
        AssertProblem(await ValidateAsync(request), 415, "unsupported_media_type", "body");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OversizedBodyWithoutContentLengthTakesPriority(bool validMediaType)
    {
        var request = await CreateRequestAsync("%PDF-"u8.ToArray());
        request.ContentLength = null;
        request.Headers.Remove("Idempotency-Key");
        if (!validMediaType)
        {
            request.ContentType = "application/json";
        }

        AssertProblem(await ValidateAsync(request, request.Body.Length - 1), 413, "payload_too_large", "file");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandlerReturnsProblemJsonWithoutExceptionDetails(bool invalidTransition)
    {
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        using var body = new MemoryStream();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Path = "/jobs";
        context.Response.Body = body;
        var handler = new ApiExceptionHandler(Options.Create(new UploadOptions()));

        var exception = invalidTransition
            ? new InvalidJobTransitionException(JobStatus.Done, JobStatus.Running)
            : new InvalidOperationException("secret /etc/passwd SELECT * FROM Jobs");
        Assert.True(await handler.TryHandleAsync(context, exception, CancellationToken.None));
        Assert.Equal(500, context.Response.StatusCode);
        Assert.Equal("application/problem+json", context.Response.ContentType);
        body.Position = 0;
        using var document = await JsonDocument.ParseAsync(body);
        var problem = document.RootElement;
        Assert.Equal("internal_error", problem.GetProperty("code").GetString());
        Assert.Equal(500, problem.GetProperty("status").GetInt32());
        Assert.Equal("/jobs", problem.GetProperty("instance").GetString());
        Assert.Empty(problem.GetProperty("errors").EnumerateObject());
        foreach (var secret in new[] { "secret", "/etc/passwd", "SELECT", "StackTrace" })
        {
            Assert.DoesNotContain(secret, problem.GetRawText(), StringComparison.OrdinalIgnoreCase);
        }
    }

    private static async Task<HttpRequest> CreateRequestAsync(byte[] bytes, string? parameters = null)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "file", "scan.pdf");
        if (parameters is not null)
        {
            form.Add(new StringContent(parameters), "parameters");
        }

        var body = await form.ReadAsByteArrayAsync();
        var request = new DefaultHttpContext().Request;
        request.Path = "/jobs";
        request.ContentType = form.Headers.ContentType!.ToString();
        request.ContentLength = body.Length;
        request.Headers["Idempotency-Key"] = "test-key";
        request.Body = new MemoryStream(body);
        return request;
    }

    private static Task<CreateJobValidationResult> ValidateAsync(HttpRequest request, long? maxBytes = null)
    {
        var options = new UploadOptions();
        if (maxBytes is long limit)
        {
            options.MaxRequestBodyBytes = limit;
        }

        return new CreateJobRequestValidator(Options.Create(options)).ValidateAsync(request, CancellationToken.None);
    }

    private static void AssertProblem(CreateJobValidationResult result, int status, string code, string field)
    {
        Assert.False(result.IsSuccess);
        Assert.Null(result.Value);
        var error = Assert.IsType<ApiProblemDetails>(result.Error);
        Assert.Equal(status, error.Status);
        Assert.Equal(code, error.Code);
        Assert.NotEmpty(error.Errors[field]);
    }
}
