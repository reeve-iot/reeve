using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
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
    public void Controller_is_gated_on_the_integrations_manage_policy_and_allows_nobody_anonymous()
    {
        typeof(PluginPoolsController).GetCustomAttributes<AuthorizeAttribute>(inherit: false)
            .Select(a => a.Policy).Should().ContainSingle().Which.Should().Be(AuthorizationPolicies.IntegrationsManage);
        typeof(PluginPoolsController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .SelectMany(m => m.GetCustomAttributes<AllowAnonymousAttribute>(inherit: false))
            .Should().BeEmpty();
    }

    [Fact]
    public void Only_the_two_answers_that_hold_a_token_are_exempt_from_response_compression()
    {
        var exempt = typeof(PluginPoolsController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.GetCustomAttribute<NoResponseCompressionAttribute>() is not null)
            .Select(m => m.Name).Order().ToList();

        exempt.Should().Equal(nameof(PluginPoolsController.Create), nameof(PluginPoolsController.RotateToken));
    }

    [Fact]
    public async Task List_answers_200_with_the_pools()
    {
        var service = Substitute.For<IPluginPoolService>();
        var since = DateTimeOffset.UnixEpoch;
        var replica = Guid.NewGuid();
        service.ListAsync(ActorId, Arg.Any<CancellationToken>()).Returns(new[]
        {
            new PluginPoolView("default", "Default", false, true, null, null, null),
            new PluginPoolView("garage", "Garage", true, true, since, replica, "1.2.3"),
        });

        var result = await CreateController(service).List(CancellationToken.None);

        var pools = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeAssignableTo<IReadOnlyList<PluginPoolResponse>>().Subject;
        pools.Select(p => p.Id).Should().Equal("default", "garage");
        pools[1].Should().Be(new PluginPoolResponse("garage", "Garage", true, true, since, replica, "1.2.3"));
    }

    [Fact]
    public async Task Create_answers_201_with_the_pool_and_the_token_and_passes_the_actor()
    {
        var token = NewToken();
        var service = Substitute.For<IPluginPoolService>();
        service.CreateAsync(ActorId, "garage", "Garage", CapabilityCaller.Actor, Arg.Any<CancellationToken>())
            .Returns(new PluginPoolCreated(new PluginPoolView("garage", "Garage", true, false, null, null, null), token));

        var result = await CreateController(service)
            .Create(new PluginPoolCreateRequest("garage", "Garage"), CancellationToken.None);

        var created = result.Result.Should().BeOfType<ObjectResult>().Subject;
        created.StatusCode.Should().Be(StatusCodes.Status201Created);
        var body = created.Value.Should().BeOfType<PluginPoolCreatedResponse>().Subject;
        (body.Token == token).Should().BeTrue("the create answer carries the token it was given");
        body.Pool.Id.Should().Be("garage");
    }

    [Fact]
    public async Task Rotate_answers_200_with_the_token()
    {
        var token = NewToken();
        var service = Substitute.For<IPluginPoolService>();
        service.RotateTokenAsync(ActorId, "garage", CapabilityCaller.Actor, Arg.Any<CancellationToken>()).Returns(token);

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
        await service.Received(1).DeleteAsync(ActorId, "garage", CapabilityCaller.Actor, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_token_is_in_the_create_and_rotate_answers_only()
    {
        var token = NewToken();
        var service = Substitute.For<IPluginPoolService>();
        var view = new PluginPoolView("garage", "Garage", true, false, null, null, null);
        service.CreateAsync(default, default!, default!, default, default).ReturnsForAnyArgs(new PluginPoolCreated(view, token));
        service.RotateTokenAsync(default, default!, default, default).ReturnsForAnyArgs(token);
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
        service.CreateAsync(default, default!, default!, default, default).ReturnsForAnyArgs(Task.FromException<PluginPoolCreated>(refusal));
        service.RotateTokenAsync(default, default!, default, default).ReturnsForAnyArgs(Task.FromException<string>(refusal));
        service.DeleteAsync(default, default!, default, default).ReturnsForAnyArgs(Task.FromException(refusal));
        var controller = CreateController(service);

        var answers = new[]
        {
            (await controller.List(CancellationToken.None)).Result,
            (await controller.Create(new PluginPoolCreateRequest("garage", "Garage"), CancellationToken.None)).Result,
            (await controller.RotateToken("garage", CancellationToken.None)).Result,
            await controller.Delete("garage", CancellationToken.None),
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

    private static string Json(IActionResult? result) =>
        JsonSerializer.Serialize((result as ObjectResult)?.Value, JsonSerializerOptions.Web);

    private static PluginPoolsController CreateController(IPluginPoolService service)
    {
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim(ClaimTypes.NameIdentifier, ActorId.ToString()) }, "test")),
            RequestServices = new ServiceCollection().BuildServiceProvider(),
        };

        return new PluginPoolsController(service)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }
}
