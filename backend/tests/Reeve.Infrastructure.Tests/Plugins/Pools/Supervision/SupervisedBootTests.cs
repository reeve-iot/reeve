using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class SupervisedBootTests
{
    [Fact]
    public async Task The_activation_of_a_supervised_instance_starts_nothing_and_waits_for_nothing()
    {
        var instances = Substitute.For<IPluginInstanceManager>();
        var instanceId = Guid.NewGuid();
        instances.IsSupervised(instanceId).Returns(true);

        var answer = await ActivationStart.StartAtTargetAsync(instances, instanceId, "fixture.plugin", "2.0.0", ActivationStart.TargetOwnedByCaller, NullLogger.Instance, CancellationToken.None);

        answer.Call.Result.Should().BeOfType<CallResult.NotApplicable>();
        answer.ReloadedOntoTarget.Should().BeFalse();
        await instances.DidNotReceiveWithAnyArgs().StartInstanceWithResultAsync(default, default);
        await instances.DidNotReceiveWithAnyArgs().ReloadPluginInstanceWithResultAsync(default, default);
    }
}
