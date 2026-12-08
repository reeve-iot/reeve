using System.Text.Json;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Reeve.PluginAbstractions.Automations;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Model;
using LibraryImportValidation = ReeveWorkflow.Abstractions.WorkflowImportValidationResult;
using WorkflowImportValidationResult = Reeve.Contracts.WorkflowImportValidationResult;
using IWorkflowService = Reeve.Application.Automations.IWorkflowService;

namespace Reeve.Api.Routing;

public sealed class ReeveImportValidationEndpoint
{
    public static ReeveImportValidationEndpoint Instance { get; } = new();
}

public sealed class WorkflowImportValidationShapeFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        var http = context.HttpContext;
        if (http.GetEndpoint()?.Metadata.GetMetadata<ReeveImportValidationEndpoint>() is null)
            return await next(context).ConfigureAwait(false);

        if (!http.Request.HasJsonContentType())
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);

        WorkflowExportDto? export;
        try
        {
            export = await http.Request.ReadFromJsonAsync<WorkflowExportDto>(http.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return Refused("The request body is not a workflow export.");
        }

        if (export is null)
            return Refused("A request body is required.");
        if (WorkflowRowSettings.Refusal(export.ExecutionTimeoutSeconds, export.RetryPolicyJson) is { } rowRefusal)
            return Refused(rowRefusal);

        var service = http.RequestServices.GetRequiredService<IWorkflowService>();
        return TypedResults.Ok(await service.ValidateWorkflowImportAsync(
            export.DefinitionJson, export.InputParametersJson, export.OutputParametersJson, http.RequestAborted).ConfigureAwait(false));
    }

    private static Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult Refused(string detail) =>
        TypedResults.Problem(new ProblemDetails { Status = StatusCodes.Status400BadRequest, Detail = detail });
}

public static class WorkflowImportValidationShape
{
    public static RouteGroupBuilder KeepReevesImportValidationShape(this RouteGroupBuilder group)
    {
        ArgumentNullException.ThrowIfNull(group);

        group.AddEndpointFilter<WorkflowImportValidationShapeFilter>();
        ((IEndpointConventionBuilder)group).Finally(builder =>
        {
            for (var i = 0; i < builder.Metadata.Count; i++)
            {
                if (builder.Metadata[i] is not IProducesResponseTypeMetadata produces
                    || produces.Type != typeof(LibraryImportValidation)) continue;

                builder.Metadata[i] = new ProducesResponseTypeMetadata(
                    produces.StatusCode, typeof(WorkflowImportValidationResult), [.. produces.ContentTypes]);
                builder.Metadata.Add(ReeveImportValidationEndpoint.Instance);
                break;
            }
        });

        return group;
    }
}
