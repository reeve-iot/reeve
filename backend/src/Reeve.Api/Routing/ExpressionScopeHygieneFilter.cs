using System.Text.Json;
using Reeve.Contracts.Validation;
using ReeveWorkflow.Abstractions;

namespace Reeve.Api.Routing;

public sealed class ExpressionScopeHygieneFilter : IEndpointFilter
{
    private static readonly NoControlCharactersAttribute NoControlCharacters = new();

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        var http = context.HttpContext;
        if (!http.Request.HasJsonContentType() || http.Request.ContentLength == 0)
            return await next(context);

        http.Request.EnableBuffering();
        string? scope;
        try
        {
            if (HasTwoScopes(await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted)))
                return Results.Problem(
                    "The request body names the context scope more than once.", statusCode: StatusCodes.Status400BadRequest);

            http.Request.Body.Position = 0;
            scope = (await http.Request.ReadFromJsonAsync<ExpressionPreviewRequest>(http.RequestAborted))?.ContextScope;
        }
        catch (BadHttpRequestException refused) when (refused.StatusCode != StatusCodes.Status400BadRequest)
        {
            return Results.StatusCode(refused.StatusCode);
        }
        catch (Exception unreadable) when (unreadable is JsonException or BadHttpRequestException or IOException)
        {
            http.Request.Body.Position = 0;
            return await next(context);
        }

        http.Request.Body.Position = 0;

        if (!NoControlCharacters.IsValid(scope))
            return Results.Problem(
                NoControlCharacters.FormatErrorMessage(nameof(ExpressionPreviewRequest.ContextScope)),
                statusCode: StatusCodes.Status400BadRequest);

        return await next(context);
    }

    private static bool HasTwoScopes(JsonDocument body)
    {
        using (body)
        {
            return body.RootElement.ValueKind == JsonValueKind.Object
                && body.RootElement.EnumerateObject().Count(property =>
                    string.Equals(property.Name, nameof(ExpressionPreviewRequest.ContextScope), StringComparison.OrdinalIgnoreCase)) > 1;
        }
    }
}
