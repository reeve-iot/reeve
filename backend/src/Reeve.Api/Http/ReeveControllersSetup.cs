using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Reeve.Contracts.Validation;

namespace Reeve.Api.Http;

public static class ReeveControllersSetup
{
    private const string ErrorCodeKey = "errorCode";

    public static IMvcBuilder AddReeveControllers(this IServiceCollection services) =>
        services.AddControllers()
            .AddJsonOptions(options => options.JsonSerializerOptions.AllowDuplicateProperties = false)
            .ConfigureApiBehaviorOptions(options => options.InvalidModelStateResponseFactory = InvalidModelStateResponse);

    private static IActionResult InvalidModelStateResponse(ActionContext context)
    {
        var factory = context.HttpContext.RequestServices.GetRequiredService<ProblemDetailsFactory>();
        var problem = factory.CreateValidationProblemDetails(context.HttpContext, context.ModelState);
        if (ErrorCodeOf(context) is { } code)
            problem.Extensions[ErrorCodeKey] = code;
        return new BadRequestObjectResult(problem) { ContentTypes = { "application/problem+json", "application/problem+xml" } };
    }

    private static string? ErrorCodeOf(ActionContext context)
    {
        var failed = context.ModelState.Where(entry => entry.Value?.Errors.Count > 0).Select(entry => entry.Key).ToList();
        return context.ActionDescriptor.Parameters
            .OfType<ControllerParameterDescriptor>()
            .SelectMany(parameter => parameter.ParameterType.GetProperties())
            .Where(property => failed.Contains(property.Name, StringComparer.OrdinalIgnoreCase))
            .Select(property => property.GetCustomAttributes(typeof(ValidationErrorCodeAttribute), inherit: true))
            .SelectMany(attributes => attributes.OfType<ValidationErrorCodeAttribute>())
            .Select(attribute => attribute.Code)
            .FirstOrDefault();
    }
}
