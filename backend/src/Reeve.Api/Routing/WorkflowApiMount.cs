using Microsoft.AspNetCore.Mvc;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using ReeveWorkflow.AspNetCore;
using CompilationOptions = ReeveWorkflow.Core.Compilation.CompilationOptions;
using PortTypeVocabularyResponse = ReeveWorkflow.Editor.PortTypeVocabularyResponse;

namespace Reeve.Api.Routing;

public static class WorkflowApiMount
{
    public static RouteGroupBuilder MapReeveWorkflowApi(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapWorkflowApi("/api/workflows")
            .KeepReevesImportValidationShape()
            .AcknowledgeWrites()
            .RequireAuthorization(PermissionCodes.AutomationsManage);

    public static RouteGroupBuilder MapReeveWorkflowBlockApi(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapWorkflowBlockApi("/api/workflow-blocks")
            .AcknowledgeWrites()
            .RequireAuthorization(AuthorizationPolicies.AccessToken);

    public static RouteGroupBuilder MapReeveWorkflowExpressionApi(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapWorkflowExpressionApi("/api/expressions")
            .AddEndpointFilter<ExpressionScopeHygieneFilter>()
            .AcknowledgeWrites()
            .RequireAuthorization(PermissionCodes.AutomationsManage);

    public static IEndpointConventionBuilder MapReeveWorkflowPortTypesApi(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapGet("/api/workflows/port-types", GetPortTypes)
            .RequireAuthorization(AuthorizationPolicies.AccessToken);

    private static IResult GetPortTypes([FromServices] CompilationOptions options, [FromServices] IServiceProvider services) =>
        Results.Ok(PortTypeVocabularyResponse.From(options.Vocabulary, services));
}
