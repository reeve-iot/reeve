using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Live;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.Infrastructure.Tests.Configuration.Live;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Plugins.Live;

public sealed class PluginConfigGroupTests : IAsyncLifetime
{
    private static readonly Guid Repository = Guid.NewGuid();

    private readonly FakePluginConfigView view = new();
    private readonly ObservedTime time = new();
    private readonly Convergences convergences = new();
    private readonly IPoolClientIntake clients = Substitute.For<IPoolClientIntake>();
    private readonly ServiceProvider services;

    public PluginConfigGroupTests() => services = new ServiceCollection()
        .AddLogging()
        .AddPluginConfigGroup()
        .AddSingleton<IConfigView<PluginConfig>>(view)
        .AddSingleton<TimeProvider>(time)
        .AddSingleton<IPluginTypeCatchUp>(convergences)
        .AddSingleton<IPluginInstanceConvergence>(convergences)
        .AddSingleton<IPluginGrantConvergence>(convergences)
        .AddSingleton<IPluginPoolAssignmentConvergence>(convergences)
        .AddSingleton(clients)
        .AddSingleton<MatterBridgeStateSignal>()
        .BuildServiceProvider();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var reaction in services.GetServices<IHostedService>())
        {
            await reaction.StopAsync(new CancellationToken(canceled: true));
        }

        await services.DisposeAsync();
    }

    [Fact]
    public async Task Everything_runs_once_at_start_with_the_types_before_the_instances()
    {
        var config = view.Publish();

        await StartAsync();

        (await convergences.Types.NextAsync()).Should().BeSameAs(config);
        convergences.Instances.Reader.TryPeek(out _).Should().BeFalse("the types are not settled yet");
        convergences.TypesSettled.SetResult(true);
        (await convergences.Instances.NextAsync()).Should().BeSameAs(config);
        (await convergences.Grants.NextAsync()).Should().BeSameAs(config);
        await convergences.Assignments.NextAsync();
        clients.Received(1).Offer();
    }

    [Fact]
    public async Task A_changed_grant_leads_to_one_grant_convergence_with_the_new_state_and_another_change_to_none()
    {
        convergences.TypesSettled.SetResult(true);
        view.Publish();
        await StartAsync();
        await convergences.Grants.NextAsync();

        var granted = view.Publish(grants: PluginGrantState.Build([Grant(PluginPermissions.DevicesRead)], null));
        (await convergences.Grants.NextAsync()).Should().BeSameAs(granted);
        var other = view.Publish(instances: PluginInstanceState.Build([(Guid.NewGuid(), "acme", true, 1)], null));
        while (await convergences.Instances.NextAsync() != other)
        {
        }

        convergences.Grants.Reader.TryPeek(out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_grant_convergence_asks_for_the_pooled_instances_before_it_runs_and_again_when_it_fails()
    {
        var pooled = Substitute.For<IPooledInstances>();
        var grants = Substitute.For<IPluginGrantConvergence>();
        grants.RunAsync(Arg.Any<PluginConfig>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            pooled.Received(1).Ensure();
            return Task.FromException<bool>(new InvalidOperationException("The convergence failed."));
        });
        await using var reacting = new ServiceCollection()
            .AddSingleton(pooled)
            .AddSingleton(grants)
            .AddSingleton<MatterBridgeStateSignal>()
            .BuildServiceProvider();

        var act = () => PluginConfigGroup.Grants(reacting)(view.Publish(), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("The convergence failed.");
        pooled.Received(2).Ensure();
    }

    [Fact]
    public async Task A_convergence_that_is_not_finished_is_repeated_and_the_instances_do_not_wait_for_it()
    {
        convergences.TypesSettled.SetResult(false);
        var config = view.Publish();
        await StartAsync();
        await convergences.Types.NextAsync();
        await convergences.Instances.NextAsync();
        await time.TimerStartedAsync(TimeSpan.FromSeconds(1));

        time.Advance(TimeSpan.FromSeconds(1));

        (await convergences.Types.NextAsync()).Should().BeSameAs(config);
    }

    [Fact]
    public void A_load_with_the_same_content_keeps_the_configuration_and_its_number()
    {
        var instance = new PluginInstanceRead(Guid.NewGuid(), "acme", true, 1);
        var first = PluginConfigGroup.Build(Rows(10, [instance], [Grant(PluginPermissions.DevicesRead)]), null);

        PluginConfigGroup.Build(Rows(20, [instance], [Grant(PluginPermissions.DevicesRead)]), first).Should().BeSameAs(first);
    }

    [Fact]
    public void A_changed_instance_takes_the_new_number_and_keeps_every_other_part()
    {
        var kept = new PluginInstanceRead(Guid.NewGuid(), "acme", true, 1);
        var edited = new PluginInstanceRead(Guid.NewGuid(), "acme", true, 1);
        var first = PluginConfigGroup.Build(Rows(10, [kept, edited], [Grant(PluginPermissions.DevicesRead)]), null);

        var second = PluginConfigGroup.Build(
            Rows(20, [kept, edited with { ConfigRevision = 2 }], [Grant(PluginPermissions.DevicesRead)]), first);

        second.Number.Should().Be(20);
        second.Instances.KeyState(edited.Id).ConfigRevision.Should().Be(2);
        second.Instances.KeyState(kept.Id).Should().BeSameAs(first.Instances.KeyState(kept.Id));
        second.Grants.Should().BeSameAs(first.Grants);
        second.Types.Should().BeSameAs(first.Types);
    }

    private async Task StartAsync()
    {
        foreach (var reaction in services.GetServices<IHostedService>())
        {
            await reaction.StartAsync(CancellationToken.None);
        }
    }

    private static PluginRows Rows(long number, IReadOnlyList<PluginInstanceRead> instances, IReadOnlyList<PluginGrant> grants) =>
        new(number, instances, [], [], [], grants, []);

    private static PluginGrant Grant(params string[] codes) => new(Repository, "acme", codes, [], [], DateTimeOffset.UnixEpoch);

    private sealed class Convergences
        : IPluginTypeCatchUp, IPluginInstanceConvergence, IPluginGrantConvergence, IPluginPoolAssignmentConvergence
    {
        public Channel<PluginConfig> Types { get; } = Channel.CreateUnbounded<PluginConfig>();

        public Channel<PluginConfig> Instances { get; } = Channel.CreateUnbounded<PluginConfig>();

        public Channel<PluginConfig> Grants { get; } = Channel.CreateUnbounded<PluginConfig>();

        public Channel<bool> Assignments { get; } = Channel.CreateUnbounded<bool>();

        public TaskCompletionSource<bool> TypesSettled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<bool> IPluginTypeCatchUp.RunAsync(PluginConfig config, CancellationToken superseded)
        {
            Types.Writer.TryWrite(config);
            return TypesSettled.Task.WaitAsync(superseded);
        }

        Task<bool> IPluginInstanceConvergence.RunAsync(PluginConfig config, CancellationToken superseded) => Settled(Instances, config);

        Task<bool> IPluginGrantConvergence.RunAsync(PluginConfig config, CancellationToken superseded) => Settled(Grants, config);

        Task<bool> IPluginPoolAssignmentConvergence.RunAsync(CancellationToken superseded) => Settled(Assignments, true);

        private static Task<bool> Settled<T>(Channel<T> runs, T run)
        {
            runs.Writer.TryWrite(run);
            return Task.FromResult(true);
        }
    }
}
