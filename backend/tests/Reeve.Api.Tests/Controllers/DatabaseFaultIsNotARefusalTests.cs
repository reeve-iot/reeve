using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Npgsql;
using Reeve.Api.Controllers;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Application.Repositories;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Api.Tests.Controllers;

public sealed class DatabaseFaultIsNotARefusalTests
{
    private static readonly Guid UserId = Guid.Parse("a1a1a1a1-1111-4111-8111-111111111111");

    public static TheoryData<string> Shapes() => new() { "ef10-query", "ef10-save", "ef11-query", "ef11-save" };

    private static Exception DatabaseFault(string shape)
    {
        var npgsql = new NpgsqlException("Exception while reading from stream", new TimeoutException());
        const string Transient = "An exception has been raised that is likely due to a transient failure.";
        return shape switch
        {
            "ef10-query" => new InvalidOperationException(Transient, npgsql),
            "ef10-save" => new InvalidOperationException(Transient, new DbUpdateException("save", npgsql)),
            "ef11-query" => npgsql,
            "ef11-save" => new DbUpdateException("save", npgsql),
            _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null),
        };
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task An_action_flow_start_lets_a_database_fault_through(string shape)
    {
        var fault = DatabaseFault(shape);
        var orchestrator = Substitute.For<IConfigFlowOrchestrator>();
        orchestrator.StartActionFlowAsync(UserId, Arg.Any<Guid>(), "commission", Arg.Any<CancellationToken>())
            .Returns<Task<(string, ConfigFlowStep)>>(_ => throw fault);
        var controller = WithUser(new PluginActionFlowController(orchestrator, Reeve.Api.Tests.Flows.StartsHere.Instance, Reeve.Api.Tests.Flows.FlowRouters.Plain()));

        var act = () => controller.Start(Guid.NewGuid(), "commission", CancellationToken.None);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(fault);
    }

    [Fact]
    public async Task An_action_flow_start_still_refuses_a_domain_invalid_operation()
    {
        var orchestrator = Substitute.For<IConfigFlowOrchestrator>();
        orchestrator.StartActionFlowAsync(UserId, Arg.Any<Guid>(), "commission", Arg.Any<CancellationToken>())
            .Returns<Task<(string, ConfigFlowStep)>>(_ => throw new InvalidOperationException("The plugin is not running."));
        var controller = WithUser(new PluginActionFlowController(orchestrator, Reeve.Api.Tests.Flows.StartsHere.Instance, Reeve.Api.Tests.Flows.FlowRouters.Plain()));

        var result = await controller.Start(Guid.NewGuid(), "commission", CancellationToken.None);

        result.Result.Should().BeOfType<BadRequestObjectResult>();
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public async Task An_index_sync_does_not_accept_a_database_fault_it_could_not_record(string shape)
    {
        var fault = DatabaseFault(shape);
        var indexes = Substitute.For<IResourceIndexService>();
        indexes.SyncIndexAsync(UserId, Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ => throw fault);
        var controller = WithUser(new ResourceIndexesController(indexes, Substitute.For<Microsoft.Extensions.Hosting.IHostApplicationLifetime>()));

        var act = () => controller.SyncIndex(Guid.NewGuid());

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(fault);
    }

    [Fact]
    public async Task An_index_sync_still_accepts_a_failure_recorded_on_the_index()
    {
        var indexes = Substitute.For<IResourceIndexService>();
        indexes.SyncIndexAsync(UserId, Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ => throw new InvalidOperationException("The index document is not valid."));
        var controller = WithUser(new ResourceIndexesController(indexes, Substitute.For<Microsoft.Extensions.Hosting.IHostApplicationLifetime>()));

        var result = await controller.SyncIndex(Guid.NewGuid());

        result.Should().BeOfType<AcceptedResult>();
    }

    private static T WithUser<T>(T controller) where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, UserId.ToString())], "test")),
            },
        };
        return controller;
    }
}
