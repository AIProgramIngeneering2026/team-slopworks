using Microsoft.AspNetCore.Http.Features;
using TeamSlopworks.Api;
using TeamSlopworks.Api.Endpoints;
using TeamSlopworks.Api.Validation;
using TeamSlopworks.Infrastructure;

var builder = WebApplication.CreateBuilder(args);
var maxRequestBodyBytes = builder.Configuration.GetValue(
    $"{UploadOptions.SectionName}:{nameof(UploadOptions.MaxRequestBodyBytes)}",
    new UploadOptions().MaxRequestBodyBytes);

builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = maxRequestBodyBytes);
builder.Services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit = maxRequestBodyBytes);
builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddProcessing(builder.Configuration);
builder.Services.AddApiValidationAndErrors(builder.Configuration);

var app = builder.Build();
app.UseApiErrorHandling();
await app.Services.ApplyDatabaseMigrationsAsync();
app.MapJobEndpoints();

app.Run();

public partial class Program;
