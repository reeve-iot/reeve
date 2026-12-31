using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Api.Routing;
using ReeveWorkflow.AspNetCore;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class WorkflowRouteSurfaceTests
{
    private static IReadOnlyList<string> WorkflowRoutes() => Describe(_ => string.Empty);

    private static IReadOnlyList<string> WorkflowPolicies() => Describe(e =>
        " -> " + string.Join(
            '+',
            e.Metadata.GetOrderedMetadata<IAuthorizeData>()
                .Select(a => a.Policy ?? "(no policy)")
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)));

    private static IReadOnlyList<string> Describe(Func<Endpoint, string> suffix)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddControllers().AddApplicationPart(typeof(WorkflowsController).Assembly);
        builder.Services.AddSingleton(Substitute.For<IWorkflowExecuteStarter>());
        var app = builder.Build();
        app.MapControllers();

        app.MapReeveWorkflowApi();
        app.MapReeveWorkflowBlockApi();
        app.MapReeveWorkflowExpressionApi();
        app.MapReeveWorkflowPortTypesApi();

        return ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(d => d.Endpoints)
            .OfType<RouteEndpoint>()
            .Select(e => new
            {
                Endpoint = (Endpoint)e,
                Methods = e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [],
                Pattern = (e.RoutePattern.RawText ?? string.Empty).TrimStart('/')
            })
            .Where(e => e.Pattern.StartsWith("api/workflow", StringComparison.Ordinal)
                        || e.Pattern.StartsWith("api/expressions", StringComparison.Ordinal))
            .Select(e => $"{string.Join('|', e.Methods.Order(StringComparer.Ordinal))} {e.Pattern}"
                         + suffix(e.Endpoint))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    [Fact]
    public void The_workflow_surface_answers_on_exactly_these_urls()
    {
        WorkflowRoutes().Should().BeEquivalentTo(new[]
        {
            "DELETE api/workflows/debug-sessions/{sessionId:guid}",
            "DELETE api/workflows/{id:guid}",
            "GET api/expressions/context-schema",
            "GET api/workflow-blocks",
            "GET api/workflow-scripting-metadata",
            "GET api/workflows",
            "GET api/workflows/bundle/export",
            "GET api/workflows/debug-sessions/{sessionId:guid}",
            "GET api/workflows/debug-sessions/{sessionId:guid}/snapshots",
            "GET api/workflows/enabled",
            "GET api/workflows/executions",
            "GET api/workflows/executions/{id:guid}",
            "GET api/workflows/{id:guid}",
            "GET api/workflows/{id:guid}/active-runs",
            "GET api/workflows/{id:guid}/dependents",
            "GET api/workflows/{id:guid}/executions",
            "GET api/workflows/{id:guid}/executions/{executionId:guid}",
            "GET api/workflows/{id:guid}/executions/{executionId:guid}/replay",
            "GET api/workflows/{id:guid}/export",
            "GET api/workflows/port-types",
            "GET api/workflows/script-holders",
            "GET api/workflows/{id:guid}/versions",
            "GET api/workflows/{id:guid}/versions/{versionA:int}/diff/{versionB:int}",
            "GET api/workflows/{id:guid}/versions/{versionNumber:int}",
            "POST api/expressions/preview",
            "POST api/workflows",
            "POST api/workflows/analysis",
            "POST api/workflows/bundle/import",
            "POST api/workflows/bundle/validate",
            "POST api/workflows/debug-sessions/{sessionId:guid}/execute",
            "POST api/workflows/executions/{id:guid}/cancel",
            "POST api/workflows/import",
            "POST api/workflows/import/validate",
            "POST api/workflows/{workflowId:guid}/debug-sessions",
            "POST api/workflows/{id:guid}/active-runs/{executionId:guid}/cancel",
            "POST api/workflows/{id:guid}/execute",
            "POST api/workflows/{id:guid}/publish",
            "POST api/workflows/{id:guid}/versions/{versionNumber:int}/rollback",
            "PUT api/workflows/{id:guid}",
            "PUT api/workflows/{id:guid}/enabled"
        }, "moving endpoints between mechanisms must move no URL; the frontend and every existing "
           + "integration test address these by string");
    }

    [Fact]
    public void Every_workflow_url_stays_behind_the_policy_it_is_behind_today()
    {
        WorkflowPolicies().Should().BeEquivalentTo(new[]
        {
            "DELETE api/workflows/debug-sessions/{sessionId:guid} -> automations.manage",
            "DELETE api/workflows/{id:guid} -> automations.manage",
            "GET api/expressions/context-schema -> access-token",
            "GET api/workflow-blocks -> access-token",
            "GET api/workflow-scripting-metadata -> automations.manage",
            "GET api/workflows -> automations.manage",
            "GET api/workflows/bundle/export -> automations.manage",
            "GET api/workflows/debug-sessions/{sessionId:guid} -> automations.manage",
            "GET api/workflows/debug-sessions/{sessionId:guid}/snapshots -> automations.manage",
            "GET api/workflows/enabled -> automations.manage",
            "GET api/workflows/executions -> audit.view",
            "GET api/workflows/executions/{id:guid} -> audit.view",
            "GET api/workflows/{id:guid} -> automations.manage",
            "GET api/workflows/{id:guid}/active-runs -> automations.manage",
            "GET api/workflows/{id:guid}/dependents -> automations.manage",
            "GET api/workflows/{id:guid}/executions -> automations.manage",
            "GET api/workflows/{id:guid}/executions/{executionId:guid} -> automations.manage",
            "GET api/workflows/{id:guid}/executions/{executionId:guid}/replay -> automations.manage",
            "GET api/workflows/{id:guid}/export -> automations.manage",
            "GET api/workflows/port-types -> access-token",
            "GET api/workflows/script-holders -> automations.manage",
            "GET api/workflows/{id:guid}/versions -> automations.manage",
            "GET api/workflows/{id:guid}/versions/{versionA:int}/diff/{versionB:int} -> automations.manage",
            "GET api/workflows/{id:guid}/versions/{versionNumber:int} -> automations.manage",
            "POST api/expressions/preview -> automations.manage",
            "POST api/workflows -> automations.manage",
            "POST api/workflows/analysis -> automations.manage",
            "POST api/workflows/bundle/import -> automations.manage",
            "POST api/workflows/bundle/validate -> automations.manage",
            "POST api/workflows/debug-sessions/{sessionId:guid}/execute -> automations.manage",
            "POST api/workflows/executions/{id:guid}/cancel -> audit.view+home.manage",
            "POST api/workflows/import -> automations.manage",
            "POST api/workflows/import/validate -> automations.manage",
            "POST api/workflows/{id:guid}/active-runs/{executionId:guid}/cancel -> automations.manage",
            "POST api/workflows/{id:guid}/execute -> automations.manage",
            "POST api/workflows/{id:guid}/publish -> automations.manage",
            "POST api/workflows/{id:guid}/versions/{versionNumber:int}/rollback -> WorkflowsRollback+automations.manage",
            "POST api/workflows/{workflowId:guid}/debug-sessions -> automations.manage",
            "PUT api/workflows/{id:guid} -> automations.manage",
            "PUT api/workflows/{id:guid}/enabled -> automations.manage"
        }, "there are FOUR gates here, not just a read/write pair: access-token for the two "
           + "expression endpoints, the block catalogue and the port-type vocabulary, audit.view for the "
           + "execution list, audit.view+home.manage for cancelling any run (an owner cancels their own under "
           + "automations.manage), WorkflowsRollback+automations.manage for rollback");
    }
}
