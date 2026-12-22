using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Automations.Matching;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Plugins.Pools;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.IntegrationTests.Automations.Fires;

internal sealed class AutomationReplica : IAsyncDisposable
{
    private readonly TestHostApplicationLifetime lifetime = new();
    private readonly LoadedAutomations automations = new();
    private readonly ServiceProvider services;
    private readonly WorkflowEngine engine;
    private readonly EngineAutomationRunStarts runs;
    private readonly AutomationFires fires;
    private readonly TriggerFeedSubscriber subscriber;

    private AutomationReplica(string connectionString)
    {
        services = FiresForTests.Services(connectionString);
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        engine = TestWorkflowEngine.Create(
            scopes, new WorkflowBlockRegistry([], [], true), NullLoggerFactory.Instance, TestDomainMetrics.Create(),
            Substitute.For<IWorkflowExecutionNotifier>(), Options.Create(new WorkflowOptions()),
            isMultiReplica: true, fireDedup: new EveryFireIsNew());
        runs = FiresForTests.RunStartsOn(engine, scopes, lifetime);
        fires = FiresForTests.Over(scopes, runs, lifetime: lifetime);
        subscriber = new TriggerFeedSubscriber(
            States, Events, new AutomationTriggerIndexes(automations, NullLogger<AutomationTriggerIndex>.Instance), fires,
            new TestClock(DateTimeOffset.UtcNow), Options.Create(new AutomationFreshnessOptions()),
            Options.Create(new TelemetryIngestOptions()), NullLogger<TriggerFeedSubscriber>.Instance);
    }

    public InfrastructureDeviceStateFeed States { get; } = new(NullLogger<InfrastructureDeviceStateFeed>.Instance);

    public InfrastructureDeviceEventFeed Events { get; } = new(NullLogger<InfrastructureDeviceEventFeed>.Instance);

    public IAutomationFires Fires => fires;

    public static async Task<AutomationReplica> StartAsync(ReeveDbContext seeded)
    {
        var replica = new AutomationReplica(seeded.Database.GetConnectionString()!);
        await replica.LoadAutomationsAsync();
        await replica.fires.StartAsync(CancellationToken.None);
        await replica.subscriber.StartAsync(CancellationToken.None);
        return replica;
    }

    public async Task LoadAutomationsAsync()
    {
        await using var scope = services.CreateAsyncScope();
        var (rows, triggers) = await AutomationStateLoader.LoadAsync(
            scope.ServiceProvider.GetRequiredService<ReeveDbContext>(), CancellationToken.None);
        automations.State = AutomationState.Build(rows, triggers);
    }

    public async Task StopAsync()
    {
        await subscriber.StopAsync(CancellationToken.None);
        await fires.StopAsync(CancellationToken.None);
        await runs.StopAsync(CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.SignalStoppingAsync();
        await StopAsync();
        fires.Dispose();
        engine.Dispose();
        await services.DisposeAsync();
    }

    private sealed class LoadedAutomations : IConfigView<AutomationState>
    {
        public AutomationState? State { get; set; }

        public AutomationState? TryGet() => State;
    }
}
