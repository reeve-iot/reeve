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
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class PluginPoolsControllerTests
{
    private static readonly Guid ActorId = Guid.Parse("22222222-2222-4222-8222-222222222222");

    private static string NewToken() => "tok_" + Convert.ToHexString(Guid.NewGuid().ToByteArray());

    [Fact]
    public async Task List_answers_200_with_the_pools()
    {
        var service = Substitute.For<IPluginPoolService>();
        var since = DateTimeOffset.UnixEpoch;
        var replica = Guid.NewGuid();
        service.ListAsync(ActorId, Arg.Any<CancellationToken>()).Returns(new[]
        {
            new PluginPoolView("default", "Default", false, true, null, null, null, []),
            new PluginPoolView("garage", "Garage", true, true, since, replica, "1.2.3", []),
        });

        var result = await CreateController(service).List(CancellationToken.None);

        var pools = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeAssignableTo<IReadOnlyList<PluginPoolResponse>>().Subject;
        pools.Select(p => p.Id).Should().Equal("default", "garage");
        pools[1].Should().BeEquivalentTo(new PluginPoolResponse("garage", "Garage", true, true, since, replica, "1.2.3", []));
    }

    [Fact]
    public async Task List_answers_the_types_of_each_pool_with_their_instances()
    {
        var service = Substitute.For<IPluginPoolService>();
        var instanceId = Guid.NewGuid();
        service.ListAsync(ActorId, Arg.Any<CancellationToken>()).Returns(new[]
        {
            new PluginPoolView("default", "Default", false, true, null, null, null, []),
            new PluginPoolView("garage", "Garage", true, true, null, null, null,
            [
                new PluginPoolTypeView("acme-pooled", "Acme", [new PluginPoolInstanceView(instanceId, "Hall", true, "default", "refused")]),
                new PluginPoolTypeView("acme-gone", null, []),
            ]),
        });

        var result = await CreateController(service).List(CancellationToken.None);

        var pools = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeAssignableTo<IReadOnlyList<PluginPoolResponse>>().Subject;
        pools[0].Types.Should().NotBeNull().And.BeEmpty();
        pools[1].Types.Should().BeEquivalentTo(new[]
        {
            new PluginPoolTypeResponse("acme-pooled", "Acme", [new PluginPoolInstanceResponse(instanceId, "Hall", true, "default", "refused")]),
            new PluginPoolTypeResponse("acme-gone", null, []),
        }, options => options.WithStrictOrdering());
    }

    [Fact]
    public async Task Create_answers_201_with_the_pool_and_the_token_and_passes_the_actor()
    {
        var token = NewToken();
        var service = Substitute.For<IPluginPoolService>();
        service.CreateAsync(ActorId, "garage", "Garage", null, CapabilityCaller.Actor, Arg.Any<CancellationToken>())
            .Returns(new PluginPoolCreated(new PluginPoolView("garage", "Garage", true, false, null, null, null, []), token));

        var result = await CreateController(service)
            .Create(new PluginPoolCreateRequest("garage", "Garage"), CancellationToken.None);

        var created = result.Result.Should().BeOfType<ObjectResult>().Subject;
        created.StatusCode.Should().Be(StatusCodes.Status201Created);
        var body = created.Value.Should().BeOfType<PluginPoolCreatedResponse>().Subject;
        (body.Token == token).Should().BeTrue("the create answer carries the token it was given");
        body.Pool.Id.Should().Be("garage");
        body.Pool.Types.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public async Task Create_passes_the_required_count_of_the_request()
    {
        var service = Substitute.For<IPluginPoolService>();
        service.CreateAsync(ActorId, "garage", "Garage", 0, CapabilityCaller.Actor, Arg.Any<CancellationToken>())
            .Returns(new PluginPoolCreated(new PluginPoolView("garage", "Garage", true, false, null, null, null, [], 0), NewToken()));

        var result = await CreateController(service)
            .Create(new PluginPoolCreateRequest("garage", "Garage", 0), CancellationToken.None);

        result.Result.Should().BeOfType<ObjectResult>().Which.Value.Should().BeOfType<PluginPoolCreatedResponse>()
            .Which.Pool.RequiredProcesses.Should().Be(0);
    }

    [Fact]
    public async Task Update_answers_204_and_passes_the_actor_the_pool_and_the_count()
    {
        var service = Substitute.For<IPluginPoolService>();

        var result = await CreateController(service).Update("garage", new PluginPoolUpdateRequest(0), CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        await service.Received(1).UpdateAsync(ActorId, "garage", 0, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_list_answers_the_required_count_of_each_pool()
    {
        var service = Substitute.For<IPluginPoolService>();
        service.ListAsync(default, default).ReturnsForAnyArgs(new[]
        {
            new PluginPoolView("default", "Default", false, true, null, null, null, [], 1),
            new PluginPoolView("garage", "Garage", true, true, null, null, null, [], 0),
        });

        var result = await CreateController(service).List(CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeAssignableTo<IReadOnlyList<PluginPoolResponse>>()
            .Which.Select(pool => pool.RequiredProcesses).Should().Equal(1, 0);
    }

    [Fact]
    public async Task Rotate_answers_200_with_the_token()
    {
        var token = NewToken();
        var service = Substitute.For<IPluginPoolService>();
        service.RotateTokenAsync(ActorId, "garage", Arg.Any<CancellationToken>()).Returns(token);

        var result = await CreateController(service).RotateToken("garage", CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<PluginPoolTokenResponse>().Subject;
        (body.Token == token).Should().BeTrue("the rotate answer carries the token it was given");
    }

    [Fact]
    public async Task Delete_answers_204_and_passes_the_actor()
    {
        var service = Substitute.For<IPluginPoolService>();

        var result = await CreateController(service).Delete("garage", CancellationToken.None);

        result.Should().BeOfType<NoContentResult>();
        await service.Received(1).DeleteAsync(ActorId, "garage", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_token_is_in_the_create_and_rotate_answers_only()
    {
        var token = NewToken();
        var service = Substitute.For<IPluginPoolService>();
        var view = new PluginPoolView("garage", "Garage", true, false, null, null, null, []);
        service.CreateAsync(default, default!, default!, default, default, default).ReturnsForAnyArgs(new PluginPoolCreated(view, token));
        service.RotateTokenAsync(default, default!, default).ReturnsForAnyArgs(token);
        service.ListAsync(default, default).ReturnsForAnyArgs(new[] { view });
        var controller = CreateController(service);

        var list = Json((await controller.List(CancellationToken.None)).Result);
        var create = Json((await controller.Create(new PluginPoolCreateRequest("garage", "Garage"), CancellationToken.None)).Result);
        var rotate = Json((await controller.RotateToken("garage", CancellationToken.None)).Result);

        list.Contains(token, StringComparison.Ordinal).Should().BeFalse("the list must not carry a token");
        create.Contains(token, StringComparison.Ordinal).Should().BeTrue("the create answer carries the token");
        rotate.Contains(token, StringComparison.Ordinal).Should().BeTrue("the rotate answer carries the token");
    }

    [Fact]
    public void A_contract_record_that_carries_a_token_does_not_print_it()
    {
        var token = NewToken();
        var pool = new PluginPoolResponse("garage", "Garage", true, false, null, null, null);

        (new PluginPoolCreatedResponse(pool, token).ToString()!.Contains(token, StringComparison.Ordinal))
            .Should().BeFalse("a created answer prints without its token");
        (new PluginPoolTokenResponse(token).ToString()!.Contains(token, StringComparison.Ordinal))
            .Should().BeFalse("a token answer prints without its token");
    }

    public static TheoryData<string, int> Refusals => new()
    {
        { PoolRequestRefusals.PoolUnknownCode, 404 },
        { PoolRequestRefusals.PoolIdInvalidCode, 400 },
        { PoolRequestRefusals.PoolNameInvalidCode, 400 },
        { PoolRequestRefusals.PoolReservedCode, 400 },
        { PoolRequestRefusals.RequiredProcessesInvalidCode, 400 },
        { PoolRequestRefusals.PoolExistsCode, 409 },
        { PoolRequestRefusals.PoolHasTypesCode, 409 },
        { PoolRequestRefusals.PoolsClusteredCode, 409 },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task Each_refusal_of_each_request_is_answered_with_its_status_and_code(string code, int status)
    {
        var refusal = new PluginPoolRefusedException(code, "The reason.");
        var service = Substitute.For<IPluginPoolService>();
        service.ListAsync(default, default).ReturnsForAnyArgs(Task.FromException<IReadOnlyList<PluginPoolView>>(refusal));
        service.CreateAsync(default, default!, default!, default, default, default).ReturnsForAnyArgs(Task.FromException<PluginPoolCreated>(refusal));
        service.RotateTokenAsync(default, default!, default).ReturnsForAnyArgs(Task.FromException<string>(refusal));
        service.DeleteAsync(default, default!, default).ReturnsForAnyArgs(Task.FromException(refusal));
        service.UpdateAsync(default, default!, default, default).ReturnsForAnyArgs(Task.FromException(refusal));
        var controller = CreateController(service);

        var answers = new[]
        {
            (await controller.List(CancellationToken.None)).Result,
            (await controller.Create(new PluginPoolCreateRequest("garage", "Garage"), CancellationToken.None)).Result,
            (await controller.RotateToken("garage", CancellationToken.None)).Result,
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
        { PoolAssignmentRefusals.PoolInGraceCode, 409 },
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
    public async Task Pool_refusals_of_the_assignment_request_use_the_pool_request_table()
    {
        var service = Substitute.For<IPluginPoolService>();
        service.AssignAsync(default, default!, default!, default, default).ReturnsForAnyArgs(
            Task.FromException(new PluginPoolRefusedException(PoolRequestRefusals.PoolsClusteredCode, "The reason.")));

        var answer = await CreateController(service).Assign("garage", "acme.lamp", CancellationToken.None);

        var objectResult = answer.Should().BeAssignableTo<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(409);
        objectResult.Value.Should().BeOfType<ProblemDetails>().Subject
            .Extensions["errorCode"].Should().Be(PoolRequestRefusals.PoolsClusteredCode);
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
