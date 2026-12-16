using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Application.Bootstrap;
using Reeve.PluginAbstractions.Automations;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration;
using Reeve.Tests.Shared;
using Reeve.Application.Workflows;
using Xunit;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class TriggerHostedServiceTypeRestartTests
{
    [Fact]
    public void RequestTypeRestart_then_DrainTypeRestarts_yields_the_requested_type_once()
    {
        var reloader = TestTriggerSync.Reloader();

        reloader.RequestTypeRestartHere("acme.trigger");
        reloader.RequestTypeRestartHere("acme.trigger");
        reloader.RequestTypeRestartHere("other.trigger");

        var drained = reloader.DrainTypeRestarts(_ => true);

        drained.Should().BeEquivalentTo(new[] { "acme.trigger", "other.trigger" },
            "every requested type must surface exactly once; duplicates collapse");
        reloader.DrainTypeRestarts(_ => true).Should().BeEmpty(
            "draining must consume the pending set so a second drain sees nothing");
    }

    [Fact]
    public void RequestTypeRestart_also_signals_a_sync()
    {
        var reloader = TestTriggerSync.Reloader();
        using var requests = reloader.SubscribeSyncRequests();

        reloader.RequestTypeRestartHere("acme.trigger");

        requests.TryTake().Should().BeTrue(
            "a type-restart request must also wake the sync loop, like a sync request");
    }

    [Fact]
    public async Task RunCycleAsync_drains_pending_type_restarts_during_sync()
    {
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var provider = Substitute.For<IServiceProvider>();
        scope.ServiceProvider.Returns(provider);
        scopeFactory.CreateScope().Returns(scope);

        var triggerRegistry = new TriggerPluginRegistry([], []);
        var workflowEngine = Substitute.For<IWorkflowEngine>();
        var reloader = TestTriggerSync.Reloader();

        reloader.RequestTypeRestartHere("acme.trigger");
        reloader.RequestTypeRestartHere("other.trigger");
        reloader.PendingTypeRestartCount.Should().Be(2, "precondition: two restart requests pending");

        var runner = new TriggerSyncRunner(
            scopeFactory, triggerRegistry, workflowEngine, reloader,
            new SafeModeState(false, null), NullLogger<TriggerSyncRunner>.Instance,
            TestTriggerRunDispatcher.Unstarted(), TestWakeSource.Over(), TestTriggerSync.Gate(scopeFactory),
            TestTriggerSync.PermissiveFireDedup(),
            Options.Create(new WorkflowOptions()), TimeProvider.System, new ReplicaEligibility(), Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance, TestTriggerSync.FixedSource(), TestTriggerSync.Serving(), TestTriggerSync.Lanes(), TestTriggerSync.HereStarts());

        await runner.RunCycleAsync(CancellationToken.None);

        reloader.PendingTypeRestartCount.Should().Be(0,
            "RunCycleAsync must drain the type-restart set each cycle");
    }

}
