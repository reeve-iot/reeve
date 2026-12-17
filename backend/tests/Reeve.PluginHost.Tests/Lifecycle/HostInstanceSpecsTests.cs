using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.Lifecycle;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Tests.Lifecycle;

public sealed class HostInstanceSpecsTests
{
    [Fact]
    public async Task A_description_too_large_for_one_call_is_a_refusal_that_stands_and_not_a_failure_to_retry()
    {
        var specs = new HostInstanceSpecs(new Failing(new PoolCallException(PoolCallCodes.RequestTooLarge, "too large")), new BindingHomes());

        var result = await specs.PullAsync(Guid.NewGuid(), new InstanceBuild("fixture.plugin", "sha", null, 1), 1, null, CancellationToken.None);

        var refused = result.Should().BeOfType<InstanceSpecResult.Refused>().Subject;
        refused.Fault.Code.Should().Be(InstanceFaults.NotStartable);
        refused.Fault.Message.Should().Contain("fixture.plugin");
    }

    [Fact]
    public async Task Any_other_failure_of_the_pull_is_not_swallowed_as_a_refusal()
    {
        var specs = new HostInstanceSpecs(new Failing(new PoolCallException(PoolCallCodes.SessionEnded, "cut")), new BindingHomes());

        var pull = () => specs.PullAsync(Guid.NewGuid(), new InstanceBuild("fixture.plugin", "sha", null, 1), 1, null, CancellationToken.None);

        await pull.Should().ThrowAsync<PoolCallException>();
    }

    private sealed class Failing(PoolCallException failure) : IPoolCaller
    {
        public Task<TResponse> CallAsync<TRequest, TResponse>(
            string target, TRequest request, JsonTypeInfo<TRequest> requestInfo, JsonTypeInfo<TResponse> responseInfo, PoolCallOptions options, CancellationToken cancellationToken) =>
            Task.FromException<TResponse>(failure);
    }
}
