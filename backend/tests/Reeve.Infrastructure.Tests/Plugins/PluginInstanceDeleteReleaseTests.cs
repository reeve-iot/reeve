using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.EntityFrameworkCore.Persistence;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstanceDeleteReleaseTests : IAsyncDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private readonly Guid instanceId = Guid.NewGuid();
    private readonly List<string> steps = [];
    private InstanceRemovalOutcome answered = InstanceRemovalOutcome.Released;
    private bool claimable = true;
    private readonly IInstanceRemovalNotifier removals = Substitute.For<IInstanceRemovalNotifier>();
    private readonly IPluginInstanceLifecycleWriter writer = Substitute.For<IPluginInstanceLifecycleWriter>();
    private readonly IPluginInstanceManager manager = Substitute.For<IPluginInstanceManager>();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).UseDistinctTransactions().Options);

    public PluginInstanceDeleteReleaseTests()
    {
        removals.Reaches(instanceId).Returns(true);
        removals.HasSomethingToRelease(instanceId).Returns(true);
        removals.NotifyAsync(instanceId).Returns(_ => Step("told", answered));
        writer.BeginReleasingAsync(default, default, default, default).ReturnsForAnyArgs(_ => Step("claimed", claimable));
        writer.BeginDeletingAsync(default, default, default).ReturnsForAnyArgs(_ => Step("disabled", true));
        writer.RecordDeletionCauseAsync(default, default!, default, default).ReturnsForAnyArgs(_ => Step("recorded", true));
        manager.StopInstanceAsync(default, default).ReturnsForAnyArgs(_ =>
        {
            steps.Add("stopped");
            return Task.FromException(new InvalidOperationException("the plugin does not stop"));
        });
    }

    public ValueTask DisposeAsync() => db.DisposeAsync();

    [Theory]
    [InlineData(InstanceRemovalOutcome.Released)]
    [InlineData(InstanceRemovalOutcome.Failed)]
    [InlineData(InstanceRemovalOutcome.TimedOut)]
    public async Task A_running_plugin_is_told_between_the_claim_and_the_disabling_whatever_it_answers(InstanceRemovalOutcome outcome)
    {
        await SeedAsync();
        answered = outcome;

        await Deleting().Should().ThrowAsync<PluginInstanceDeleteUnfinishedException>();

        steps.Should().Equal("claimed", "told", "disabled", "stopped", "recorded");
        AuditedOutcomes().Should().Equal($"{{\"outcome\":\"{outcome}\"}}");
    }

    [Fact]
    public async Task A_running_plugin_that_registered_nothing_is_deleted_without_a_claim_or_an_audit_entry()
    {
        await SeedAsync();
        removals.HasSomethingToRelease(instanceId).Returns(false);

        await Deleting().Should().ThrowAsync<PluginInstanceDeleteUnfinishedException>();

        steps.Should().Equal("disabled", "stopped", "recorded");
        AuditedOutcomes().Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task A_plugin_that_does_not_run_is_not_told_and_the_audit_says_so(bool enabled, bool reached)
    {
        await SeedAsync(enabled);
        removals.Reaches(instanceId).Returns(reached);
        removals.HasSomethingToRelease(instanceId).Returns(reached);

        await Deleting().Should().ThrowAsync<PluginInstanceDeleteUnfinishedException>();

        steps.Should().Equal("disabled", "stopped", "recorded");
        AuditedOutcomes().Should().Equal("{\"outcome\":\"NotRunning\"}");
    }

    [Fact]
    public async Task A_second_delete_is_refused_while_another_one_waits_for_the_plugin()
    {
        await SeedAsync(deleting: true);
        claimable = false;

        await Deleting().Should().ThrowAsync<PluginInstanceDeleteRunningException>().Where(refusal => refusal.InstanceId == instanceId);

        steps.Should().Equal("claimed");
        await writer.Received(1).BeginReleasingAsync(instanceId, Now, Now - PluginManagementService.ReleaseClaimSpan, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Repeating_a_delete_that_disabled_the_instance_does_not_tell_the_plugin_again()
    {
        await SeedAsync(enabled: false, deleting: true);

        await Deleting().Should().ThrowAsync<PluginInstanceDeleteUnfinishedException>();

        steps.Should().Equal("disabled", "stopped", "recorded");
        AuditedOutcomes().Should().BeEmpty();
    }

    [Fact]
    public async Task The_notice_of_a_running_plugin_is_what_the_plugin_describes()
    {
        await SeedAsync();
        removals.DescribeAsync(instanceId, Arg.Any<CancellationToken>()).Returns("The bridge forgets this pairing.");

        (await NoticeAsync()).Should().Be(new PluginInstanceRemovalNoticeResponse("The bridge forgets this pairing.", PluginNotRunning: false));
    }

    [Theory]
    [InlineData(false, false, true, true)]
    [InlineData(true, false, false, true)]
    [InlineData(false, true, false, false)]
    public async Task The_notice_warns_of_a_plugin_that_does_not_run_unless_an_earlier_delete_stopped_it(
        bool enabled, bool deleting, bool reached, bool warns)
    {
        await SeedAsync(enabled, deleting);
        removals.Reaches(instanceId).Returns(reached);

        (await NoticeAsync()).Should().Be(new PluginInstanceRemovalNoticeResponse(null, warns));
        await removals.DidNotReceiveWithAnyArgs().DescribeAsync(default, default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_instance_being_deleted_is_neither_enabled_nor_disabled(bool enable)
    {
        await SeedAsync(deleting: true);

        var act = () => Service().SetEnabledAsync(Guid.NewGuid(), instanceId, enable, CancellationToken.None);

        await act.Should().ThrowAsync<PluginInstanceDeletingException>();
        writer.ReceivedCalls().Should().BeEmpty();
    }

    private Func<Task> Deleting() => () => Service().DeleteInstanceAsync(Guid.NewGuid(), instanceId, CancellationToken.None);

    private Task<PluginInstanceRemovalNoticeResponse> NoticeAsync() =>
        Service().GetInstanceRemovalNoticeAsync(Guid.NewGuid(), instanceId, CancellationToken.None);

    private Task<T> Step<T>(string step, T answer)
    {
        steps.Add(step);
        return Task.FromResult(answer);
    }

    private IEnumerable<string> AuditedOutcomes() =>
        audit.ReceivedCalls().SelectMany(call => call.GetArguments()).OfType<Reeve.Application.Auditing.AuditEntry>()
            .Where(entry => entry.Action == "plugin.removal_notice")
            .Select(entry => JsonSerializer.Serialize(entry.Metadata));

    private async Task SeedAsync(bool enabled = true, bool deleting = false)
    {
        var instance = new PluginInstance(instanceId, "acme-bridge", "Bridge", enabled, Now);
        db.PluginInstances.Add(instance);
        if (deleting)
        {
            db.Entry(instance).Property(row => row.DeletingSinceUtc).CurrentValue = Now;
        }

        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    private PluginManagementService Service()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var protection = DataProtectionProvider.Create(nameof(PluginInstanceDeleteReleaseTests));
        return new PluginManagementService(
            db,
            Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([])),
            new Reeve.Infrastructure.Secrets.SecretProviderRegistry([]),
            manager,
            Substitute.For<Reeve.Infrastructure.Plugins.Operations.IPluginOperations>(),
            audit,
            IntegrationSettingsStoreTestFactory.Create(db, protection, NullLogger<IntegrationSettingsStore>.Instance),
            Substitute.For<IAuthorizationService>(),
            clock,
            Substitute.For<IOptionsMonitor<PluginsOptions>>(),
            Substitute.For<IDeploymentConsentStore>(),
            Substitute.For<IWorkloadInstanceRepository>(),
            new WorkloadsDbContext(
                new DbContextOptionsBuilder<WorkloadsDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, new WorkloadsStoreOptions()),
            activeUpdates: Substitute.For<IActivePluginUpdates>(),
            consentEnforcer: null,
            replicaIdentity: Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
            businessEvents: NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(),
            workloadParameterSecretCodec: new Reeve.Workloads.Core.WorkloadParameterSecretCodec(protection),
            artifactStore: Substitute.For<IPluginArtifactStore>(),
            pluginTypes: Substitute.For<IPluginTypeView>(),
            pluginHealthView: TestPluginHealth.Local(manager),
            providerSwitchGate: Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All,
            flows: Substitute.For<Reeve.Infrastructure.Plugins.Flows.IPluginFlows>(),
            lifecycleWriter: writer,
            instanceRemovals: removals, switches: new RecordingSourceSwitches(), oauthTokenStore: TestPluginSignIn.Tokens(), reauthAlert: TestPluginSignIn.Alert(), workloadWrites: new Reeve.Infrastructure.Tests.Workloads.Consent.UntransactedWorkloadWrites(), reconcileNudge: NSubstitute.Substitute.For<Reeve.Workloads.Abstractions.IWorkloadReconcileNudge>());
    }
}
