using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Reeve.Application.ReplicaStatus;
using Reeve.Cluster;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;

namespace Reeve.Api.Tests;

public sealed class WasmEndpointNonHostTests
{
    private const string WasmType = "wasm.plugin";
    private const string PooledType = "native.plugin";

    private readonly IPluginInstanceManager instances = Substitute.For<IPluginInstanceManager>();

    [Fact]
    public async Task An_endpoint_of_a_type_another_replica_hosts_answers_503_with_the_host_and_the_error_code()
    {
        var refusals = FixedPoolHostRefusals.Never()
            .RefusingType(PooledType, "The plugin type 'native.plugin' runs in the pool 'garage', hosted by replica 'reeve-1'. This replica cannot reach it (not_pool_host).");

        var result = await HandleAsync(PooledType, refusals);

        var status = result.Should().BeAssignableTo<IStatusCodeHttpResult>().Subject;
        status.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        var problem = result.Should().BeAssignableTo<IValueHttpResult>().Subject.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Detail.Should().Contain("hosted by replica 'reeve-1'");
        problem.Extensions["errorCode"].Should().Be("not_pool_host");
    }

    [Fact]
    public async Task An_endpoint_of_a_type_that_runs_nowhere_keeps_its_404()
    {
        var result = await HandleAsync(PooledType, FixedPoolHostRefusals.Never());

        result.Should().BeOfType<NotFound>();
    }

    [Fact]
    public async Task An_endpoint_of_a_type_that_does_not_run_in_a_pool_is_not_refused_on_a_cluster_whose_default_pool_has_no_local_session()
    {
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase) { [WasmType] = Substitute.For<IPluginFactory>() },
            new DiscoveryMatcherIndex([]));
        var table = Substitute.For<IPoolHostTable>();
        var refusals = new PoolHostRefusals(
            () => registry, FixedPoolHostRule.Never().HostedElsewhere(PoolIds.Default), () => table, Substitute.For<IClusterGenerations>(), new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>()));

        var result = await HandleAsync(WasmType, refusals);

        result.Should().BeOfType<NotFound>();
        await table.DidNotReceiveWithAnyArgs().ReadAsync(default);
    }

    [Fact]
    public async Task A_running_endpoint_answers_without_asking_whether_the_pool_is_hosted_here()
    {
        var endpoint = Substitute.For<IHttpEndpointPlugin>();
        endpoint.HandleRequestAsync(Arg.Any<HttpEndpointRequest>(), Arg.Any<CancellationToken>())
            .Returns(new HttpEndpointResponse(200, new Dictionary<string, string>(), "hello"));
        instances.GetRunningEndpointPlugin(WasmType).Returns(endpoint);
        var refusals = Substitute.For<IPoolHostRefusals>();

        var result = await WasmEndpointPluginRouting.HandleAsync(
            WasmType, "path", new DefaultHttpContext(), instances, refusals, CancellationToken.None);

        result.Should().BeOfType<WasmEndpointPluginRouting.EndpointPluginResult>();
        await refusals.DidNotReceiveWithAnyArgs().ForTypeAsync(default!, default);
    }

    private async Task<IResult> HandleAsync(string pluginTypeId, IPoolHostRefusals refusals)
    {
        instances.GetRunningEndpointPlugin(pluginTypeId).Returns((IHttpEndpointPlugin?)null);
        return await WasmEndpointPluginRouting.HandleAsync(
            pluginTypeId, "path", new DefaultHttpContext(), instances, refusals, CancellationToken.None);
    }
}
