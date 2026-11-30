using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Application.Configuration.Snapshots;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Infrastructure.Workloads.Managed;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Managed;

public sealed class ManagedWorkloadActivationEffectsTests
{
    private static readonly ManagedWorkloadEffectsWait Wait = new(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1));

    private readonly ManagedWorkloadKit kit = new();
    private readonly FakeTimeProvider time = new();
    private readonly IWorkloadConsentEnforcer enforcer = Substitute.For<IWorkloadConsentEnforcer>();
    private readonly ManagedWorkloadActivationEffects effects;
    private readonly List<bool> servedWhenEnforced = [];

    public ManagedWorkloadActivationEffectsTests()
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => enforcer);
        effects = new ManagedWorkloadActivationEffects(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), time, Wait);
    }

    private static AppliedSnapshotVersionIdentity Activation(int version) => new(version, $"sha-{version}");

    private async Task AdvanceUntilCompletedAsync(Task task)
    {
        for (var step = 0; step < 200 && !task.IsCompleted; step++)
        {
            time.Advance(Wait.Poll);
            await Task.Yield();
        }
    }

    private void EnforcementRecordsWhatIsServed(int version) =>
        enforcer.EnforceAllAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            servedWhenEnforced.Add(kit.Source.Serves(FeatureKeys.WorkloadProviders, Activation(version)));
            return Task.CompletedTask;
        });

    [Fact]
    public async Task Consent_is_enforced_against_the_activated_version_never_the_one_served_before()
    {
        var before = ManagedWorkloadKit.Providers(gatewayUrl: "ws://before.test");
        var activated = ManagedWorkloadKit.Providers(gatewayUrl: "ws://activated.test");
        kit.Serve(FeatureKeys.WorkloadProviders, before);
        EnforcementRecordsWhatIsServed(2);

        var run = effects.RunAsync(FeatureKeys.WorkloadProviders, () => kit.Source.Serves(FeatureKeys.WorkloadProviders, Activation(2)), CancellationToken.None);
        time.Advance(Wait.Poll * 3);
        kit.Serve(FeatureKeys.WorkloadProviders, activated, version: 2);
        await AdvanceUntilCompletedAsync(run);
        await run;

        servedWhenEnforced.Should().Equal(true);
    }

    [Fact]
    public async Task Consent_is_enforced_at_once_when_this_replica_already_serves_the_activated_version()
    {
        var activated = ManagedWorkloadKit.Providers();
        kit.Serve(FeatureKeys.WorkloadProviders, activated);
        EnforcementRecordsWhatIsServed(1);

        await effects.RunAsync(FeatureKeys.WorkloadProviders, () => kit.Source.Serves(FeatureKeys.WorkloadProviders, Activation(1)), CancellationToken.None);

        servedWhenEnforced.Should().Equal(true);
    }

    [Fact]
    public async Task The_effects_fail_so_they_are_repeated_when_the_activated_version_is_not_served_within_the_bound()
    {
        var activated = ManagedWorkloadKit.Providers(gatewayUrl: "ws://activated.test");
        kit.Serve(FeatureKeys.WorkloadProviders, ManagedWorkloadKit.Providers(gatewayUrl: "ws://before.test"));
        EnforcementRecordsWhatIsServed(2);

        var run = effects.RunAsync(FeatureKeys.WorkloadProviders, () => kit.Source.Serves(FeatureKeys.WorkloadProviders, Activation(2)), CancellationToken.None);
        await AdvanceUntilCompletedAsync(run);

        await run.Invoking(task => task).Should().ThrowAsync<AppliedSnapshotEffectsException>();
        await enforcer.DidNotReceive().EnforceAllAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_snapshot_this_replica_cannot_serve_never_lets_consent_be_enforced()
    {
        var activated = ManagedWorkloadKit.Providers();
        kit.Serve(FeatureKeys.WorkloadProviders, null, problem: "a reference does not resolve");

        var run = effects.RunAsync(FeatureKeys.WorkloadProviders, () => kit.Source.Serves(FeatureKeys.WorkloadProviders, Activation(1)), CancellationToken.None);
        await AdvanceUntilCompletedAsync(run);

        await run.Invoking(task => task).Should().ThrowAsync<AppliedSnapshotEffectsException>();
        await enforcer.DidNotReceive().EnforceAllAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_selection_waits_for_its_own_activated_version_in_the_same_way()
    {
        var before = ManagedWorkloadKit.Selection(allowUnpinned: false);
        var activated = ManagedWorkloadKit.Selection(allowUnpinned: true);
        kit.Serve(FeatureKeys.WorkloadOrchestrator, before);
        enforcer.EnforceAllAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            servedWhenEnforced.Add(kit.Source.Serves(FeatureKeys.WorkloadOrchestrator, Activation(2)));
            return Task.CompletedTask;
        });

        var run = effects.RunAsync(FeatureKeys.WorkloadOrchestrator, () => kit.Source.Serves(FeatureKeys.WorkloadOrchestrator, Activation(2)), CancellationToken.None);
        time.Advance(Wait.Poll * 2);
        kit.Serve(FeatureKeys.WorkloadOrchestrator, activated, version: 2);
        await AdvanceUntilCompletedAsync(run);
        await run;

        servedWhenEnforced.Should().Equal(true);
    }

    [Fact]
    public async Task A_value_rotated_under_the_same_version_does_not_keep_the_effects_failing()
    {
        kit.Serve(FeatureKeys.WorkloadProviders, ManagedWorkloadKit.Providers(gatewayUrl: "ws://rotated.test"), version: 2);
        EnforcementRecordsWhatIsServed(2);

        await effects.RunAsync(FeatureKeys.WorkloadProviders, () => kit.Source.Serves(FeatureKeys.WorkloadProviders, Activation(2)), CancellationToken.None);

        await enforcer.Received(1).EnforceAllAsync(Arg.Any<CancellationToken>());
    }
}
