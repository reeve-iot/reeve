using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Api.Http;
using Reeve.Application.Configuration;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Grains;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class PluginPoolsControllerTests
{
    private static readonly Guid ActorId = Guid.Parse("22222222-2222-4222-8222-222222222222");

    [Fact]
    public async Task List_answers_200_with_the_pools()
    {
        var service = Substitute.For<IPluginPoolService>();
        var since = DateTimeOffset.UnixEpoch;
        service.ListAsync(ActorId, Arg.Any<CancellationToken>()).Returns(new[]
        {
            new PluginPoolView("default", "Default", true, null, null, []),
            new PluginPoolView("garage", "Garage", true, since, "1.2.3", [], Python: "Python 3.14"),
        });

        var result = await CreateController(service).List(CancellationToken.None);

        var pools = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeAssignableTo<IReadOnlyList<PluginPoolResponse>>().Subject;
        pools.Select(p => p.Id).Should().Equal("default", "garage");
        pools[1].Should().BeEquivalentTo(new PluginPoolResponse("garage", "Garage", true, since, "1.2.3", [], Python: "Python 3.14"));
    }

    [Fact]
    public async Task Details_answers_the_replicas_and_instances_of_the_pool()
    {
        var service = Substitute.For<IPluginPoolService>();
        var instanceId = Guid.NewGuid();
        var at = DateTimeOffset.UnixEpoch;
        service.GetDetailsAsync(ActorId, "garage", Arg.Any<CancellationToken>()).Returns(new PluginPoolDetailsView(
            new PluginPoolView("garage", "Garage", true, null, null, []),
            [new PluginPoolReplicaView("abc", "host-1", PluginPoolReplicaState.Active, "1.2.3", at, at)],
            [new PluginPoolDetailInstanceView(instanceId, "Hall", "acme", true, PluginPoolInstanceState.Failed, null, null, "start_failed", "No port", "abc", 3, at)],
            StatesReadable: true,
            PlacementReadable: false));

        var result = await CreateController(service).Details("garage", CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeEquivalentTo(new PluginPoolDetailsResponse(
            new PluginPoolResponse("garage", "Garage", true, null, null, []),
            [new PluginPoolReplicaResponse("abc", "host-1", PluginPoolReplicaState.Active, "1.2.3", at, at)],
            [new PluginPoolDetailInstanceResponse(instanceId, "Hall", "acme", true, PluginPoolInstanceState.Failed, null, null, "start_failed", "No port", "abc", 3, at)],
            true,
            false));
    }

    [Fact]
    public async Task Details_of_an_unknown_pool_answers_404()
    {
        var service = Substitute.For<IPluginPoolService>();
        service.GetDetailsAsync(ActorId, "nowhere", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<PluginPoolDetailsView>(new PluginPoolRefusedException(PoolRequestRefusals.PoolUnknownCode, "Unknown pool.")));

        var result = await CreateController(service).Details("nowhere", CancellationToken.None);

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [Fact]
    public async Task List_answers_the_types_of_each_pool_with_their_instances()
    {
        var service = Substitute.For<IPluginPoolService>();
        var instanceId = Guid.NewGuid();
        service.ListAsync(ActorId, Arg.Any<CancellationToken>()).Returns(new[]
        {
            new PluginPoolView("default", "Default", true, null, null, []),
            new PluginPoolView("garage", "Garage", true, null, null,
            [
                new PluginPoolTypeView("acme-pooled", "Acme", [new PluginPoolInstanceView(instanceId, "Hall", true, "default")]),
                new PluginPoolTypeView("acme-gone", null, [], "Python 3.15", "Choose Python 3.15."),
            ]),
        });

        var result = await CreateController(service).List(CancellationToken.None);

        var pools = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeAssignableTo<IReadOnlyList<PluginPoolResponse>>().Subject;
        pools[0].Types.Should().NotBeNull().And.BeEmpty();
        pools[1].Types.Should().BeEquivalentTo(new[]
        {
            new PluginPoolTypeResponse("acme-pooled", "Acme", [new PluginPoolInstanceResponse(instanceId, "Hall", true, "default")]),
            new PluginPoolTypeResponse("acme-gone", null, [], "Python 3.15", "Choose Python 3.15."),
        }, options => options.WithStrictOrdering());
    }

    [Fact]
    public async Task Spread_answers_200_with_the_number_asked_to_move()
    {
        var service = Substitute.For<IPluginPoolService>();
        service.SpreadAsync(ActorId, "garage", Arg.Any<CancellationToken>()).Returns(2);

        var result = await CreateController(service).Spread("garage", CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(new PluginPoolSpreadResponse(2));
    }

    [Theory]
    [InlineData(SpreadRefusals.TooFewReplicasCode, StatusCodes.Status409Conflict)]
    [InlineData(SpreadRefusals.MixedBuildsCode, StatusCodes.Status409Conflict)]
    [InlineData(SpreadRefusals.UnderWayCode, StatusCodes.Status409Conflict)]
    [InlineData(PoolRequestRefusals.PoolNotConnectedCode, StatusCodes.Status409Conflict)]
    [InlineData(PoolRequestRefusals.SpreadUnansweredCode, StatusCodes.Status409Conflict)]
    [InlineData(PoolRequestRefusals.PoolUnknownCode, StatusCodes.Status404NotFound)]
    public async Task Spread_answers_a_refusal_with_its_status_code_and_text(string code, int status)
    {
        var service = Substitute.For<IPluginPoolService>();
        service.SpreadAsync(ActorId, "garage", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<int>(new PluginPoolRefusedException(code, "Do this instead.")));

        var result = await CreateController(service).Spread("garage", CancellationToken.None);

        var refused = result.Result.Should().BeOfType<ObjectResult>().Subject;
        refused.StatusCode.Should().Be(status);
        var problem = refused.Value.Should().BeAssignableTo<ProblemDetails>().Subject;
        problem.Detail.Should().Be("Do this instead.");
        JsonSerializer.Serialize(problem).Should().Contain(code);
    }

    [Fact]
    public async Task Deploy_answers_201_with_the_pool_and_its_application_and_passes_the_actor_and_the_request()
    {
        var applicationId = Guid.NewGuid();
        var request = new PluginPoolDeployRequest { Id = "garage", Name = "Garage", RequirementsFingerprint = "fingerprint" };
        var service = Substitute.For<IPluginPoolService>();
        service.DeployAsync(ActorId, request, Arg.Any<CancellationToken>())
            .Returns(new PluginPoolView("garage", "Garage", false, null, null, [], ApplicationId: applicationId));

        var result = await CreateController(service).Deploy(request, CancellationToken.None);

        var created = result.Result.Should().BeOfType<ObjectResult>().Subject;
        created.StatusCode.Should().Be(StatusCodes.Status201Created);
        var body = created.Value.Should().BeOfType<PluginPoolResponse>().Subject;
        body.Id.Should().Be("garage");
        body.ApplicationId.Should().Be(applicationId);
        body.Types.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public async Task Deploy_answers_the_required_count_the_service_kept()
    {
        var service = Substitute.For<IPluginPoolService>();
        service.DeployAsync(default, null!, default)
            .ReturnsForAnyArgs(new PluginPoolView("garage", "Garage", false, null, null, [], 0));

        var result = await CreateController(service)
            .Deploy(new PluginPoolDeployRequest { Id = "garage", Name = "Garage", RequiredProcesses = 0 }, CancellationToken.None);

        result.Result.Should().BeOfType<ObjectResult>().Which.Value.Should().BeOfType<PluginPoolResponse>()
            .Which.RequiredProcesses.Should().Be(0);
    }

    [Fact]
    public async Task Update_answers_204_and_passes_the_actor_the_pool_and_the_count()
    {
        var service = Substitute.For<IPluginPoolService>();

        var result = await CreateController(service).Update("garage", new PluginPoolUpdateRequest(0), CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        await service.Received(1).UpdateAsync(ActorId, "garage", 0, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Update_passes_the_replica_count_beside_the_required_count()
    {
        var service = Substitute.For<IPluginPoolService>();

        var result = await CreateController(service).Update("garage", new PluginPoolUpdateRequest(Replicas: 3), CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        await service.Received(1).UpdateAsync(ActorId, "garage", null, 3, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_list_answers_the_replicas_and_the_active_replicas_of_each_pool()
    {
        var service = Substitute.For<IPluginPoolService>();
        service.ListAsync(default, default).ReturnsForAnyArgs(new[]
        {
            new PluginPoolView("garage", "Garage", true, null, null, [], Replicas: 3, ActiveReplicas: 2),
        });

        var result = await CreateController(service).List(CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeAssignableTo<IReadOnlyList<PluginPoolResponse>>()
            .Which.Select(pool => (pool.Replicas, pool.ActiveReplicas)).Should().Equal((3, (int?)2));
    }

    [Fact]
    public async Task The_list_answers_the_required_count_of_each_pool()
    {
        var service = Substitute.For<IPluginPoolService>();
        service.ListAsync(default, default).ReturnsForAnyArgs(new[]
        {
            new PluginPoolView("default", "Default", true, null, null, [], 1),
            new PluginPoolView("garage", "Garage", true, null, null, [], 0),
        });

        var result = await CreateController(service).List(CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeAssignableTo<IReadOnlyList<PluginPoolResponse>>()
            .Which.Select(pool => pool.RequiredProcesses).Should().Equal(1, 0);
    }

    [Fact]
    public async Task Rotate_answers_204_and_passes_the_actor_and_the_pool()
    {
        var service = Substitute.For<IPluginPoolService>();

        var result = await CreateController(service).RotateToken("garage", CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        await service.Received(1).RotateTokenAsync(ActorId, "garage", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delete_answers_204_and_passes_the_actor()
    {
        var service = Substitute.For<IPluginPoolService>();

        var result = await CreateController(service).Delete("garage", CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        await service.Received(1).DeleteAsync(ActorId, "garage", Arg.Any<CancellationToken>());
    }

    public static TheoryData<string, int> Refusals => new()
    {
        { PoolRequestRefusals.PoolUnknownCode, 404 },
        { PoolRequestRefusals.PoolIdInvalidCode, 400 },
        { PoolRequestRefusals.PoolNameInvalidCode, 400 },
        { PoolRequestRefusals.RequiredProcessesInvalidCode, 400 },
        { PoolRequestRefusals.ReplicasInvalidCode, 400 },
        { PoolRequestRefusals.UpdateEmptyCode, 400 },
        { PoolRequestRefusals.ReplicasUnsupportedCode, 409 },
        { PoolRequestRefusals.PoolExistsCode, 409 },
        { PoolRequestRefusals.PoolHasTypesCode, 409 },
        { PoolRequestRefusals.PoolDefaultChangedCode, 409 },
        { PoolRequestRefusals.PoolNotDeployedCode, 409 },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task Each_refusal_of_each_request_is_answered_with_its_status_and_code(string code, int status)
    {
        var refusal = new PluginPoolRefusedException(code, "The reason.");
        var service = Substitute.For<IPluginPoolService>();
        service.ListAsync(default, default).ReturnsForAnyArgs(Task.FromException<IReadOnlyList<PluginPoolView>>(refusal));
        service.DeployAsync(default, null!, default).ReturnsForAnyArgs(Task.FromException<PluginPoolView>(refusal));
        service.RotateTokenAsync(default, default!, default).ReturnsForAnyArgs(Task.FromException(refusal));
        service.DeleteAsync(default, default!, default).ReturnsForAnyArgs(Task.FromException(refusal));
        service.UpdateAsync(default, default!, default, default, default).ReturnsForAnyArgs(Task.FromException(refusal));
        var controller = CreateController(service);

        var answers = new[]
        {
            (await controller.List(CancellationToken.None)).Result,
            (await controller.Deploy(new PluginPoolDeployRequest { Id = "garage", Name = "Garage" }, CancellationToken.None)).Result,
            await controller.RotateToken("garage", CancellationToken.None),
            await controller.Delete("garage", CancellationToken.None),
            await controller.Update("garage", new PluginPoolUpdateRequest(0), CancellationToken.None),
        };

        foreach (var answer in answers)
        {
            var objectResult = answer.Should().BeAssignableTo<ObjectResult>().Subject;
            objectResult.StatusCode.Should().Be(status);
            var problem = objectResult.Value.Should().BeOfType<ProblemDetails>().Subject;
            problem.Extensions["errorCode"].Should().Be(code);
            problem.Detail.Should().Be("The reason.");
        }
    }

    [Fact]
    public async Task A_refusal_code_the_controller_does_not_map_is_not_answered_with_a_guessed_status()
    {
        var service = Substitute.For<IPluginPoolService>();
        service.DeleteAsync(default, default!, default)
            .ReturnsForAnyArgs(Task.FromException(new PluginPoolRefusedException("pool_unmapped_code", "The reason.")));

        var act = () => CreateController(service).Delete("garage", CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("pool_unmapped_code");
    }

    public static TheoryData<string, int> AssignmentRefusals => new()
    {
        { PoolAssignmentRefusals.PoolUnknownCode, 404 },
        { PoolAssignmentRefusals.TypeNotOfferedCode, 409 },
        { PoolAssignmentRefusals.TypeNotPooledCode, 409 },
        { PoolAssignmentRefusals.PoolNotConnectedCode, 409 },
        { PoolAssignmentRefusals.PoolNotAnsweringCode, 409 },
        { PoolAssignmentRefusals.VerificationRefusedCode, 409 },
        { PoolAssignmentRefusals.AssignmentChangedCode, 409 },
        { PoolAssignmentRefusals.EgressProxyNotConfiguredCode, 409 },
        { PoolAssignmentRefusals.PythonUnfitCode, 409 },
        { FeatureManagedException.ErrorCode, 409 },
        { CapabilitySwitchedOffException.ErrorCode, 409 },
    };

    [Theory]
    [MemberData(nameof(AssignmentRefusals))]
    public async Task Each_refusal_of_an_assignment_is_answered_with_its_status_and_code(string code, int status)
    {
        var service = Substitute.For<IPluginPoolService>();
        service.AssignAsync(default, default!, default!, default, default)
            .ReturnsForAnyArgs(Task.FromException(new PoolAssignmentRefusedException(code, "The reason.")));

        var answer = await CreateController(service).Assign("garage", "acme.lamp", CancellationToken.None);

        var objectResult = answer.Should().BeAssignableTo<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(status);
        var problem = objectResult.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Extensions["errorCode"].Should().Be(code);
        problem.Detail.Should().Be("The reason.");
    }

    [Fact]
    public async Task An_assignment_answers_204()
    {
        var service = Substitute.For<IPluginPoolService>();

        var result = await CreateController(service).Assign("garage", "acme.lamp", CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        await service.Received(1).AssignAsync(
            ActorId, "acme.lamp", "garage", CapabilityCaller.Actor, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_unknown_type_answers_404()
    {
        var service = Substitute.For<IPluginPoolService>();
        service.AssignAsync(default, default!, default!, default, default)
            .ReturnsForAnyArgs(Task.FromException(new PluginTypeNotFoundException("acme.lamp")));

        var result = await CreateController(service).Assign("garage", "acme.lamp", CancellationToken.None);

        var objectResult = result.Should().BeAssignableTo<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(404);
        objectResult.Value.Should().BeOfType<ProblemDetails>();
    }

    [Fact]
    public async Task Files_this_host_cannot_read_answer_409_with_their_code_and_text_and_are_logged_as_an_error()
    {
        var failure = new PluginFilesUnreadableException("The file 'lib/net11.0/Acme.dll' cannot be read.");
        var service = Substitute.For<IPluginPoolService>();
        service.AssignAsync(default, default!, default!, default, default).ReturnsForAnyArgs(Task.FromException(failure));
        var logger = new RecordingLogger();

        var result = await CreateController(service, logger).Assign("garage", "acme.lamp", CancellationToken.None);

        var objectResult = result.Should().BeAssignableTo<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(409);
        var problem = objectResult.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Extensions["errorCode"].Should().Be("plugin_files_unreadable");
        problem.Detail.Should().Be(failure.Message);
        var entry = logger.Entries.Should().ContainSingle().Subject;
        entry.Level.Should().Be(LogLevel.Error);
        entry.Exception.Should().BeSameAs(failure);
        entry.Message.Should().Contain("acme.lamp").And.Contain("garage");
    }

    [Fact]
    public async Task An_unmapped_assignment_code_throws()
    {
        var service = Substitute.For<IPluginPoolService>();
        service.AssignAsync(default, default!, default!, default, default).ReturnsForAnyArgs(
            Task.FromException(new PoolAssignmentRefusedException("assignment_unmapped_code", "The reason.")));

        var act = () => CreateController(service).Assign("garage", "acme.lamp", CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("assignment_unmapped_code");
    }

    private sealed class RecordingLogger : ILogger<PluginPoolsController>
    {
        public List<(LogLevel Level, Exception? Exception, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, exception, formatter(state, exception)));
    }

    private static string Json(IActionResult? result) =>
        JsonSerializer.Serialize((result as ObjectResult)?.Value, JsonSerializerOptions.Web);

    private static PluginPoolsController CreateController(
        IPluginPoolService service, ILogger<PluginPoolsController>? logger = null)
    {
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim(ClaimTypes.NameIdentifier, ActorId.ToString()) }, "test")),
            RequestServices = new ServiceCollection().BuildServiceProvider(),
        };

        return new PluginPoolsController(service, logger ?? new RecordingLogger())
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }
}
