using TeamSlopworks.Api.Errors;
using TeamSlopworks.Api.Validation;

namespace TeamSlopworks.Api;

public static class ApiErrorHandlingExtensions
{
    public static IServiceCollection AddApiValidationAndErrors(
        this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<UploadOptions>(configuration.GetSection(UploadOptions.SectionName));
        services.AddExceptionHandler<ApiExceptionHandler>();
        services.AddScoped<ICreateJobRequestValidator, CreateJobRequestValidator>();
        return services;
    }

    public static WebApplication UseApiErrorHandling(this WebApplication app)
    {
        app.UseExceptionHandler(_ => { });
        return app;
    }
}
