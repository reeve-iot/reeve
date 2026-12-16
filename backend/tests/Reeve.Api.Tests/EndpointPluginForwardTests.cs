using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;

namespace Reeve.Api.Tests;

public sealed class EndpointPluginForwardTests
{
    private const string PooledType = "native.plugin";

    private readonly IPluginInstanceManager instances = Substitute.For<IPluginInstanceManager>();
    private readonly IHttpEndpointPlugin endpoint = Substitute.For<IHttpEndpointPlugin>();

    public EndpointPluginForwardTests() => instances.GetRunningEndpointPlugin(PooledType).Returns(endpoint);

    public static TheoryData<string> NothingRanExceptTooLarge => new()
    {
        "gone", "not-host", "host_fenced", "not-admitted", "build_mismatch", "forward_not_taken",
    };

    private Task<IResult> HandleAsync(IPoolHostRefusals? refusals = null) =>
        EndpointPluginRouting.HandleAsync(
            PooledType, "path", new DefaultHttpContext(), instances, refusals ?? FixedPoolHostRefusals.Never(), CancellationToken.None);

    [Theory]
    [MemberData(nameof(NothingRanExceptTooLarge))]
    public async Task A_forward_that_ran_nothing_answers_503_with_its_code_like_a_pool_the_backend_cannot_reach(string code)
    {
        endpoint.HandleRequestAsync(Arg.Any<HttpEndpointRequest>(), Arg.Any<CancellationToken>()).ThrowsAsync(new PooledPluginCallException(code, "nothing ran"));

        var result = await HandleAsync();

        result.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        var problem = result.Should().BeAssignableTo<IValueHttpResult>().Subject.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Detail.Should().Be("nothing ran");
        problem.Extensions["errorCode"].Should().Be(code);
    }

    [Fact]
    public async Task A_forward_that_is_too_large_answers_413_with_its_code()
    {
        endpoint.HandleRequestAsync(Arg.Any<HttpEndpointRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new PooledPluginCallException("forward_too_large", "does not fit"));

        var result = await HandleAsync();

        result.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
        var problem = result.Should().BeAssignableTo<IValueHttpResult>().Subject.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Extensions["errorCode"].Should().Be("forward_too_large");
    }

    [Fact]
    public async Task A_forward_that_failed_keeps_the_500_a_local_pool_call_failure_gives()
    {
        endpoint.HandleRequestAsync(Arg.Any<HttpEndpointRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new PooledPluginCallException("forward_failed", "the relay failed"));

        (await HandleAsync()).Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
    }

    [Fact]
    public async Task A_forward_that_is_not_confirmed_keeps_the_500_a_local_pool_call_timeout_gives()
    {
        endpoint.HandleRequestAsync(Arg.Any<HttpEndpointRequest>(), Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException("forward unconfirmed"));

        (await HandleAsync()).Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
    }

    [Fact]
    public async Task A_type_with_an_instance_the_cache_knows_but_without_the_endpoint_grant_answers_404_and_is_not_refused_as_a_pool_this_backend_cannot_reach()
    {
        instances.GetRunningEndpointPlugin(PooledType).Returns((IHttpEndpointPlugin?)null);
        instances.HasRemoteInstanceOf(PooledType).Returns(true);
        var refusals = Substitute.For<IPoolHostRefusals>();

        var result = await HandleAsync(refusals);

        result.Should().BeOfType<NotFound>();
        await refusals.DidNotReceiveWithAnyArgs().ForTypeAsync(default!, default);
    }

    [Fact]
    public async Task A_type_no_cache_entry_knows_is_still_refused_when_this_backend_cannot_reach_its_pool()
    {
        instances.GetRunningEndpointPlugin(PooledType).Returns((IHttpEndpointPlugin?)null);
        instances.HasRemoteInstanceOf(PooledType).Returns(false);
        var refusals = FixedPoolHostRefusals.Never().RefusingType(PooledType, "The plugin type 'native.plugin' runs in the pool 'garage', hosted by replica 'reeve-1'. This replica cannot reach it (not_pool_host).");

        var result = await HandleAsync(refusals);

        result.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
    }
}
