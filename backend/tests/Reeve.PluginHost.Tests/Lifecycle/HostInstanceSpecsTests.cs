using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.Lifecycle;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Facade;
using Xunit;

namespace Reeve.PluginHost.Tests.Lifecycle;

public sealed class HostInstanceSpecsTests
{
    [Fact]
    public async Task A_description_too_large_for_one_call_is_a_refusal_that_stands_and_not_a_failure_to_retry()
    {
        var specs = new HostInstanceSpecs(new Failing(new PoolCallException(PoolCallCodes.RequestTooLarge, "too large")));

        var result = await specs.PullAsync(Guid.NewGuid(), new InstanceBuild("fixture.plugin", "sha", null, 1), 1, new TypeDescription.Described(null), CancellationToken.None);

        var refused = result.Should().BeOfType<InstanceSpecResult.Refused>().Subject;
        refused.Fault.Code.Should().Be(InstanceFaults.NotStartable);
        refused.Fault.Message.Should().Contain("fixture.plugin");
    }

    [Fact]
    public async Task A_type_not_found_answer_of_the_backend_is_a_refusal_that_stands_with_its_code_and_text_and_the_request_carries_the_description_failure()
    {
        var caller = new Failing(new PoolCallException(PluginCallCodes.TypeNotFound, "type_not_found: The assembly exports no plugin type 'fixture.plugin'."));
        var specs = new HostInstanceSpecs(caller);
        var refusal = new DescribeRefusal(PluginCallCodes.TypeNotFound, "The assembly exports no plugin type 'fixture.plugin'.");

        var result = await specs.PullAsync(Guid.NewGuid(), new InstanceBuild("fixture.plugin", "sha", null, 1), 1, new TypeDescription.NotExported(refusal), CancellationToken.None);

        var refused = result.Should().BeOfType<InstanceSpecResult.Refused>().Subject;
        refused.Fault.Code.Should().Be(InstanceFaults.TypeNotFound);
        refused.Fault.Message.Should().Be("type_not_found: The assembly exports no plugin type 'fixture.plugin'.");
        caller.Sent.Should().BeOfType<InstanceSpecRequest>().Which.Refused.Should().Be(refusal);
    }

    [Fact]
    public async Task Any_other_failure_of_the_pull_is_not_swallowed_as_a_refusal()
    {
        var specs = new HostInstanceSpecs(new Failing(new PoolCallException(PoolCallCodes.SessionEnded, "cut")));

        var pull = () => specs.PullAsync(Guid.NewGuid(), new InstanceBuild("fixture.plugin", "sha", null, 1), 1, new TypeDescription.Described(null), CancellationToken.None);

        await pull.Should().ThrowAsync<PoolCallException>();
    }

    [Fact]
    public async Task A_spec_is_asked_for_by_the_instance_and_the_release_of_its_binding_sends_nothing()
    {
        var instanceId = Guid.NewGuid();
        var grant = TestIdentity.GrantOf([]);
        var create = new CreateInstanceRequest(instanceId, Guid.NewGuid(), new Dictionary<string, string>(), grant);
        var caller = new ScriptedPoolCaller();
        caller.Script(HostInstanceTargets.Spec, _ => new InstanceSpecResponse(create, "replica-a"));
        var specs = new HostInstanceSpecs(caller);

        var result = await specs.PullAsync(instanceId, new InstanceBuild("fixture.plugin", "sha", null, 1), 1, new TypeDescription.Described(null), CancellationToken.None);
        await specs.ReleaseAsync(instanceId, create.BindingId, CancellationToken.None);

        result.Should().BeOfType<InstanceSpecResult.Spec>().Which.Create.Should().BeSameAs(create);
        caller.Calls.Should().ContainSingle().Which.Options.Route.Should().Be(new PoolRoute.Instance(instanceId));
    }

    private sealed class Failing(PoolCallException failure) : IPoolCaller
    {
        public object? Sent { get; private set; }

        public Task<TResponse> CallAsync<TRequest, TResponse>(
            string target, TRequest request, JsonTypeInfo<TRequest> requestInfo, JsonTypeInfo<TResponse> responseInfo, PoolCallOptions options, CancellationToken cancellationToken)
        {
            Sent = request;
            return Task.FromException<TResponse>(failure);
        }
    }
}
