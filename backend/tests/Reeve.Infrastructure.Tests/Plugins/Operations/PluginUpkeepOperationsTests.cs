using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Generations;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Operations;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Plugins.Operations;

public sealed class PluginUpkeepOperationsTests : IDisposable
{
    private const string TypeId = "acme.agent";
    private const string FromVersion = "1.0.0";
    private const string ToVersion = "2.0.0";
    private static readonly ReplicaInfo Upkeeper = new("replica-2", "test", "127.0.0.2", DateTimeOffset.UnixEpoch);
    private static readonly ReplicaInfo Installer = new("replica-1", "test", "127.0.0.1", DateTimeOffset.UnixEpoch);
    private static readonly DateTimeOffset StagedAt = DateTimeOffset.UnixEpoch.AddMinutes(1);

    private readonly DbContextOptions<ReeveDbContext> options = new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase($"plugin-upkeep-{Guid.NewGuid()}")
        .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
        .Options;

    private readonly InMemoryPluginOperations operations = new();
    private readonly FakeBackendReplicas replicas = new("replica-2");
    private readonly FakeTimeProvider time = new(StagedAt.AddMinutes(5));
    private readonly IActivePluginUpdates updates = Substitute.For<IActivePluginUpdates>();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly ServiceProvider services;

    public PluginUpkeepOperationsTests() =>
        services = new ServiceCollection()
            .AddScoped(_ => new ReeveDbContext(options))
            .AddSingleton(updates)
            .AddScoped(scope => new PluginUpkeepGrants(
                scope.GetRequiredService<ReeveDbContext>(), updates, new GrantDeploymentConsentStore(scope.GetRequiredService<ReeveDbContext>()),
                Substitute.For<IWorkloadConsentEnforcer>(), audit, Substitute.For<IClusterBus>(), time, NullLogger<PluginUpkeepGrants>.Instance)
            {
                LockGrantAsync = (id, token) => scope.GetRequiredService<ReeveDbContext>().PluginGrants.SingleOrDefaultAsync(grant => grant.Id == id, token),
            })
            .BuildServiceProvider();

    public void Dispose() => services.Dispose();

    [Fact]
    public async Task An_install_of_a_replica_that_is_gone_ends_as_interrupted_with_its_grant_back_and_the_type_is_free()
    {
        await StageGrantAsync();
        await BeginAsync(PluginOperationKind.Update);
        replicas.Active = [Upkeeper];

        await LookTwiceAsync();

        var ended = operations.All.Should().ContainSingle().Subject;
        ended.Phase.Should().Be(PluginOperationPhase.Failed);
        ended.ReasonCode.Should().Be("interrupted");
        ended.Reason.Should().Be("This operation was interrupted before it ended. Nothing is half installed. Start it again.");
        (await GrantAsync()).GrantedHosts().Should().Equal("*");
        (await GrantAsync()).UpdateRestorePointJson.Should().BeNull();
        await BeginAsync(PluginOperationKind.Update);
    }

    [Fact]
    public async Task An_install_of_a_replica_that_restarted_under_its_name_ends_as_interrupted()
    {
        await BeginAsync(PluginOperationKind.Install);
        replicas.Active = [Upkeeper, Installer with { StartedAt = DateTimeOffset.UnixEpoch.AddSeconds(30) }];

        await LookTwiceAsync();

        operations.All.Should().ContainSingle().Which.ReasonCode.Should().Be("interrupted");
    }

    [Fact]
    public async Task An_interrupted_uninstall_says_to_uninstall_again()
    {
        await BeginAsync(PluginOperationKind.Uninstall);
        replicas.Active = [Upkeeper];

        await LookTwiceAsync();

        operations.All.Should().ContainSingle().Which.Reason.Should().Be("This operation was interrupted before it ended. If the plugin is still listed, uninstall it again.");
    }

    [Fact]
    public async Task An_install_of_a_living_replica_is_left_alone_with_its_grant()
    {
        await StageGrantAsync();
        await BeginAsync(PluginOperationKind.Update);
        replicas.Active = [Upkeeper, Installer];

        await LookTwiceAsync();

        operations.All.Should().ContainSingle().Which.FinishedUtc.Should().BeNull();
        (await GrantAsync()).UpdateRestorePointJson.Should().NotBeNull();
    }

    [Fact]
    public async Task An_install_of_a_replica_that_shows_up_at_the_second_look_is_left_alone()
    {
        await BeginAsync(PluginOperationKind.Install);
        var upkeep = Upkeep();
        replicas.Active = [Upkeeper];
        await upkeep.SettleAsync(TestContext.Current.CancellationToken);
        replicas.Active = [Upkeeper, Installer];

        await upkeep.SettleAsync(TestContext.Current.CancellationToken);

        operations.All.Should().ContainSingle().Which.FinishedUtc.Should().BeNull();
    }

    [Fact]
    public async Task Nothing_is_judged_before_this_replica_sees_itself()
    {
        await BeginAsync(PluginOperationKind.Install);
        replicas.Active = [];

        await LookTwiceAsync();

        operations.All.Should().ContainSingle().Which.FinishedUtc.Should().BeNull();
    }

    [Fact]
    public async Task A_completed_container_update_ends_the_operation_as_done_and_keeps_the_new_grant()
    {
        await StageGrantAsync();
        await AwaitContainersAsync();
        RolloutIs(PluginUpdateOutcomeState.Completed);

        await Upkeep().SettleAsync(TestContext.Current.CancellationToken);

        operations.All.Should().ContainSingle().Which.Phase.Should().Be(PluginOperationPhase.Done);
        (await GrantAsync()).GrantedHosts().Should().Equal("config:Field:host");
        (await GrantAsync()).UpdateRestorePointJson.Should().BeNull();
    }

    [Fact]
    public async Task A_container_update_rolled_back_ends_the_operation_with_the_updates_detail_and_puts_the_grant_back()
    {
        await StageGrantAsync();
        await AwaitContainersAsync();
        RolloutIs(PluginUpdateOutcomeState.RolledBack, "The new container never became healthy.");

        await Upkeep().SettleAsync(TestContext.Current.CancellationToken);

        var ended = operations.All.Should().ContainSingle().Subject;
        ended.Phase.Should().Be(PluginOperationPhase.Failed);
        ended.ReasonCode.Should().Be(PluginAnomalyCodes.UpdateRolledBack);
        ended.Reason.Should().Be("The new container never became healthy.");
        (await GrantAsync()).GrantedHosts().Should().Equal("*");
        await audit.Received(1).WriteAsync(
            Arg.Is<Reeve.Application.Auditing.AuditEntry>(entry => entry.Action == StagedUpdateGrant.RestoredAuditAction), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_container_update_that_never_started_ends_the_operation_as_interrupted()
    {
        await StageGrantAsync();
        await AwaitContainersAsync();

        await Upkeep().SettleAsync(TestContext.Current.CancellationToken);

        operations.All.Should().ContainSingle().Which.ReasonCode.Should().Be("interrupted");
        (await GrantAsync()).GrantedHosts().Should().Equal("*");
    }

    [Fact]
    public async Task A_container_update_that_still_runs_keeps_the_operation_open()
    {
        await StageGrantAsync();
        await AwaitContainersAsync();
        RolloutIs(PluginUpdateOutcomeState.InProgress);

        await Upkeep().SettleAsync(TestContext.Current.CancellationToken);

        operations.All.Should().ContainSingle().Which.Phase.Should().Be(PluginOperationPhase.UpdatingContainers);
        (await GrantAsync()).UpdateRestorePointJson.Should().NotBeNull();
    }

    [Fact]
    public async Task An_operation_its_replica_ended_first_does_not_stop_the_others()
    {
        var first = Row("acme.first");
        var second = Row("acme.second");
        var racing = Substitute.For<IPluginOperations>();
        racing.OpenAsync(Arg.Any<CancellationToken>()).Returns([first, second]);
        racing.FailAsync(first.Id, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new PluginOperationEndedException()));
        replicas.Active = [Upkeeper];
        var upkeep = Upkeep(racing, new SettableConfigView<UpkeepState>(UpkeepStates.Of(operationsOpen: true)));

        await upkeep.SettleAsync(TestContext.Current.CancellationToken);
        await upkeep.SettleAsync(TestContext.Current.CancellationToken);

        await racing.Received(1).FailAsync(second.Id, "interrupted", Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_staged_grant_without_an_operation_is_put_back_after_an_hour_without_a_rollout()
    {
        await StageGrantAsync();
        await Upkeep().SettleAsync(TestContext.Current.CancellationToken);
        (await GrantAsync()).UpdateRestorePointJson.Should().NotBeNull();

        time.Advance(StagedUpdateGrant.UnobservedRolloutLimit);
        await Upkeep().SettleAsync(TestContext.Current.CancellationToken);

        (await GrantAsync()).GrantedHosts().Should().Equal("*");
    }

    [Fact]
    public async Task Nothing_is_read_while_the_state_is_not_loaded_or_holds_nothing_open()
    {
        var idle = Substitute.For<IPluginOperations>();
        var view = new SettableConfigView<UpkeepState>();
        var upkeep = Upkeep(idle, view);

        await upkeep.SettleAsync(TestContext.Current.CancellationToken);
        view.Set(UpkeepStates.Of());
        await upkeep.SettleAsync(TestContext.Current.CancellationToken);

        idle.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task An_operation_seen_orphaned_before_an_idle_look_needs_two_new_looks()
    {
        var row = Row("acme.first");
        var store = Substitute.For<IPluginOperations>();
        store.OpenAsync(Arg.Any<CancellationToken>()).Returns([row]);
        var view = new SettableConfigView<UpkeepState>(UpkeepStates.Of(operationsOpen: true));
        var upkeep = Upkeep(store, view);
        replicas.Active = [Upkeeper];

        await upkeep.SettleAsync(TestContext.Current.CancellationToken);
        view.Set(UpkeepStates.Of());
        await upkeep.SettleAsync(TestContext.Current.CancellationToken);
        view.Set(UpkeepStates.Of(operationsOpen: true));
        await upkeep.SettleAsync(TestContext.Current.CancellationToken);

        await store.DidNotReceiveWithAnyArgs().FailAsync(default, default!, default!, default);
    }

    [Theory]
    [InlineData(PluginUpdateOutcomeState.Completed, PluginOperationPhase.Done, null, "config:Field:host")]
    [InlineData(PluginUpdateOutcomeState.RolledBack, PluginOperationPhase.Failed, "update_rolled_back", "*")]
    public async Task An_operation_of_a_living_replica_ends_with_the_result_of_the_update_it_did_not_record(
        PluginUpdateOutcomeState outcome, PluginOperationPhase phase, string? code, string host)
    {
        await StageGrantAsync();
        await CheckInPoolAsync();
        replicas.Active = [Upkeeper, Installer];
        RolloutIs(outcome);

        await Upkeep().SettleAsync(TestContext.Current.CancellationToken);

        var ended = operations.All.Should().ContainSingle().Subject;
        ended.Phase.Should().Be(phase);
        ended.ReasonCode.Should().Be(code);
        (await GrantAsync()).GrantedHosts().Should().Equal(host);
        (await GrantAsync()).UpdateRestorePointJson.Should().BeNull();
    }

    [Fact]
    public async Task An_operation_of_a_living_replica_waits_while_its_unrecorded_update_runs()
    {
        await StageGrantAsync();
        await CheckInPoolAsync();
        replicas.Active = [Upkeeper, Installer];
        RolloutIs(PluginUpdateOutcomeState.InProgress);

        await LookTwiceAsync();

        operations.All.Should().ContainSingle().Which.Phase.Should().Be(PluginOperationPhase.CheckingInPool);
        (await GrantAsync()).UpdateRestorePointJson.Should().NotBeNull();
    }

    [Fact]
    public async Task An_operation_left_without_a_named_update_ends_as_interrupted_with_its_grant_back()
    {
        await StageGrantAsync();
        var operation = await BeginAsync(PluginOperationKind.Update);
        await operations.AwaitContainersAsync(operation.Id, null, TestContext.Current.CancellationToken);
        replicas.Active = [Upkeeper, Installer];

        await Upkeep().SettleAsync(TestContext.Current.CancellationToken);

        operations.All.Should().ContainSingle().Which.ReasonCode.Should().Be("interrupted");
        (await GrantAsync()).GrantedHosts().Should().Equal("*");
    }

    [Theory]
    [InlineData("Two instances stayed unhealthy.", "The new version runs, but the last step of its update failed. Two instances stayed unhealthy.")]
    [InlineData(null, "The new version runs, but the last step of its update failed.")]
    public async Task A_failed_last_step_of_an_installed_version_says_that_the_new_version_runs(string? detail, string reason)
    {
        var repositoryId = Guid.NewGuid();
        await InstalledAsync(repositoryId, ToVersion);
        await AwaitContainersAsync(repositoryId);
        RolloutIs(PluginUpdateOutcomeState.RollbackFailed, detail);

        await Upkeep().SettleAsync(TestContext.Current.CancellationToken);

        var ended = operations.All.Should().ContainSingle().Subject;
        ended.Phase.Should().Be(PluginOperationPhase.Failed);
        ended.ReasonCode.Should().Be("update_last_step_failed");
        ended.Reason.Should().Be(reason);
    }

    [Theory]
    [InlineData(FromVersion, true)]
    [InlineData(ToVersion, false)]
    public async Task A_failed_rollback_without_the_new_version_of_this_repository_is_not_a_failed_last_step(
        string installedVersion, bool sameRepository)
    {
        var repositoryId = Guid.NewGuid();
        await InstalledAsync(sameRepository ? repositoryId : Guid.NewGuid(), installedVersion);
        await AwaitContainersAsync(repositoryId);
        RolloutIs(PluginUpdateOutcomeState.RollbackFailed);

        await Upkeep().SettleAsync(TestContext.Current.CancellationToken);

        var ended = operations.All.Should().ContainSingle().Subject;
        ended.ReasonCode.Should().Be(PluginAnomalyCodes.UpdateRollbackFailed);
        ended.Reason.Should().Be("The update of the plugin's containers failed and the version before it could not be put back.");
    }

    [Fact]
    public async Task An_operation_of_a_lost_replica_ends_with_the_result_of_its_update()
    {
        await CheckInPoolAsync();
        replicas.Active = [Upkeeper];
        RolloutIs(PluginUpdateOutcomeState.Completed);

        await LookTwiceAsync();

        operations.All.Should().ContainSingle().Which.Phase.Should().Be(PluginOperationPhase.Done);
    }

    private PluginUpkeepOperations Upkeep(IPluginOperations? over = null, IConfigView<UpkeepState>? view = null) =>
        new(services.GetRequiredService<IServiceScopeFactory>(), over ?? operations, replicas,
            view ?? new ComputedConfigView<UpkeepState>(Stored), NullLogger<PluginUpkeepOperations>.Instance);

    private UpkeepState Stored()
    {
        using var db = new ReeveDbContext(options);
        return UpkeepStates.Of(
            operationsOpen: operations.All.Any(operation => operation.FinishedUtc is null),
            grantsStaged: db.PluginGrants.Any(grant => grant.UpdateRestorePointJson != null));
    }

    private async Task LookTwiceAsync()
    {
        var upkeep = Upkeep();
        await upkeep.SettleAsync(TestContext.Current.CancellationToken);
        await upkeep.SettleAsync(TestContext.Current.CancellationToken);
    }

    private Task<PluginOperation> BeginAsync(PluginOperationKind kind, Guid? repositoryId = null) =>
        operations.BeginAsync(
            new PluginOperationStart(
                kind, TypeId, repositoryId ?? Guid.NewGuid(), kind == PluginOperationKind.Install ? null : FromVersion,
                kind == PluginOperationKind.Uninstall ? null : ToVersion, Guid.Empty),
            TestContext.Current.CancellationToken);

    private async Task CheckInPoolAsync()
    {
        var operation = await BeginAsync(PluginOperationKind.Update);
        await operations.EnterPoolAsync(operation.Id, TestContext.Current.CancellationToken);
    }

    private async Task InstalledAsync(Guid repositoryId, string version)
    {
        await using var db = new ReeveDbContext(options);
        db.PluginInstallations.Add(new PluginInstallation(repositoryId, TypeId, version, Guid.Empty, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private async Task AwaitContainersAsync(Guid? repositoryId = null)
    {
        var operation = await BeginAsync(PluginOperationKind.Update, repositoryId);
        await operations.AwaitContainersAsync(operation.Id, Guid.NewGuid(), TestContext.Current.CancellationToken);
    }

    private static PluginOperation Row(string typeId) =>
        new(PluginOperationKind.Install, typeId, Guid.NewGuid(), null, ToVersion, Guid.Empty, Installer.ReplicaId, DateTimeOffset.UnixEpoch);

    private void RolloutIs(PluginUpdateOutcomeState state, string? detail = null) =>
        updates.RolloutOutcomeAsync(TypeId, ToVersion, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(new PluginUpdateOutcome(state, FromVersion, ToVersion, detail));

    private async Task StageGrantAsync()
    {
        await using var db = new ReeveDbContext(options);
        var grant = new PluginGrant(Guid.NewGuid(), TypeId, ["http.outbound"], [], ["*"], DateTimeOffset.UnixEpoch, installedVersion: FromVersion);
        grant.SetGrantsForUpdate(["http.outbound"], [], ["config:Field:host"], ToVersion, StagedAt);
        db.PluginGrants.Add(grant);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private async Task<PluginGrant> GrantAsync()
    {
        await using var db = new ReeveDbContext(options);
        return await db.PluginGrants.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
    }
}
