using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Automations.Matching;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Plugins.Pools;

namespace Reeve.Infrastructure.IntegrationTests.Automations.Fires;

internal sealed class AutomationReplica : IAsyncDisposable
{
    private readonly TestHostApplicationLifetime lifetime = new();
    private readonly LoadedAutomations automations = new();
    private readonly ServiceProvider services;
    private readonly AutomationFires fires;
    private readonly TriggerFeedSubscriber subscriber;

    private AutomationReplica(MachineFireRig machine)
    {
        services = FiresForTests.Services(machine.World.Cluster.ConnectionString);
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        fires = FiresForTests.Over(scopes, machine.RunStarts(FiresForTests.Notes(scopes)), lifetime: lifetime, automations: automations);
        subscriber = new TriggerFeedSubscriber(
            States, Events, new AutomationTriggerIndexes(automations, NullLogger<AutomationTriggerIndex>.Instance), fires,
            new TestClock(DateTimeOffset.UtcNow), Options.Create(new AutomationFreshnessOptions()),
            Options.Create(new TelemetryIngestOptions()), NullLogger<TriggerFeedSubscriber>.Instance);
    }

    public InfrastructureDeviceStateFeed States { get; } = new(NullLogger<InfrastructureDeviceStateFeed>.Instance);

    public InfrastructureDeviceEventFeed Events { get; } = new(NullLogger<InfrastructureDeviceEventFeed>.Instance);

    public IAutomationFires Fires => fires;

    public static async Task<AutomationReplica> StartAsync(MachineFireRig machine)
    {
        var replica = new AutomationReplica(machine);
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
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.SignalStoppingAsync();
        await StopAsync();
        fires.Dispose();
        await services.DisposeAsync();
    }

    private sealed class LoadedAutomations : IConfigView<AutomationState>
    {
        public AutomationState? State { get; set; }

        public AutomationState? TryGet() => State;
    }
}
