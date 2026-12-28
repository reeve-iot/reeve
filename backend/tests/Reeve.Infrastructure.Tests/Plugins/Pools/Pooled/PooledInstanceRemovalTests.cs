using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledInstanceRemovalTests
{
    private readonly Guid instanceId = Guid.NewGuid();
    private readonly IPooledInstance instance = Substitute.For<IPooledInstance>();

    public PooledInstanceRemovalTests()
    {
        instance.InstanceId.Returns(instanceId);
    }

    [Fact]
    public void Only_a_plugin_that_declared_the_contract_offers_the_handler()
    {
        Exposed(InstanceContracts.InstanceRemoval).TryGetCapability<IInstanceRemovalHandler>(instance).Should().NotBeNull();
        Exposed().TryGetCapability<IInstanceRemovalHandler>(instance).Should().BeNull();
    }

    [Fact]
    public async Task The_release_is_asked_of_the_instance_with_time_for_the_whole_bound()
    {
        using var caller = new CancellationTokenSource();
        var deadline = TimeSpan.Zero;
        Answers<PoolEmpty>(InstanceRemovalTargets.Removing, caller.Token, given => deadline = given, new PoolEmpty());

        await Handler().OnInstanceRemovingAsync(caller.Token);

        deadline.Should().BeGreaterThan(InstanceRemovalNotifier.DeliveryBound);
    }

    [Fact]
    public async Task A_release_the_pool_could_not_deliver_fails()
    {
        instance.CallAsync(default!, default(InstanceRef)!, default!, default(JsonTypeInfo<PoolEmpty>)!, default, default)
            .ReturnsForAnyArgs(Task.FromException<PoolEmpty>(new IOException("the pool is gone")));

        var act = () => Handler().OnInstanceRemovingAsync(CancellationToken.None);

        await act.Should().ThrowAsync<IOException>();
    }

    [Fact]
    public async Task The_notice_is_the_text_the_instance_answers()
    {
        using var caller = new CancellationTokenSource();
        var deadline = TimeSpan.Zero;
        Answers(InstanceRemovalTargets.Describe, caller.Token, given => deadline = given, new RemovalNotice("The bridge forgets this pairing."));

        var notice = await ((IAsyncInstanceRemovalDescriber)Handler()).DescribeAsync(caller.Token);

        notice.Should().Be("The bridge forgets this pairing.");
        deadline.Should().BeGreaterThan(InstanceRemovalNotifier.DescribeBound);
    }

    private void Answers<T>(string target, CancellationToken token, Action<TimeSpan> deadline, T answer) =>
        instance.CallAsync(target, new InstanceRef(instanceId), Arg.Any<JsonTypeInfo<InstanceRef>>(), Arg.Any<JsonTypeInfo<T>>(), Arg.Do(deadline), token)
            .Returns(answer);

    private IInstanceRemovalHandler Handler() =>
        Exposed(InstanceContracts.InstanceRemoval).TryGetCapability<IInstanceRemovalHandler>(instance)!;

    private PooledExposure Exposed(params string[] contracts) =>
        PooledExposure.Build(instance, new InstanceCapabilities(contracts, new InstanceFacts(null, null, null, null)), [.. contracts],
            () => throw new InvalidOperationException("no camera is declared"));
}
