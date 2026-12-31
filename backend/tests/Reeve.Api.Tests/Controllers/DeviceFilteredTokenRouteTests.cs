using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Api.Authentication;
using Reeve.Api.Controllers;
using Reeve.Api.Hubs;
using Reeve.Api.Routing;
using Reeve.Domain.Permissions;
using ReeveWorkflow.AspNetCore;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class DeviceFilteredTokenRouteTests
{
    private static readonly string[] AuthoringPolicies =
    [
        PermissionCodes.AutomationsManage, PermissionCodes.HelpersManage, PermissionCodes.BlueprintsInstall,
    ];

    [Fact]
    public void Every_write_under_an_authoring_permission_refuses_a_device_filtered_token_unless_listed_here()
    {
        var unmarked = Routes()
            .Where(route => route.Writes && route.Authors && !route.Refuses)
            .Select(route => route.Name);

        unmarked.Should().BeEquivalentTo(new[]
        {
            "DELETE api/automation-folders/{id:guid}",
            "DELETE api/automations/{id:guid}",
            "DELETE api/automations/{id:guid}/triggers/{triggerId:guid}",
            "DELETE api/blueprints/installations/{installationId:guid}",
            "DELETE api/blueprints/installed/{repoId:guid}/{slug}",
            "DELETE api/helpers/{id:guid}",
            "DELETE api/workflows/debug-sessions/{sessionId:guid}",
            "DELETE api/workflows/{id:guid}",
            "POST api/automation-folders",
            "POST api/automations/webhooks/{webhookId}/replay/{invocationId}",
            "POST api/blueprint-installations/validate-all",
            "POST api/expressions/preview",
            "POST api/workflows/analysis",
            "POST api/workflows/bundle/validate",
            "POST api/workflows/import/validate",
            "POST api/workflows/{id:guid}/active-runs/{executionId:guid}/cancel",
            "POST api/workflows/{id:guid}/execute",
            "PUT api/automation-folders/{id:guid}",
        }, "a new route that writes under these permissions must say whether a device-filtered token may call it");
    }

    [Fact]
    public void The_debugger_hub_refuses_a_device_filtered_token_and_the_run_watching_hub_does_not()
    {
        var hubs = Routes().Where(route => route.Hub).ToList();

        hubs.Where(route => route.Refuses).Select(route => route.Name).Should()
            .NotBeEmpty().And.OnlyContain(name => name.Contains("hubs/workflow-debug"));
        hubs.Where(route => !route.Refuses).Select(route => route.Name).Should()
            .NotBeEmpty().And.OnlyContain(name => !name.Contains("hubs/workflow-debug"));
    }

    private sealed record Route(string Name, bool Writes, bool Authors, bool Refuses, bool Hub);

    private static List<Route> Routes()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddControllers().AddApplicationPart(typeof(WorkflowsController).Assembly);
        builder.Services.AddSignalR();
        builder.Services.AddSingleton(Substitute.For<IWorkflowExecuteStarter>());
        var app = builder.Build();
        app.MapControllers();
        app.MapReeveWorkflowApi();
        app.MapReeveWorkflowBlockApi();
        app.MapReeveWorkflowExpressionApi();
        app.MapHub<WorkflowDebugHub>(WorkflowDebugHub.Route);
        app.MapHub<WorkflowExecutionHub>(WorkflowExecutionHub.Route);

        return
        [
            .. ((IEndpointRouteBuilder)app).DataSources
                .SelectMany(source => source.Endpoints)
                .OfType<RouteEndpoint>()
                .SelectMany(Describe),
        ];
    }

    private static IEnumerable<Route> Describe(RouteEndpoint endpoint)
    {
        var pattern = (endpoint.RoutePattern.RawText ?? string.Empty).TrimStart('/');
        var hub = endpoint.Metadata.GetMetadata<HubMetadata>() is not null;
        var authors = endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>()
            .Any(data => AuthoringPolicies.Contains(data.Policy));
        var refuses = endpoint.Metadata.GetMetadata<RefusesDeviceFilteredTokenAttribute>() is not null
            || endpoint.Metadata.GetMetadata<RefusesDeviceFilteredTokenSwitchingOnAttribute>() is not null;

        var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["GET"];
        return methods.Select(method => new Route(
            $"{method} {pattern}", !hub && !HttpMethods.IsGet(method), authors, refuses, hub));
    }
}
