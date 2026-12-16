using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Api.Flows;
using Reeve.Application.Abstractions;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Api.Tests.Flows;

public sealed class FlowEndRelayHandlerTests
{
    [Fact]
    public async Task A_flow_end_sent_to_this_replica_runs_the_hook_here_without_a_user_request()
    {
        var (hosted, handler, notifier, _) = await StartAsync();
        using var handlerHost = hosted;
        var target = new ConfigFlowEndTarget("flow-1", Guid.NewGuid(), "type", true, Guid.NewGuid(), "commission");

        var answer = await handler(ConfigFlowEndRelay.Write(target, ConfigFlowEndReason.Aborted), CancellationToken.None);

        answer.Should().Be(ConfigFlowEndRelay.Done);
        await notifier.Received(1).RunHereAsync(target, ConfigFlowEndReason.Aborted, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_flow_end_sent_to_a_fenced_replica_is_answered_busy_and_runs_no_hook()
    {
        var (hosted, handler, notifier, eligibility) = await StartAsync();
        using var handlerHost = hosted;
        eligibility.Fence();
        var target = new ConfigFlowEndTarget("flow-1", Guid.NewGuid(), "type", true, Guid.NewGuid(), "commission");

        var answer = await handler(ConfigFlowEndRelay.Write(target, ConfigFlowEndReason.Aborted), CancellationToken.None);

        answer.Should().Be(ConfigFlowEndRelay.Busy);
        await notifier.DidNotReceiveWithAnyArgs().RunHereAsync(default!, default, default);
    }

    private static async Task<(FlowSubmitRelayHandlers Hosted, Func<string, CancellationToken, Task<string>> Handler, IConfigFlowEndNotifier Notifier, Reeve.Infrastructure.Cluster.ReplicaEligibility Eligibility)> StartAsync()
    {
        Func<string, CancellationToken, Task<string>>? handler = null;
        var relay = Substitute.For<IReplicaRequestRelay>();
        relay.Handle(ConfigFlowEndRelay.Kind, Arg.Do<Func<string, CancellationToken, Task<string>>>(value => handler = value))
            .Returns(Substitute.For<IDisposable>());
        var notifier = Substitute.For<IConfigFlowEndNotifier>();
        var services = new ServiceCollection().BuildServiceProvider();
        var eligibility = new Reeve.Infrastructure.Cluster.ReplicaEligibility();
        var router = new FlowSubmitRouter(relay, Substitute.For<IOwnerRouter>(), eligibility, Options.Create(new Microsoft.AspNetCore.Mvc.JsonOptions()),
            Substitute.For<Microsoft.Extensions.Logging.ILogger<FlowSubmitRouter>>());
        var hosted = new FlowSubmitRelayHandlers(
            relay, services.GetRequiredService<IServiceScopeFactory>(), new HttpContextAccessor(), router, notifier);
        await hosted.StartAsync(CancellationToken.None);
        return (hosted, handler!, notifier, eligibility);
    }
}
