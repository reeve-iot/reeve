using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class SupervisedBootTests
{
    [Fact]
    public async Task The_activation_of_a_supervised_instance_starts_nothing_and_answers_what_the_wait_for_its_pool_answers()
    {
        var instances = Substitute.For<IPluginInstanceManager>();
        var instanceId = Guid.NewGuid();
        instances.IsSupervised(instanceId).Returns(true);
        instances.WhenSupervisedRunsAsync(instanceId, "2.0.0", Arg.Any<CancellationToken>()).Returns(new CallResult.Ok("2.0.0"));

        var answer = await ActivationStart.StartAtTargetAsync(instances, instanceId, "2.0.0", CancellationToken.None);

        answer.Result.Should().Be(new CallResult.Ok("2.0.0"));
        await instances.DidNotReceiveWithAnyArgs().StartInstanceWithResultAsync(default, default);
        await instances.DidNotReceiveWithAnyArgs().ReloadPluginInstanceWithResultAsync(default, default);
    }
}
