using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Application.Plugins;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Contracts.Applications;
using Reeve.Infrastructure.Applications;
using Reeve.Application.ReplicaStatus;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using Reeve.Workloads.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PluginPoolServiceTests : IDisposable
{
    private const string TypeId = "acme-pooled";
    private const string NativeTypeId = "acme-native";
    private const string EgressTypeId = "acme-egress";
    private const string PlainTypeId = "acme-plain";
    private const string KeptSentence = "This verdict is kept until the type is installed again or the backend restarts; a restart of the pool does not clear it.";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    private readonly ReeveDbContext db;
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly ISystemClock clock = Substitute.For<ISystemClock>();
    private readonly IConfigView<PluginTypeState> stateView = Substitute.For<IConfigView<PluginTypeState>>();
    private readonly IPooledTypeVerification verification = Substitute.For<IPooledTypeVerification>();
    private readonly FakeTimeProvider time = new(Now);
    private readonly PoolReplicaDirectory directory;
    private readonly IOwnershipCoordinationMode coordination = Substitute.For<IOwnershipCoordinationMode>();
    private readonly PluginPoolsOptions poolsOptions = new();
    private readonly RecordingSessions sessions;
    private readonly List<IDisposable> publications = [];
    private readonly ServiceProvider auditServices = new ServiceCollection().AddSingleton(Substitute.For<IAuditWriter>()).BuildServiceProvider();
    private readonly string assemblyPath = Path.GetTempFileName();
    private readonly Guid actor = Guid.NewGuid();
    private readonly PluginRegistry registry;
    private readonly FakePlacements placements = new();
    private readonly IWorkloadApplicationService applications = Substitute.For<IWorkloadApplicationService>();
    private readonly PoolTokenProtector tokens = new(new EphemeralDataProtectionProvider());
    private readonly IWorkloadInstanceRepository workloads = Substitute.For<IWorkloadInstanceRepository>();
    private readonly IWorkloadOperationsService workloadOperations = Substitute.For<IWorkloadOperationsService>();
    private readonly IActiveWorkloadIntentProvider activeIntents = Substitute.For<IActiveWorkloadIntentProvider>();
    private static readonly Guid EdgeApplication = Guid.Parse("6f0c3f0e-1c55-4a0e-9a8f-0b6f6d1d1e01");
    private readonly IPoolHostTable hostTable = Substitute.For<IPoolHostTable>();
    private readonly FixedPoolHostRule hostRule = FixedPoolHostRule.Never();
    private readonly IClusterGenerations generations = Substitute.For<IClusterGenerations>();
    private readonly IReplicaIdentity identity = new ReplicaIdentity("reeve-0");
    private readonly IPoolTypeForward typeForward = Substitute.For<IPoolTypeForward>();
    private readonly Reeve.Infrastructure.Cluster.ReplicaProcessIdentity processIdentity = new(Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>());
    private readonly FixedPartsPlacement partsPlacement = new();
    private readonly string databaseName = $"pool-assign-{Guid.NewGuid():N}";
    private readonly Microsoft.EntityFrameworkCore.Storage.InMemoryDatabaseRoot databaseRoot = new();

    public PluginPoolServiceTests()
    {
        db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(databaseName, databaseRoot)
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
        directory = new PoolReplicaDirectory(NullLogger<PoolReplicaDirectory>.Instance, time);
        sessions = new RecordingSessions(db, poolsOptions);
        workloadOperations.RestartAsync(default, default)
            .ReturnsForAnyArgs(WorkloadOperationResult.Success(Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstanceState.Deploying));
        applications.RemovePluginPoolAsync(default, default, null!, default).ReturnsForAnyArgs(async call =>
        {
            await call.ArgAt<Func<CancellationToken, Task>>(2)(CancellationToken.None);
            return true;
        });
        clock.UtcNow.Returns(Now);
        stateView.TryGet().Returns((PluginTypeState?)null);
        verification.EnsureAsync(default!, default!, default).ReturnsForAnyArgs(Task.CompletedTask);
        var pooled = PooledFactories
            .FactoriesOver(directory, new PoolCalls(() => directory), new PooledBindings(), TimeProvider.System, verification: verification)
            .Create(TypeId, "1.0.0", assemblyPath, PooledFactories.MinimalDeclaration);
        registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase)
            {
                [TypeId] = pooled,
                [NativeTypeId] = Substitute.For<IPluginFactory>(),
            },
            new DiscoveryMatcherIndex([]));
        db.PluginPools.Add(PluginPool.ForApplication("edge", "Edge", "hash", "protected-edge", EdgeApplication, Now));
        db.SaveChanges();
    }

    public void Dispose()
    {
        foreach (var publication in publications)
        {
            publication.Dispose();
        }

        auditServices.Dispose();
        db.Dispose();
        File.Delete(assemblyPath);
    }

    [Fact]
    public async Task A_switched_off_capability_is_refused_before_the_permission_is_asked_and_writes_nothing()
    {
        PublishPool("edge");
        var off = DeploymentCapabilities.Off(CapabilitySwitches.PluginInstall);

        var act = () => AssignAsync("edge", Sut(off));

        (await act.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be("plugin-install");
        await authz.DidNotReceiveWithAnyArgs().EnsurePermissionAsync(default, default!, default);
        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task A_refused_permission_stops_the_request_before_the_type_is_looked_at()
    {
        authz.EnsurePermissionAsync(actor, PermissionCodes.IntegrationsManage, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new UnauthorizedAccessException("no")));

        var act = () => AssignAsync("edge");

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
        await verification.DidNotReceiveWithAnyArgs().EnsureAsync(default!, default!, default);
        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task A_type_that_is_not_installed_is_not_found()
    {
        PublishPool("edge");
        stateView.TryGet().Returns(new PluginTypeState(new Dictionary<string, PluginTypeEntry>
        {
            [TypeId] = new(TypeId, null, null, null, Now),
        }.ToFrozenDictionary()));

        var act = () => AssignAsync("edge");

        await act.Should().ThrowAsync<PluginTypeNotFoundException>();
        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task A_type_that_is_installed_and_not_registered_is_refused_as_not_offered_and_writes_no_row()
    {
        PublishPool("edge");
        stateView.TryGet().Returns(new PluginTypeState(new Dictionary<string, PluginTypeEntry>
        {
            ["acme-absent"] = new("acme-absent", null, "2.0.0", null, null),
        }.ToFrozenDictionary()));

        var act = () => AssignAsync("edge", pluginTypeId: "acme-absent");

        var refused = (await act.Should().ThrowAsync<PoolAssignmentRefusedException>()).Which;
        refused.Code.Should().Be(PoolAssignmentRefusals.TypeNotOfferedCode);
        refused.Message.Should().Be(
            "The plugin type 'acme-absent' is installed at version 2.0.0, but this host does not offer that release. "
            + "The type's registration record and its instances say why.");
        await verification.DidNotReceiveWithAnyArgs().EnsureAsync(default!, default!, default);
        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task A_type_registered_at_another_version_than_the_installed_one_is_refused_as_not_offered()
    {
        PublishPool("edge");
        var versioned = RegistryAtVersionOne();
        InstalledAt("2.0.0");

        var act = () => AssignAsync("edge", Sut(registryOverride: versioned));

        var refused = (await act.Should().ThrowAsync<PoolAssignmentRefusedException>()).Which;
        refused.Code.Should().Be(PoolAssignmentRefusals.TypeNotOfferedCode);
        refused.Message.Should().Contain(TypeId).And.Contain("2.0.0");
        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task A_type_installed_at_the_registered_version_is_assigned()
    {
        var edge = PublishPool("edge");
        var versioned = RegistryAtVersionOne();
        InstalledAt("1.0.0");

        await AssignAsync("edge", Sut(registryOverride: versioned));

        await verification.Received(1).EnsureAsync(edge, Arg.Any<PooledTypeSource>(), Arg.Any<CancellationToken>());
        (await db.PluginPoolAssignments.AsNoTracking().SingleAsync()).PoolId.Should().Be("edge");
    }

    [Fact]
    public async Task A_type_registered_without_a_version_is_assigned_at_any_installed_version()
    {
        var edge = PublishPool("edge");
        InstalledAt("2.0.0");

        await AssignAsync("edge");

        await verification.Received(1).EnsureAsync(edge, Arg.Any<PooledTypeSource>(), Arg.Any<CancellationToken>());
        (await db.PluginPoolAssignments.AsNoTracking().SingleAsync()).PoolId.Should().Be("edge");
    }

    [Fact]
    public async Task A_type_the_registry_does_not_hold_is_not_found()
    {
        PublishPool("edge");

        var act = () => AssignAsync("edge", pluginTypeId: "acme-absent");

        await act.Should().ThrowAsync<PluginTypeNotFoundException>();
        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task A_type_that_is_not_pooled_is_refused_before_the_pool_is_looked_at()
    {
        var act = () => AssignAsync("no-such-pool", pluginTypeId: NativeTypeId);

        (await act.Should().ThrowAsync<PoolAssignmentRefusedException>()).Which.Code
            .Should().Be(PoolAssignmentRefusals.TypeNotPooledCode);
        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task A_pool_with_no_row_is_refused_as_unknown_before_the_directory_is_asked()
    {
        PublishPool("ghost");

        var act = () => AssignAsync("ghost");

        var refused = (await act.Should().ThrowAsync<PoolAssignmentRefusedException>()).Which;
        refused.Code.Should().Be(PoolAssignmentRefusals.PoolUnknownCode);
        refused.Message.Should().Contain(TypeId).And.Contain("ghost");
        await verification.DidNotReceiveWithAnyArgs().EnsureAsync(default!, default!, default);
        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task A_pool_with_no_published_replica_is_refused_as_not_connected_and_is_not_asked_to_verify()
    {
        var act = () => AssignAsync("edge");

        var refused = (await act.Should().ThrowAsync<PoolAssignmentRefusedException>()).Which;
        refused.Code.Should().Be(PoolAssignmentRefusals.PoolNotConnectedCode);
        refused.Message.Should().Contain(TypeId).And.Contain("edge");
        await verification.DidNotReceiveWithAnyArgs().EnsureAsync(default!, default!, default);
        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task A_pool_named_default_that_is_not_connected_is_refused_as_not_connected()
    {
        await AddDefaultRowAsync();
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(TypeId, "edge", Now.AddDays(-1)));
        await db.SaveChangesAsync();

        var act = () => AssignAsync(PoolIds.Default, Sut());

        var refused = (await act.Should().ThrowAsync<PoolAssignmentRefusedException>()).Which;
        refused.Code.Should().Be(PoolAssignmentRefusals.PoolNotConnectedCode);
        refused.Message.Should().Contain("the pool is not connected. Start the pool and try again.");
    }

    [Fact]
    public async Task An_assignment_of_a_type_with_egress_to_an_outside_pool_without_the_section_is_refused_and_changes_nothing()
    {
        await using var parts = await PooledEgressParts.StartAsync();
        PublishPool("edge");

        var act = () => AssignAsync("edge", EgressService(parts), EgressTypeId);

        var refused = (await act.Should().ThrowAsync<PoolAssignmentRefusedException>()).Which;
        refused.Code.Should().Be(PoolAssignmentRefusals.EgressProxyNotConfiguredCode);
        refused.Message.Should().Contain($"'{EgressTypeId}'").And.Contain("'edge'").And.Contain("Plugins:Pools:EgressProxy").And.Contain("Nothing was changed").And.Contain("restart the backend");
        await verification.DidNotReceiveWithAnyArgs().EnsureAsync(default!, default!, default);
        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task The_same_assignment_with_the_section_is_accepted()
    {
        await using var parts = await PooledEgressParts.StartAsync(Section);
        var edge = PublishPool("edge");

        await AssignAsync("edge", EgressService(parts), EgressTypeId);

        await verification.Received(1).EnsureAsync(edge, Arg.Any<PooledTypeSource>(), Arg.Any<CancellationToken>());
        (await db.PluginPoolAssignments.AsNoTracking().SingleAsync()).PoolId.Should().Be("edge");
    }

    [Fact]
    public async Task An_assignment_on_a_host_with_the_section_reads_no_grant()
    {
        var grants = Substitute.For<IPluginGrantStore>();
        await using var parts = await PooledEgressParts.StartAsync(Section, grants);
        PublishPool("edge");

        await AssignAsync("edge", EgressService(parts), EgressTypeId);

        await grants.DidNotReceiveWithAnyArgs().LoadAsync(default, default!, default);
        (await db.PluginPoolAssignments.AsNoTracking().SingleAsync()).PoolId.Should().Be("edge");
    }

    [Fact]
    public async Task A_type_without_network_egress_is_assigned_without_the_section()
    {
        await using var parts = await PooledEgressParts.StartAsync();
        PublishPool("edge");

        await AssignAsync("edge", EgressService(parts), PlainTypeId);

        (await db.PluginPoolAssignments.AsNoTracking().SingleAsync()).Should()
            .Match<PluginPoolAssignment>(row => row.PluginTypeId == PlainTypeId && row.PoolId == "edge");
    }

    [Fact]
    public async Task A_type_whose_stored_grant_withholds_network_egress_is_assigned_without_the_section()
    {
        await using var parts = await PooledEgressParts.StartAsync(grantStore: new FixedGrantStore([]));
        PublishPool("edge");

        await AssignAsync("edge", EgressService(parts), EgressTypeId);

        (await db.PluginPoolAssignments.AsNoTracking().SingleAsync()).PoolId.Should().Be("edge");
    }

    [Fact]
    public async Task A_verdict_of_the_target_pool_is_refused_with_its_text_and_the_type_is_left_as_it_was()
    {
        var edge = PublishPool("edge");
        const string problem = "The declaration differs. Refused by the pool 'edge'.";
        verification.EnsureAsync(edge, Arg.Any<PooledTypeSource>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(PooledCallFailures.Verification("declaration_mismatch", problem)));
        db.PluginPools.Add(new PluginPool("far", "Far", "hash", Now));
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(TypeId, "far", Now));
        await db.SaveChangesAsync();

        var act = () => AssignAsync("edge");

        var refused = (await act.Should().ThrowAsync<PoolAssignmentRefusedException>()).Which;
        refused.Code.Should().Be(PoolAssignmentRefusals.VerificationRefusedCode);
        refused.Message.Should().Be($"The plugin type '{TypeId}' cannot be assigned to the pool 'edge': {problem}");
        await verification.Received(1).EnsureAsync(edge, Arg.Any<PooledTypeSource>(), Arg.Any<CancellationToken>());
        (await db.PluginPoolAssignments.AsNoTracking().SingleAsync()).PoolId.Should().Be("far");
        (await db.AuditEntries.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_kept_refusal_of_a_pool_that_connects_from_outside_says_what_ends_it_in_the_assignments_refusal()
    {
        var (service, _) = ServiceOverARefusingEdgePool();

        var act = () => AssignAsync("edge", service);

        var refused = (await act.Should().ThrowAsync<PoolAssignmentRefusedException>()).Which;
        refused.Code.Should().Be(PoolAssignmentRefusals.VerificationRefusedCode);
        refused.Message.Should().EndWith(KeptSentence);
        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task An_assignment_answered_from_a_refusal_already_kept_carries_the_sentence_without_a_second_describe()
    {
        var (service, caller) = ServiceOverARefusingEdgePool();
        await FluentActions.Awaiting(() => AssignAsync("edge", service)).Should().ThrowAsync<PoolAssignmentRefusedException>();

        var act = () => AssignAsync("edge", service);

        var refused = (await act.Should().ThrowAsync<PoolAssignmentRefusedException>()).Which;
        refused.Code.Should().Be(PoolAssignmentRefusals.VerificationRefusedCode);
        refused.Message.Should().EndWith(KeptSentence);
        await caller.Received(1).CallAsync(
            LifecycleTargets.Describe,
            Arg.Any<DescribeTypeRequest>(),
            Arg.Any<JsonTypeInfo<DescribeTypeRequest>>(),
            Arg.Any<JsonTypeInfo<PluginTypeDescriptor>>(),
            Arg.Any<PoolCallOptions>(),
            Arg.Any<CancellationToken>());
        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task A_target_that_is_not_running_when_asked_is_refused_as_not_answering()
    {
        var edge = PublishPool("edge");
        verification.EnsureAsync(edge, Arg.Any<PooledTypeSource>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new PoolFailures().PoolNotRunningForVerification(TypeId, "edge", "the pool process ended")));

        var act = () => AssignAsync("edge");

        (await act.Should().ThrowAsync<PoolAssignmentRefusedException>()).Which.Code
            .Should().Be(PoolAssignmentRefusals.PoolNotAnsweringCode);
        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task A_target_that_overruns_the_describe_deadline_is_refused_as_not_answering()
    {
        var edge = PublishPool("edge");
        verification.EnsureAsync(edge, Arg.Any<PooledTypeSource>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new PoolFailures().DescribeOverran(TypeId, "edge", PooledTypeVerification.DescribeBudget)));

        var act = () => AssignAsync("edge");

        (await act.Should().ThrowAsync<PoolAssignmentRefusedException>()).Which.Code
            .Should().Be(PoolAssignmentRefusals.PoolNotAnsweringCode);
        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task A_failure_that_is_not_a_failure_of_the_pool_call_is_not_turned_into_a_refusal()
    {
        var edge = PublishPool("edge");
        verification.EnsureAsync(edge, Arg.Any<PooledTypeSource>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("boom")));

        var act = () => AssignAsync("edge");

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Be("boom");
        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task A_refusal_as_not_answering_carries_the_text_of_the_failure()
    {
        var edge = PublishPool("edge");
        verification.EnsureAsync(edge, Arg.Any<PooledTypeSource>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new PoolFailures().PoolNotRunningForVerification(TypeId, "edge", "the pool process ended")));

        var act = () => AssignAsync("edge");

        (await act.Should().ThrowAsync<PoolAssignmentRefusedException>()).Which.Message
            .Should().Contain("the pool process ended");
    }

    [Fact]
    public async Task A_cancellation_of_the_caller_while_the_verification_is_pending_propagates_and_writes_nothing()
    {
        var edge = PublishPool("edge");
        using var cancellation = new CancellationTokenSource();
        verification.EnsureAsync(edge, Arg.Any<PooledTypeSource>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                cancellation.Cancel();
                return Task.FromCanceled(call.Arg<CancellationToken>());
            });

        var act = () => Sut().AssignAsync(actor, TypeId, "edge", cancellationToken: cancellation.Token).WaitAsync(HangGuard);

        await act.Should().ThrowAsync<OperationCanceledException>();
        await verification.Received(1).EnsureAsync(edge, Arg.Any<PooledTypeSource>(), Arg.Any<CancellationToken>());
        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task An_unreadable_assembly_on_this_replica_propagates_as_the_error_that_names_the_file_and_writes_nothing()
    {
        PublishPool("edge");
        File.Delete(assemblyPath);

        var act = () => AssignAsync("edge");

        var failure = (await act.Should().ThrowAsync<PluginFilesUnreadableException>()).Which;
        failure.Message.Should().Contain(Path.GetFileName(assemblyPath));
        await verification.DidNotReceiveWithAnyArgs().EnsureAsync(default!, default!, default);
        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task A_pool_that_could_not_fetch_the_files_answers_pool_not_answering_with_its_text()
    {
        var edge = PublishPool("edge");
        verification.EnsureAsync(edge, Arg.Any<PooledTypeSource>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new PooledPluginCallException(PluginCallCodes.FilesUnavailable, "The pool could not fetch the file 'bin/Acme.dll' of the plugin build.")));

        var act = () => AssignAsync("edge");

        var refused = (await act.Should().ThrowAsync<PoolAssignmentRefusedException>()).Which;
        refused.Code.Should().Be(PoolAssignmentRefusals.PoolNotAnsweringCode);
        refused.Message.Should().Contain("bin/Acme.dll");
        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task A_build_this_host_cannot_list_propagates_as_the_error_that_names_the_file_and_writes_nothing()
    {
        var edge = PublishPool("edge");
        verification.EnsureAsync(edge, Arg.Any<PooledTypeSource>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new PluginFilesUnreadableException("The file 'bin/Acme.dll' of the plugin build cannot be read.")));

        var act = () => AssignAsync("edge");

        (await act.Should().ThrowAsync<PluginFilesUnreadableException>()).Which.Message.Should().Contain("bin/Acme.dll");
        await AssertNothingWrittenAsync();
    }

    [Theory]
    [InlineData("Edge")]
    [InlineData("has space")]
    [InlineData("")]
    [InlineData("has_underscore")]
    [InlineData("-")]
    [InlineData("a-")]
    [InlineData("-a")]
    public async Task A_pool_id_of_the_wrong_shape_is_refused_as_unknown_before_the_database_is_asked(string poolId)
    {
        var unusable = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase($"pool-assign-{Guid.NewGuid():N}").Options);
        await unusable.DisposeAsync();
        var service = new PluginPoolService(unusable, authz, clock, registry, directory, stateView, DeploymentCapabilities.All, directory, sessions, coordination, placements, new PoolFailures(), identity, () => hostTable, () => new PoolHostRefusals(hostRule, () => hostTable, generations, processIdentity), () => NoAssignmentForward.Instance, new FixedPartsPlacement(), applications, tokens, workloads, workloadOperations, activeIntents);

        var act = () => AssignAsync(poolId, service);

        var refused = (await act.Should().ThrowAsync<PoolAssignmentRefusedException>()).Which;
        refused.Code.Should().Be(PoolAssignmentRefusals.PoolUnknownCode);
        await verification.DidNotReceiveWithAnyArgs().EnsureAsync(default!, default!, default);
    }

    [Fact]
    public async Task A_pool_that_answers_the_verification_call_with_a_failure_is_refused_as_not_answering_in_neutral_words()
    {
        var edge = PublishPool("edge");
        verification.EnsureAsync(edge, Arg.Any<PooledTypeSource>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new PooledPluginCallException(PoolCallCodes.Busy, "The pool is busy.")));

        var act = () => AssignAsync("edge");

        var refused = (await act.Should().ThrowAsync<PoolAssignmentRefusedException>()).Which;
        refused.Code.Should().Be(PoolAssignmentRefusals.PoolNotAnsweringCode);
        refused.Message.Should().StartWith($"The plugin type '{TypeId}' cannot be assigned to the pool 'edge': ")
            .And.Contain("The pool is busy.").And.EndWith("Nothing was changed; try again.")
            .And.NotContain("not running").And.NotContain("did not answer");
        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task Assigning_a_type_with_no_row_places_it_after_the_pool_verified_it_and_names_no_pool_it_left()
    {
        var edge = PublishPool("edge");

        await AssignAsync("edge");

        await verification.Received(1).EnsureAsync(edge, Arg.Any<PooledTypeSource>(), Arg.Any<CancellationToken>());
        (await db.PluginPoolAssignments.AsNoTracking().SingleAsync()).PoolId.Should().Be("edge");
        (await db.AuditEntries.AsNoTracking().SingleAsync()).MetadataJson.Should().Contain("\"fromPoolId\":null");
    }

    [Fact]
    public async Task Assigning_the_pool_the_row_names_writes_nothing_and_verifies_nothing()
    {
        PublishPool("edge");
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(TypeId, "edge", Now.AddDays(-1)));
        await db.SaveChangesAsync();

        await AssignAsync("edge");

        await verification.DidNotReceiveWithAnyArgs().EnsureAsync(default!, default!, default);
        (await db.PluginPoolAssignments.AsNoTracking().SingleAsync()).AssignedAtUtc.Should().Be(Now.AddDays(-1));
        (await db.AuditEntries.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_verified_move_writes_the_row_and_one_audit_entry_naming_both_pools()
    {
        var edge = PublishPool("edge");

        await AssignAsync("edge");

        await verification.Received(1).EnsureAsync(edge, Arg.Is<PooledTypeSource>(s => s.PluginTypeId == TypeId && s.Version == "1.0.0"), Arg.Any<CancellationToken>());
        (await db.PluginPoolAssignments.AsNoTracking().SingleAsync()).Should()
            .Match<PluginPoolAssignment>(row => row.PluginTypeId == TypeId && row.PoolId == "edge" && row.AssignedAtUtc == Now);
        var entry = await db.AuditEntries.AsNoTracking().SingleAsync();
        entry.EventType.Should().Be(PluginPoolService.AssignedAuditEvent);
        entry.UserId.Should().Be(actor);
        entry.MetadataJson.Should().Contain(TypeId).And.Contain("edge").And.Contain("\"fromPoolId\":null");
    }

    [Fact]
    public async Task A_second_move_changes_the_row_in_place_and_names_the_pool_it_left()
    {
        PublishPool("edge");
        db.PluginPools.Add(new PluginPool("far", "Far", "hash", Now));
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(TypeId, "far", Now.AddDays(-1)));
        await db.SaveChangesAsync();

        await AssignAsync("edge");

        (await db.PluginPoolAssignments.AsNoTracking().SingleAsync()).PoolId.Should().Be("edge");
        (await db.AuditEntries.AsNoTracking().SingleAsync()).MetadataJson.Should().Contain("far").And.Contain("edge");
    }

    [Fact]
    public async Task Assigning_to_a_pool_named_default_moves_the_row_like_any_pool_after_it_verified_the_type()
    {
        await AddDefaultRowAsync();
        var home = PublishPool(PoolIds.Default);
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(TypeId, "edge", Now.AddDays(-1)));
        await db.SaveChangesAsync();

        await AssignAsync(PoolIds.Default);

        await verification.Received(1).EnsureAsync(home, Arg.Any<PooledTypeSource>(), Arg.Any<CancellationToken>());
        (await db.PluginPoolAssignments.AsNoTracking().SingleAsync()).PoolId.Should().Be(PoolIds.Default);
        (await db.AuditEntries.AsNoTracking().SingleAsync()).EventType.Should().Be(PluginPoolService.AssignedAuditEvent);
    }

    [Fact]
    public async Task A_move_to_the_default_pool_without_a_row_of_a_type_that_is_not_registered_stays_not_found()
    {
        var act = () => AssignAsync(PoolIds.Default, pluginTypeId: "acme-gone");

        await act.Should().ThrowAsync<PluginTypeNotFoundException>();
        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task A_move_to_an_extra_pool_keeps_the_refusal_for_a_type_that_is_not_registered_even_when_it_has_a_row()
    {
        PublishPool("edge");
        db.PluginPools.Add(new PluginPool("far", "Far", "hash", Now));
        db.PluginPoolAssignments.Add(new PluginPoolAssignment("acme-gone", "far", Now.AddDays(-1)));
        await db.SaveChangesAsync();

        var act = () => AssignAsync("edge", pluginTypeId: "acme-gone");

        await act.Should().ThrowAsync<PluginTypeNotFoundException>();
        (await db.PluginPoolAssignments.AsNoTracking().SingleAsync()).PoolId.Should().Be("far");
    }

    [Fact]
    public async Task A_move_of_a_type_whose_pool_lost_its_session_less_than_the_grace_ago_is_refused_and_writes_nothing()
    {
        await AddDefaultRowAsync();
        PublishPool(PoolIds.Default);
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(TypeId, "edge", Now.AddDays(-1)));
        await db.SaveChangesAsync();
        sessions.InGrace.Add("edge");
        poolsOptions.HeartbeatSeconds = 10;

        var act = () => AssignAsync(PoolIds.Default);

        var refused = (await act.Should().ThrowAsync<PoolAssignmentRefusedException>()).Which;
        refused.Code.Should().Be(PoolAssignmentRefusals.PoolInGraceCode);
        refused.Message.Should().Be(
            $"The pool 'edge' lost its session; its instances are freed 45 seconds after that. Try again then.");
        await verification.DidNotReceiveWithAnyArgs().EnsureAsync(default!, default!, default);
        (await db.PluginPoolAssignments.AsNoTracking().SingleAsync()).PoolId.Should().Be("edge");
        (await db.AuditEntries.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_move_of_a_type_whose_pool_is_not_in_its_grace_is_not_refused_for_the_grace()
    {
        await AddDefaultRowAsync();
        PublishPool(PoolIds.Default);
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(TypeId, "edge", Now.AddDays(-1)));
        await db.SaveChangesAsync();
        sessions.InGrace.Add("far");

        await AssignAsync(PoolIds.Default);

        (await db.PluginPoolAssignments.AsNoTracking().SingleAsync()).PoolId.Should().Be(PoolIds.Default);
    }

    [Fact]
    public async Task A_pool_is_created_on_a_clustered_host()
    {
        coordination.IsClustered.Returns(true);

        var created = await DeployAsync(Sut(), "garage", "Garage").WaitAsync(HangGuard);

        created.Id.Should().Be("garage");
        (await db.PluginPools.AsNoTracking().SingleAsync(pool => pool.Id == "garage")).Name.Should().Be("Garage");
    }

    [Fact]
    public async Task An_assignment_to_a_pool_another_replica_hosts_is_forwarded_to_that_host_under_the_actor_and_writes_nothing_here()
    {
        coordination.IsClustered.Returns(true);
        hostRule.HostedElsewhere("edge");
        var hostProcess = Guid.NewGuid();
        var poolReplica = Guid.NewGuid();
        HostsAre(new PoolHost("edge", "reeve-1", hostProcess, poolReplica, Now, "9.9.9", []));
        ForwardAnswers(PoolTypeForwardWire.WriteAssignAnswer());

        await AssignAsync("edge");

        await typeForward.Received(1).ForwardAsync(
            new PoolTypeForwardDestination(new ReplicaProcess("reeve-1", hostProcess), "edge", poolReplica, TypeId),
            PoolTypeForwardOperations.PoolAssign,
            Arg.Is<JsonElement>(body => PoolTypeForwardWire.ReadAssignRequest(body) == new PoolTypeAssignRequest(actor, CapabilityCaller.Actor)),
            PoolForwardBudget.Assign,
            null,
            null,
            Arg.Any<CancellationToken>());
        await verification.DidNotReceiveWithAnyArgs().EnsureAsync(default!, default!, default);
        await AssertNothingWrittenAsync();
    }

    [Theory]
    [InlineData(false, "no replica reports the pool now")]
    [InlineData(true, "cannot be told now")]
    public async Task A_pool_with_no_known_host_is_refused_with_the_text_that_says_so_and_is_not_forwarded(bool notKnown, string where)
    {
        coordination.IsClustered.Returns(true);
        hostRule.HostedElsewhere("edge");
        hostTable.ReadAsync(Arg.Any<CancellationToken>()).Returns(notKnown ? PoolHosts.NotKnown : PoolHosts.Of([]));

        var refused = (await ((Func<Task>)(() => AssignAsync("edge"))).Should().ThrowAsync<PoolAssignmentRefusedException>()).Which;

        refused.Code.Should().Be(PoolAssignmentRefusals.NotPoolHostCode);
        refused.Message.Should().Contain($"'{TypeId}'").And.Contain("'edge'").And.Contain(where).And.Contain("ry again");
        typeForward.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_host_entry_this_replica_cannot_forward_to_is_refused_naming_the_host(bool thisReplicasOwnProcess)
    {
        coordination.IsClustered.Returns(true);
        hostRule.HostedElsewhere("edge");
        HostsAre(new PoolHost("edge", "reeve-1", thisReplicasOwnProcess ? processIdentity.Local.ProcessId : null, Guid.NewGuid(), Now, "9.9.9", []));

        var refused = (await ((Func<Task>)(() => AssignAsync("edge"))).Should().ThrowAsync<PoolAssignmentRefusedException>()).Which;

        refused.Code.Should().Be(PoolAssignmentRefusals.NotPoolHostCode);
        refused.Message.Should().Be(
            $"The plugin type '{TypeId}' cannot be assigned to the pool 'edge' by this replica: the pool is hosted by replica 'reeve-1'. This replica cannot reach it (not_pool_host).");
        typeForward.ReceivedCalls().Should().BeEmpty();
        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task A_mistyped_pool_is_answered_pool_unknown_without_a_forward()
    {
        coordination.IsClustered.Returns(true);
        hostRule.HostedElsewhere("nope");
        HostsAre(new PoolHost("nope", "reeve-1", Guid.NewGuid(), Guid.NewGuid(), Now, "9.9.9", []));

        var refused = (await ((Func<Task>)(() => AssignAsync("nope"))).Should().ThrowAsync<PoolAssignmentRefusedException>()).Which;

        refused.Code.Should().Be(PoolAssignmentRefusals.PoolUnknownCode);
        typeForward.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task An_assignment_already_in_place_costs_no_forward()
    {
        coordination.IsClustered.Returns(true);
        hostRule.HostedElsewhere("edge");
        HostsAre(new PoolHost("edge", "reeve-1", Guid.NewGuid(), Guid.NewGuid(), Now, "9.9.9", []));
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(TypeId, "edge", Now.AddDays(-1)));
        await db.SaveChangesAsync();

        await AssignAsync("edge");

        typeForward.ReceivedCalls().Should().BeEmpty();
        (await db.AuditEntries.CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData(PoolAssignmentRefusals.TypeNotOfferedCode)]
    [InlineData(PoolAssignmentRefusals.TypeNotPooledCode)]
    [InlineData(PoolAssignmentRefusals.PoolUnknownCode)]
    [InlineData(PoolAssignmentRefusals.PoolNotConnectedCode)]
    [InlineData(PoolAssignmentRefusals.PoolNotAnsweringCode)]
    [InlineData(PoolAssignmentRefusals.VerificationRefusedCode)]
    [InlineData(PoolAssignmentRefusals.AssignmentChangedCode)]
    [InlineData(PoolAssignmentRefusals.PoolInGraceCode)]
    [InlineData(PoolAssignmentRefusals.NotPoolHostCode)]
    [InlineData(PoolAssignmentRefusals.EgressProxyNotConfiguredCode)]
    [InlineData(FeatureManagedException.ErrorCode)]
    [InlineData(CapabilitySwitchedOffException.ErrorCode)]
    public async Task Each_refusal_of_the_host_reaches_the_caller_with_its_code_and_text(string code)
    {
        ForwardedAssignmentAt("reeve-1");
        ForwardFails(new PooledPluginCallException(code, "host text"));

        var refused = (await ((Func<Task>)(() => AssignAsync("edge"))).Should().ThrowAsync<PoolAssignmentRefusedException>()).Which;

        (refused.Code, refused.Message).Should().Be((code, "host text"));
        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task A_type_the_host_does_not_know_is_rebuilt_as_not_found()
    {
        ForwardedAssignmentAt("reeve-1");
        ForwardFails(new PooledPluginCallException(PoolAssignCodes.TypeNotFound, "host text"));

        var act = () => AssignAsync("edge");

        (await act.Should().ThrowAsync<PluginTypeNotFoundException>()).Which.Message.Should().Contain(TypeId);
    }

    [Fact]
    public async Task A_permission_refused_at_the_host_is_rebuilt_as_unauthorized_with_the_host_text()
    {
        ForwardedAssignmentAt("reeve-1");
        ForwardFails(new PooledPluginCallException(PoolAssignCodes.Forbidden, "host text"));

        var act = () => AssignAsync("edge");

        (await act.Should().ThrowAsync<UnauthorizedAccessException>()).Which.Message.Should().Be("host text");
    }

    [Fact]
    public async Task Files_the_host_cannot_read_are_rebuilt_as_the_error_that_names_the_file()
    {
        ForwardedAssignmentAt("reeve-1");
        ForwardFails(new PooledPluginCallException(PluginFilesUnreadableException.Code, "The file 'bin/Acme.dll' cannot be read."));

        var act = () => AssignAsync("edge");

        (await act.Should().ThrowAsync<PluginFilesUnreadableException>()).Which.Message.Should().Contain("bin/Acme.dll");
    }

    [Theory]
    [InlineData(PoolForwardCodes.NotHost)]
    [InlineData(PoolForwardCodes.HostFenced)]
    [InlineData(PoolForwardCodes.BuildMismatch)]
    [InlineData(PoolForwardCodes.NotTaken)]
    [InlineData(PoolForwardCodes.Refused)]
    [InlineData(PoolTypeForwardCodes.RequestTooLarge)]
    public async Task A_forward_that_ran_nothing_is_answered_with_its_own_code(string code)
    {
        ForwardedAssignmentAt("reeve-1");
        ForwardFails(new PooledPluginCallException(code, "Nothing ran. relay text"));

        var refused = (await ((Func<Task>)(() => AssignAsync("edge"))).Should().ThrowAsync<PoolAssignmentRefusedException>()).Which;

        (refused.Code, refused.Message).Should().Be((code, "Nothing ran. relay text"));
        PoolAssignmentRefusals.IsForwardRefusal(refused.Code).Should().BeTrue();
    }

    [Theory]
    [InlineData(PoolForwardCodes.Failed)]
    [InlineData(PoolTypeForwardCodes.ResponseTooLarge)]
    [InlineData("a_code_the_host_did_not_map")]
    public async Task A_forward_that_may_have_run_is_answered_unconfirmed(string code)
    {
        ForwardedAssignmentAt("reeve-1");
        ForwardFails(new PooledPluginCallException(code, "relay text"));

        await AssertUnconfirmedAsync();
    }

    [Fact]
    public async Task A_forward_that_ends_at_its_deadline_is_answered_unconfirmed()
    {
        ForwardedAssignmentAt("reeve-1");
        ForwardFails(new TimeoutException("not confirmed"));

        await AssertUnconfirmedAsync();
    }

    [Fact]
    public async Task An_answer_of_the_host_that_cannot_be_read_is_answered_unconfirmed()
    {
        ForwardedAssignmentAt("reeve-1");
        ForwardAnswers(JsonDocument.Parse("[]").RootElement.Clone());

        await AssertUnconfirmedAsync();
    }

    [Fact]
    public async Task A_caller_that_stops_waiting_for_the_forward_is_not_told_it_was_unconfirmed()
    {
        ForwardedAssignmentAt("reeve-1");
        ForwardFails(new OperationCanceledException());

        var act = () => AssignAsync("edge");

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task The_grace_of_the_current_pool_held_here_does_not_stop_a_forwarded_move()
    {
        ForwardedAssignmentAt("reeve-1");
        ForwardAnswers(PoolTypeForwardWire.WriteAssignAnswer());
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(TypeId, "garage", Now.AddDays(-1)));
        await db.SaveChangesAsync();
        sessions.InGrace.Add("garage");

        await AssignAsync("edge");

        await typeForward.ReceivedWithAnyArgs(1).ForwardAsync(default!, default!, default, default, default, default, default);
    }

    [Fact]
    public async Task The_host_refuses_a_move_while_it_holds_the_grace_of_the_current_pool()
    {
        PublishPool("edge");
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(TypeId, "garage", Now.AddDays(-1)));
        await db.SaveChangesAsync();
        sessions.InGrace.Add("garage");

        var act = () => Sut().AssignHereAsync(actor, TypeId, "edge", CapabilityCaller.Actor, CancellationToken.None).WaitAsync(HangGuard);

        (await act.Should().ThrowAsync<PoolAssignmentRefusedException>()).Which.Code.Should().Be(PoolAssignmentRefusals.PoolInGraceCode);
        typeForward.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task The_host_assigns_a_forwarded_type_without_forwarding_again()
    {
        coordination.IsClustered.Returns(true);
        hostRule.HostedElsewhere("edge");
        HostsAre(new PoolHost("edge", "reeve-1", Guid.NewGuid(), Guid.NewGuid(), Now, "9.9.9", []));
        var withoutSession = () => Sut().AssignHereAsync(actor, TypeId, "edge", CapabilityCaller.Actor, CancellationToken.None).WaitAsync(HangGuard);

        (await withoutSession.Should().ThrowAsync<PoolAssignmentRefusedException>()).Which.Code.Should().Be(PoolAssignmentRefusals.NotPoolHostCode);
        PublishPool("edge");
        await Sut().AssignHereAsync(actor, TypeId, "edge", CapabilityCaller.Actor, CancellationToken.None).WaitAsync(HangGuard);

        typeForward.ReceivedCalls().Should().BeEmpty();
        (await db.PluginPoolAssignments.AsNoTracking().SingleAsync()).PoolId.Should().Be("edge");
    }

    [Fact]
    public async Task The_replica_that_hosts_the_pool_assigns_the_type_as_a_host_that_is_not_clustered_does()
    {
        coordination.IsClustered.Returns(true);
        var edge = PublishPool("edge");

        await AssignAsync("edge");

        await verification.Received(1).EnsureAsync(edge, Arg.Any<PooledTypeSource>(), Arg.Any<CancellationToken>());
        (await db.PluginPoolAssignments.AsNoTracking().SingleAsync()).PoolId.Should().Be("edge");
    }

    [Fact]
    public async Task A_move_to_the_pool_the_backend_launches_is_made_by_any_replica_of_a_clustered_host()
    {
        coordination.IsClustered.Returns(true);
        await AddDefaultRowAsync();
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(TypeId, "edge", Now.AddDays(-1)));
        await db.SaveChangesAsync();
        PublishPool(PoolIds.Default);
        hostRule.HostedElsewhere("edge");

        await AssignAsync(PoolIds.Default);

        (await db.PluginPoolAssignments.AsNoTracking().SingleAsync()).PoolId.Should().Be(PoolIds.Default);
        typeForward.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task A_pool_the_backend_launches_that_has_no_session_here_stays_not_connected_on_a_clustered_host()
    {
        await AddDefaultRowAsync();
        coordination.IsClustered.Returns(true);
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(TypeId, "edge", Now));
        await db.SaveChangesAsync();

        var refused = (await ((Func<Task>)(() => AssignAsync(PoolIds.Default))).Should().ThrowAsync<PoolAssignmentRefusedException>()).Which;

        refused.Code.Should().Be(PoolAssignmentRefusals.PoolNotConnectedCode);
    }

    [Fact]
    public async Task The_forwarded_assignment_runs_at_the_host_under_the_actor_and_writes_one_audit_entry()
    {
        coordination.IsClustered.Returns(true);
        var edge = PublishPool("edge");

        var answer = await HostOperation(Sut()).RunAsync(ForwardedAssignment("edge", actor, CapabilityCaller.Actor), CancellationToken.None).WaitAsync(HangGuard);

        PoolTypeForwardWire.ReadAssignAnswer(answer).Should().NotBeNull();
        await verification.Received(1).EnsureAsync(edge, Arg.Any<PooledTypeSource>(), Arg.Any<CancellationToken>());
        (await db.PluginPoolAssignments.AsNoTracking().SingleAsync()).Should()
            .Match<PluginPoolAssignment>(row => row.PluginTypeId == TypeId && row.PoolId == "edge");
        var entry = await db.AuditEntries.AsNoTracking().SingleAsync();
        entry.EventType.Should().Be(PluginPoolService.AssignedAuditEvent);
        entry.UserId.Should().Be(actor);
    }

    [Fact]
    public async Task The_forwarded_assignment_is_checked_for_permission_as_the_actor_it_carries()
    {
        var forwardedActor = Guid.NewGuid();
        PublishPool("edge");

        await HostOperation(Sut()).RunAsync(ForwardedAssignment("edge", forwardedActor, CapabilityCaller.Actor), CancellationToken.None).WaitAsync(HangGuard);

        await authz.Received(1).EnsurePermissionAsync(forwardedActor, PermissionCodes.IntegrationsManage, Arg.Any<CancellationToken>());
        (await db.AuditEntries.AsNoTracking().SingleAsync()).UserId.Should().Be(forwardedActor);
    }

    [Fact]
    public async Task A_capability_switched_off_at_the_host_is_answered_with_its_code()
    {
        PublishPool("edge");
        var service = Sut(DeploymentCapabilities.Off(CapabilitySwitches.PluginInstall));

        var act = () => HostOperation(service).RunAsync(ForwardedAssignment("edge", actor, CapabilityCaller.Actor), CancellationToken.None).WaitAsync(HangGuard);

        (await act.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(CapabilitySwitchedOffException.ErrorCode);
        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task A_refusal_of_the_assignment_at_the_host_leaves_it_as_a_call_failure_with_its_code_and_text()
    {
        coordination.IsClustered.Returns(true);
        hostRule.HostedElsewhere("edge");
        hostTable.ReadAsync(Arg.Any<CancellationToken>()).Returns(PoolHosts.NotKnown);

        var act = () => HostOperation(Sut()).RunAsync(ForwardedAssignment("edge", actor, CapabilityCaller.Actor), CancellationToken.None).WaitAsync(HangGuard);

        var failure = (await act.Should().ThrowAsync<PoolCallException>()).Which;
        failure.Code.Should().Be(PoolAssignmentRefusals.NotPoolHostCode);
        failure.Message.Should().Contain("cannot be told now");
        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task A_type_the_host_does_not_know_is_answered_with_the_type_not_found_code()
    {
        PublishPool("edge");

        var act = () => HostOperation(Sut()).RunAsync(ForwardedAssignment("edge", actor, CapabilityCaller.Actor, "acme-missing"), CancellationToken.None).WaitAsync(HangGuard);

        (await act.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolAssignCodes.TypeNotFound);
    }

    [Fact]
    public async Task A_refused_permission_at_the_host_is_answered_with_the_forbidden_code()
    {
        PublishPool("edge");
        authz.EnsurePermissionAsync(actor, PermissionCodes.IntegrationsManage, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new UnauthorizedAccessException("no")));

        var act = () => HostOperation(Sut()).RunAsync(ForwardedAssignment("edge", actor, CapabilityCaller.Actor), CancellationToken.None).WaitAsync(HangGuard);

        (await act.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolAssignCodes.Forbidden);
        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task Files_the_host_cannot_read_are_answered_with_the_unreadable_code()
    {
        var edge = PublishPool("edge");
        verification.EnsureAsync(edge, Arg.Any<PooledTypeSource>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new PluginFilesUnreadableException("The file 'bin/Acme.dll' cannot be read.")));

        var act = () => HostOperation(Sut()).RunAsync(ForwardedAssignment("edge", actor, CapabilityCaller.Actor), CancellationToken.None).WaitAsync(HangGuard);

        (await act.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginFilesUnreadableException.Code);
    }

    [Fact]
    public async Task A_failure_the_host_does_not_map_is_left_to_the_forward_to_answer()
    {
        PublishPool("edge");
        verification.EnsureAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromException(new InvalidOperationException("surprise")));

        var act = () => HostOperation(Sut()).RunAsync(ForwardedAssignment("edge", actor, CapabilityCaller.Actor), CancellationToken.None).WaitAsync(HangGuard);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Theory]
    [InlineData("Garage")]
    [InlineData("has space")]
    [InlineData("")]
    [InlineData("has_underscore")]
    [InlineData("-")]
    [InlineData("a-")]
    [InlineData("-a")]
    public async Task Creating_a_pool_with_an_id_of_the_wrong_shape_is_refused_with_its_code_and_text(string poolId)
    {
        var refused = await RefusedAsync(() => DeployAsync(Sut(), poolId, "Garage"));

        refused.Code.Should().Be(PoolRequestRefusals.PoolIdInvalidCode);
        refused.Message.Should().Be(
            "A pool id is 1 to 63 characters of lowercase letters, digits and hyphens, beginning and ending with a letter or digit.");
        await AssertNoPoolRowAsync(poolId);
    }

    [Fact]
    public async Task Creating_a_pool_named_default_is_an_ordinary_create()
    {
        var created = await DeployAsync(Sut(), PoolIds.Default, "Default");

        created.Id.Should().Be(PoolIds.Default);
        created.IsDefault.Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("1234567890123456789012345678901234567890123456789012345678901234567890123456789012345678901234567890123456789012345678901")]
    public async Task Creating_a_pool_with_a_blank_or_overlong_name_is_refused_with_its_code_and_text(string name)
    {
        var refused = await RefusedAsync(() => DeployAsync(Sut(), "garage", name));

        refused.Code.Should().Be(PoolRequestRefusals.PoolNameInvalidCode);
        refused.Message.Should().Be("A pool name is 1 to 100 characters, not blank, and holds no control or invisible formatting characters.");
        await AssertNoPoolRowAsync("garage");
    }

    [Theory]
    [InlineData("Gar\u0000age")]
    [InlineData("Gar\nage")]
    [InlineData("Gar\u200Bage")]
    [InlineData("Garage\u0000")]
    [InlineData("\u0001Garage")]
    public async Task Creating_a_pool_whose_name_holds_a_control_character_is_refused_with_its_code_and_text(string name)
    {
        var refused = await RefusedAsync(() => DeployAsync(Sut(), "garage", name));

        refused.Code.Should().Be(PoolRequestRefusals.PoolNameInvalidCode);
        refused.Message.Should().Be("A pool name is 1 to 100 characters, not blank, and holds no control or invisible formatting characters.");
        await AssertNoPoolRowAsync("garage");
    }

    [Fact]
    public async Task Creating_a_pool_whose_id_exists_is_refused_with_its_code_and_text()
    {
        var refused = await RefusedAsync(() => DeployAsync(Sut(), "edge", "Again"));

        refused.Code.Should().Be(PoolRequestRefusals.PoolExistsCode);
        refused.Message.Should().Be("The pool 'edge' already exists.");
        (await db.AuditEntries.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_deploy_stores_the_hash_and_the_protected_token_and_deploys_the_application_the_row_names()
    {
        var deployed = await DeployAsync(Sut(), "garage", " Garage ").WaitAsync(HangGuard);

        var row = await db.PluginPools.AsNoTracking().SingleAsync(pool => pool.Id == "garage");
        row.ApplicationId.Should().NotBeNull();
        deployed.ApplicationId.Should().Be(row.ApplicationId);
        var token = tokens.Unprotect("garage", row.ProtectedToken!);
        PoolTokens.TryParse(token).Should().BeTrue("the protected copy is a pool token");
        (row.TokenHash == PoolTokens.Hash(token)).Should().BeTrue("the stored hash is the hash of the protected token");
        row.Name.Should().Be("Garage");
        deployed.Should().Match<PluginPoolView>(view =>
            view.Id == "garage" && view.Name == "Garage" && !view.Connected && view.Since == null && view.Build == null);
        await applications.Received(1).DeployPluginPoolAsync(
            actor,
            row.ApplicationId!.Value,
            Arg.Is<ApplicationDeployRequest>(request =>
                request.DisplayName == "Garage" && request.RequirementsFingerprint == "fingerprint"
                && ReferenceEquals(request.Parameters, DeployParameters)),
            Arg.Any<CancellationToken>());
        var entry = await db.AuditEntries.AsNoTracking().SingleAsync();
        entry.EventType.Should().Be(PluginPoolService.CreatedAuditEvent);
        entry.UserId.Should().Be(actor);
        (entry.MetadataJson!.Contains(token, StringComparison.Ordinal) || entry.MetadataJson.Contains(row.TokenHash, StringComparison.Ordinal)
                || entry.MetadataJson.Contains(row.ProtectedToken!, StringComparison.Ordinal))
            .Should().BeFalse("the audit entry holds neither the token, its hash nor its protected copy");
        entry.MetadataJson.Should().Contain("garage").And.Contain("Garage");
    }

    [Fact]
    public async Task A_deploy_whose_application_is_refused_removes_the_pool_row_and_passes_the_refusal_on()
    {
        applications.DeployPluginPoolAsync(default, default, null!, default)
            .ReturnsForAnyArgs(Task.FromException<ApplicationDto>(
                new ApplicationRefusedException(ApplicationRefusedException.RequirementsChanged, "Review it again.")));

        var act = () => DeployAsync(Sut(), "garage", "Garage").WaitAsync(HangGuard);

        (await act.Should().ThrowAsync<ApplicationRefusedException>()).Which.Code.Should().Be(ApplicationRefusedException.RequirementsChanged);
        await AssertNoPoolRowAsync("garage");
        (await db.AuditEntries.AsNoTracking().CountAsync(entry => entry.EventType == PluginPoolService.CreatedAuditEvent))
            .Should().Be(0, "a pool whose application was refused was never created");
    }

    [Fact]
    public async Task A_deploy_that_fails_after_its_application_was_recorded_keeps_the_pool_row_and_records_it_created()
    {
        applications.DeployPluginPoolAsync(default, default, null!, default).ReturnsForAnyArgs(call =>
        {
            db.WorkloadApplications.Add(new Reeve.Domain.Applications.WorkloadApplication(
                call.ArgAt<Guid>(1), PluginPoolApplication.TypeId, "Garage",
                new Reeve.Domain.Workloads.ConsentedDeploymentProfile(
                    new Dictionary<string, Reeve.Workloads.Abstractions.Domain.WorkloadPrivilegeRequirements>(StringComparer.Ordinal)),
                actor, Now));
            db.SaveChanges();
            return Task.FromException<ApplicationDto>(new OperationCanceledException());
        });

        var act = () => DeployAsync(Sut(), "garage", "Garage").WaitAsync(HangGuard);

        await act.Should().ThrowAsync<OperationCanceledException>();
        var row = await db.PluginPools.AsNoTracking().SingleAsync(pool => pool.Id == "garage");
        (await db.WorkloadApplications.AsNoTracking().SingleAsync()).Id.Should().Be(row.ApplicationId!.Value);
        (await db.AuditEntries.AsNoTracking().CountAsync(entry => entry.EventType == PluginPoolService.CreatedAuditEvent))
            .Should().Be(1, "the pool exists with its application, so the panel shows it and it can be deleted");
    }

    [Fact]
    public async Task A_pool_created_without_a_count_requires_one_process()
    {
        var created = await DeployAsync(Sut(), "garage", "Garage").WaitAsync(HangGuard);

        created.RequiredProcesses.Should().Be(1);
        (await db.PluginPools.AsNoTracking().SingleAsync(pool => pool.Id == "garage")).RequiredProcesses.Should().Be(1);
    }

    [Fact]
    public async Task A_pool_created_with_a_count_of_none_keeps_none()
    {
        var created = await DeployAsync(Sut(), "garage", "Garage", 0).WaitAsync(HangGuard);

        created.RequiredProcesses.Should().Be(0);
        (await db.PluginPools.AsNoTracking().SingleAsync(pool => pool.Id == "garage")).RequiredProcesses.Should().Be(0);
        (await db.AuditEntries.AsNoTracking().SingleAsync()).MetadataJson.Should().Contain("requiredProcesses");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    public async Task Creating_a_pool_with_a_count_beyond_none_or_one_is_refused_with_its_code_and_text(int count)
    {
        var refused = await RefusedAsync(() => DeployAsync(Sut(), "garage", "Garage", count));

        refused.Code.Should().Be(PoolRequestRefusals.RequiredProcessesInvalidCode);
        refused.Message.Should().Be("A pool's required process count is 0 (no alert when a pool that connects to a clustered backend is away) or 1.");
        await AssertNoPoolRowAsync("garage");
        (await db.AuditEntries.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task An_update_changes_the_count_and_writes_one_audit_entry()
    {
        await Sut().UpdateAsync(actor, "edge", 0).WaitAsync(HangGuard);

        var row = await db.PluginPools.AsNoTracking().SingleAsync(pool => pool.Id == "edge");
        row.RequiredProcesses.Should().Be(0);
        row.TokenHash.Should().Be("hash");
        var entry = await db.AuditEntries.AsNoTracking().SingleAsync();
        entry.EventType.Should().Be(PluginPoolService.RequiredProcessesChangedAuditEvent);
        entry.UserId.Should().Be(actor);
        entry.MetadataJson.Should().Contain("edge");
    }

    [Fact]
    public async Task An_update_to_the_count_a_pool_has_writes_nothing()
    {
        await Sut().UpdateAsync(actor, "edge", 1).WaitAsync(HangGuard);

        (await db.AuditEntries.CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-1)]
    [InlineData(2)]
    public async Task An_update_to_a_count_beyond_none_or_one_is_refused_and_changes_nothing(int? count)
    {
        var refused = await RefusedAsync(() => Sut().UpdateAsync(actor, "edge", count));

        refused.Code.Should().Be(PoolRequestRefusals.RequiredProcessesInvalidCode);
        (await db.PluginPools.AsNoTracking().SingleAsync()).RequiredProcesses.Should().Be(1);
        (await db.AuditEntries.CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData("nowhere")]
    [InlineData(PoolIds.Default)]
    public async Task An_update_of_a_pool_without_a_row_is_refused_as_unknown(string poolId)
    {
        var refused = await RefusedAsync(() => Sut().UpdateAsync(actor, poolId, 0));

        refused.Code.Should().Be(PoolRequestRefusals.PoolUnknownCode);
    }

    [Fact]
    public async Task The_list_answers_the_required_count_of_each_pool_row()
    {
        db.PluginPools.Add(new PluginPool("quiet", "Quiet", "hash", Now, requiredProcesses: 0));
        await db.SaveChangesAsync();

        var list = await Sut().ListAsync(actor).WaitAsync(HangGuard);

        list.Select(view => (view.Id, view.RequiredProcesses)).Should().Equal(("edge", 1), ("quiet", 0));
    }

    [Fact]
    public async Task Rotating_an_unknown_pool_is_refused_with_its_code_and_text()
    {
        var refused = await RefusedAsync(() => Sut().RotateTokenAsync(actor, "nowhere"));

        refused.Code.Should().Be(PoolRequestRefusals.PoolUnknownCode);
        refused.Message.Should().Be("The pool 'nowhere' does not exist.");
        sessions.Closes.Should().BeEmpty();
    }

    [Fact]
    public async Task Rotate_is_refused_while_the_pool_is_updated_and_keeps_the_token()
    {
        sessions.WatchedHash = "hash";
        activeIntents.GetActiveIntentIdAsync(EdgeApplication, Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());

        var act = () => Sut().RotateTokenAsync(actor, "edge").WaitAsync(HangGuard);

        (await act.Should().ThrowAsync<ApplicationRefusedException>()).Which.Code.Should().Be(ApplicationRefusedException.Busy);
        (await db.PluginPools.AsNoTracking().SingleAsync(pool => pool.Id == "edge")).TokenHash.Should().Be("hash");
        sessions.Closes.Should().BeEmpty();
        await workloadOperations.DidNotReceiveWithAnyArgs().RestartAsync(default, default);
    }

    [Fact]
    public async Task Rotate_whose_restart_meets_an_update_that_began_meanwhile_keeps_the_new_token_and_says_it_was_not_restarted()
    {
        sessions.WatchedHash = "hash";
        var workloadId = Guid.NewGuid();
        var workload = Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance.Create(
            workloadId, EdgeApplication, PluginPoolApplication.TypeId, PluginPoolApplication.TypeId, Now);
        workloads.ListByPluginInstanceAsync(EdgeApplication, Arg.Any<CancellationToken>()).Returns([workload]);
        workloadOperations.RestartAsync(workloadId, Arg.Any<CancellationToken>()).Returns(WorkloadOperationResult.Conflict(Guid.NewGuid()));

        var act = () => Sut().RotateTokenAsync(actor, "edge").WaitAsync(HangGuard);

        var refusal = (await act.Should().ThrowAsync<ApplicationRefusedException>()).Which;
        refusal.Code.Should().Be(ApplicationRefusedException.Busy);
        refusal.Message.Should().Contain("has a new token").And.Contain("was not restarted");
        (await db.PluginPools.AsNoTracking().SingleAsync(pool => pool.Id == "edge")).TokenHash.Should().NotBe("hash");
        sessions.Closes.Should().ContainSingle();
    }

    [Fact]
    public async Task Rotate_replaces_the_hash_and_the_protected_token_closes_the_live_session_and_restarts_the_pool_s_workloads_with_it()
    {
        sessions.WatchedHash = "hash";
        var workloadId = Guid.NewGuid();
        var workload = Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance.Create(
            workloadId, EdgeApplication, PluginPoolApplication.TypeId, PluginPoolApplication.TypeId, Now);
        workloads.ListByPluginInstanceAsync(EdgeApplication, Arg.Any<CancellationToken>()).Returns([workload]);

        await Sut().RotateTokenAsync(actor, "edge").WaitAsync(HangGuard);

        var row = await db.PluginPools.AsNoTracking().SingleAsync(pool => pool.Id == "edge");
        var token = tokens.Unprotect("edge", row.ProtectedToken!);
        (row.TokenHash == PoolTokens.Hash(token)).Should().BeTrue("the stored hash is the hash of the new protected token");
        row.TokenHash.Should().NotBe("hash");
        var close = sessions.Closes.Should().ContainSingle().Which;
        close.PoolId.Should().Be("edge");
        close.Reason.Should().Be(PluginPoolService.TokenRotatedCloseReason);
        close.RowPresentAtClose.Should().BeTrue("the pool's row still exists after a rotation");
        close.HashDifferedAtClose.Should().BeTrue("the new hash was saved before the session was closed");
        await workloadOperations.Received(1).RestartAsync(workloadId, Arg.Any<CancellationToken>());
        var entry = await db.AuditEntries.AsNoTracking().SingleAsync();
        entry.EventType.Should().Be(PluginPoolService.TokenRotatedAuditEvent);
        (entry.MetadataJson!.Contains(token, StringComparison.Ordinal) || entry.MetadataJson.Contains(row.TokenHash, StringComparison.Ordinal))
            .Should().BeFalse("the audit entry holds neither the token nor its hash");
    }

    [Fact]
    public async Task Rotating_a_pool_that_Reeve_did_not_deploy_is_refused_and_changes_nothing()
    {
        db.PluginPools.Add(new PluginPool("old", "Old", "old-hash", Now));
        await db.SaveChangesAsync();

        var refused = await RefusedAsync(() => Sut().RotateTokenAsync(actor, "old"));

        refused.Code.Should().Be(PoolRequestRefusals.PoolNotDeployedCode);
        (await db.PluginPools.AsNoTracking().SingleAsync(pool => pool.Id == "old")).TokenHash.Should().Be("old-hash");
        sessions.Closes.Should().BeEmpty();
        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task The_old_token_resolves_no_pool_after_a_rotation()
    {
        await DeployAsync(Sut(), "garage", "Garage").WaitAsync(HangGuard);
        var oldHash = (await db.PluginPools.AsNoTracking().SingleAsync(pool => pool.Id == "garage")).TokenHash;

        await Sut().RotateTokenAsync(actor, "garage").WaitAsync(HangGuard);

        var row = await db.PluginPools.AsNoTracking().SingleAsync(pool => pool.Id == "garage");
        var newHash = PoolTokens.Hash(tokens.Unprotect("garage", row.ProtectedToken!));
        (await db.PluginPools.AsNoTracking().Where(pool => pool.TokenHash == oldHash).Select(pool => pool.Id).ToListAsync())
            .Should().BeEmpty("the old token resolves no pool");
        (await db.PluginPools.AsNoTracking().Where(pool => pool.TokenHash == newHash).Select(pool => pool.Id).ToListAsync())
            .Should().Equal("garage");
    }

    [Fact]
    public async Task Deleting_an_unknown_pool_is_refused_with_its_code_and_text()
    {
        var refused = await RefusedAsync(() => Sut().DeleteAsync(actor, PoolIds.Default));

        refused.Code.Should().Be(PoolRequestRefusals.PoolUnknownCode);
        refused.Message.Should().Be("The pool 'default' does not exist.");
        sessions.Closes.Should().BeEmpty();
    }

    [Fact]
    public async Task A_pool_named_default_has_a_token_to_rotate_and_a_row_to_delete()
    {
        await AddDefaultRowAsync();

        await Sut().RotateTokenAsync(actor, PoolIds.Default).WaitAsync(HangGuard);
        var rotated = (await db.PluginPools.AsNoTracking().SingleAsync(pool => pool.Id == PoolIds.Default)).TokenHash;
        await Sut().RotateTokenAsync(actor, PoolIds.Default).WaitAsync(HangGuard);
        var rotatedAgain = (await db.PluginPools.AsNoTracking().SingleAsync(pool => pool.Id == PoolIds.Default)).TokenHash;
        await Sut().DeleteAsync(actor, PoolIds.Default).WaitAsync(HangGuard);

        (rotated == rotatedAgain).Should().BeFalse();
        await AssertNoPoolRowAsync(PoolIds.Default);
    }

    [Fact]
    public async Task Delete_names_the_assigned_types()
    {
        foreach (var id in new[] { "type-b", "type-a", "type-k", "type-c", "type-d", "type-e", "type-f", "type-g", "type-h", "type-i", "type-j", "type-l" })
        {
            db.PluginPoolAssignments.Add(new PluginPoolAssignment(id, "edge", Now));
            db.PluginInstallations.Add(new PluginInstallation(Guid.NewGuid(), id, "1.0.0", actor, Now));
        }

        await db.SaveChangesAsync();

        var refused = await RefusedAsync(() => Sut().DeleteAsync(actor, "edge"));

        refused.Code.Should().Be(PoolRequestRefusals.PoolHasTypesCode);
        refused.Message.Should().Be(
            "The pool 'edge' still holds the installed plugin types type-a, type-b, type-c, type-d, type-e, type-f, type-g, type-h, type-i, type-j and 2 more. Move them to another pool in Settings > Plugins > Pools, or uninstall them, before deleting it.");
        (await db.PluginPools.CountAsync(pool => pool.Id == "edge")).Should().Be(1);
        await applications.DidNotReceiveWithAnyArgs().RemovePluginPoolAsync(default, default, null!, default);
        sessions.Closes.Should().BeEmpty();
        (await db.AuditEntries.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Delete_refuses_a_pool_that_holds_a_bundled_type_that_declares_parts_and_no_factory()
    {
        registry.MarkInstanceless(PartsTypeId, "1.0.0");
        partsPlacement.Declaring(PartsTypeId, "1.0.0");
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(PartsTypeId, "edge", Now));
        await db.SaveChangesAsync();

        var refused = await RefusedAsync(() => Sut().DeleteAsync(actor, "edge"));

        refused.Code.Should().Be(PoolRequestRefusals.PoolHasTypesCode);
        refused.Message.Should().Contain(PartsTypeId);
        (await db.PluginPools.CountAsync(pool => pool.Id == "edge")).Should().Be(1);
        (await db.PluginPoolAssignments.CountAsync()).Should().Be(1);
        sessions.Closes.Should().BeEmpty();
    }

    [Fact]
    public async Task Delete_still_clears_the_row_of_a_type_that_is_neither_installed_nor_loaded()
    {
        db.PluginPoolAssignments.Add(new PluginPoolAssignment("acme-gone", "edge", Now));
        await db.SaveChangesAsync();

        await Sut().DeleteAsync(actor, "edge").WaitAsync(HangGuard);

        await AssertNoPoolRowAsync("edge");
        (await db.PluginPoolAssignments.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Delete_removes_the_pool_s_application_then_the_row_and_closes_the_session()
    {
        var rowPresentAtRemoval = false;
        applications.RemovePluginPoolAsync(actor, EdgeApplication, Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                rowPresentAtRemoval = await db.PluginPools.AsNoTracking().AnyAsync(pool => pool.Id == "edge");
                await call.ArgAt<Func<CancellationToken, Task>>(2)(CancellationToken.None);
                return true;
            });

        await Sut().DeleteAsync(actor, "edge").WaitAsync(HangGuard);

        rowPresentAtRemoval.Should().BeTrue("the application is removed before the row");
        await applications.Received(1).RemovePluginPoolAsync(
            actor, EdgeApplication, Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>());
        await AssertNoPoolRowAsync("edge");
        var close = sessions.Closes.Should().ContainSingle().Which;
        close.PoolId.Should().Be("edge");
        close.Reason.Should().Be(PluginPoolService.DeletedCloseReason);
        close.RowPresentAtClose.Should().BeFalse("the deletion was saved before the session was closed");
        var entry = await db.AuditEntries.AsNoTracking().SingleAsync();
        entry.EventType.Should().Be(PluginPoolService.DeletedAuditEvent);
        entry.MetadataJson.Should().Contain("edge");
    }

    [Fact]
    public async Task A_delete_whose_application_removal_is_refused_keeps_the_row()
    {
        applications.RemovePluginPoolAsync(actor, EdgeApplication, Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<bool>(new ApplicationRefusedException(ApplicationRefusedException.Busy, "Remove it again.")));

        var act = () => Sut().DeleteAsync(actor, "edge").WaitAsync(HangGuard);

        (await act.Should().ThrowAsync<ApplicationRefusedException>()).Which.Code.Should().Be(ApplicationRefusedException.Busy);
        (await db.PluginPools.CountAsync(pool => pool.Id == "edge")).Should().Be(1);
        sessions.Closes.Should().BeEmpty();
    }

    [Fact]
    public async Task A_pool_that_Reeve_did_not_deploy_is_deleted_without_an_application_to_remove()
    {
        db.PluginPools.Add(new PluginPool("old", "Old", "old-hash", Now));
        await db.SaveChangesAsync();

        await Sut().DeleteAsync(actor, "old").WaitAsync(HangGuard);

        await AssertNoPoolRowAsync("old");
        await applications.DidNotReceiveWithAnyArgs().RemovePluginPoolAsync(default, default, null!, default);
    }

    [Fact]
    public async Task List_answers_the_rows_in_id_order_and_the_presence_of_each_pool()
    {
        db.PluginPools.Add(new PluginPool("alpha", "Alpha", "hash", Now));
        db.PluginPools.Add(new PluginPool("zeta", "Zeta", "hash", Now));
        await db.SaveChangesAsync();
        var edge = PublishPool("edge");
        PublishPool("zeta");
        time.Advance(TimeSpan.FromMinutes(5));
        publications[^1].Dispose();
        var lostAt = time.GetUtcNow();

        var list = await Sut().ListAsync(actor).WaitAsync(HangGuard);

        list.Select(view => view.Id).Should().Equal("alpha", "edge", "zeta");
        list[0].Should().Match<PluginPoolView>(view =>
            view.Name == "Alpha" && !view.Connected && view.Since == null && view.ReplicaId == null && view.Build == null);
        list[1].Should().Match<PluginPoolView>(view =>
            view.Name == "Edge" && view.Connected && view.Since != null
            && view.ReplicaId == edge.ReplicaId.Value && view.Build == PoolBuild.Current);
        list[2].Should().Match<PluginPoolView>(view =>
            view.Name == "Zeta" && !view.Connected && view.Since == lostAt && view.ReplicaId == null && view.Build == null);
    }

    private static PoolHost Host(string poolId, string replicaId, Guid poolReplica, DateTimeOffset since, params Guid[] instances) =>
        new(poolId, replicaId, Guid.NewGuid(), poolReplica, since, "9.9.9", [.. instances.Select(id => new HostedInstanceStatus(id, 1))]);

    [Fact]
    public async Task A_pool_this_replica_hosts_names_this_replica_as_its_host_on_a_clustered_host()
    {
        coordination.IsClustered.Returns(true);
        PublishPool("edge");
        hostTable.ReadAsync(Arg.Any<CancellationToken>()).Returns(PoolHosts.Of([]));

        var list = await Sut().ListAsync(actor).WaitAsync(HangGuard);

        list.Single(view => view.Id == "edge").HostReplicaId.Should().Be("reeve-0");
    }

    [Fact]
    public async Task A_pool_another_replica_hosts_answers_the_host_table_and_runs_its_instances_there_on_a_clustered_host()
    {
        coordination.IsClustered.Returns(true);
        var poolReplica = Guid.NewGuid();
        var since = Now.AddMinutes(-7);
        var instanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(instanceId, TypeId, "Hall", true, Now));
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(TypeId, "edge", Now));
        await db.SaveChangesAsync();
        hostTable.ReadAsync(Arg.Any<CancellationToken>()).Returns(PoolHosts.Of([Host("edge", "reeve-1", poolReplica, since, instanceId)]));

        var list = await Sut().ListAsync(actor).WaitAsync(HangGuard);

        var edge = list.Single(view => view.Id == "edge");
        edge.Should().Match<PluginPoolView>(view =>
            view.Connected && view.Since == since && view.ReplicaId == poolReplica && view.Build == "9.9.9" && view.HostReplicaId == "reeve-1");
        edge.Types.Single().Instances.Single().RunningPoolId.Should().Be("edge");
    }

    [Fact]
    public async Task A_pool_no_replica_hosts_has_no_host_and_is_not_connected_on_a_clustered_host()
    {
        coordination.IsClustered.Returns(true);
        hostTable.ReadAsync(Arg.Any<CancellationToken>()).Returns(PoolHosts.Of([]));

        var edge = (await Sut().ListAsync(actor).WaitAsync(HangGuard)).Single(view => view.Id == "edge");

        edge.Should().Match<PluginPoolView>(view => !view.Connected && view.HostReplicaId == null && view.ReplicaId == null && view.Build == null);
    }

    [Fact]
    public async Task A_host_table_that_cannot_be_read_shows_the_local_view_on_a_clustered_host()
    {
        coordination.IsClustered.Returns(true);
        PublishPool("edge");
        hostTable.ReadAsync(Arg.Any<CancellationToken>()).Returns(PoolHosts.NotKnown);

        var edge = (await Sut().ListAsync(actor).WaitAsync(HangGuard)).Single(view => view.Id == "edge");

        edge.Should().Match<PluginPoolView>(view => view.Connected && view.HostReplicaId == "reeve-0");
    }

    [Fact]
    public async Task A_host_table_that_cannot_be_read_refuses_the_list_when_a_pool_that_connects_is_not_held_here()
    {
        coordination.IsClustered.Returns(true);
        hostTable.ReadAsync(Arg.Any<CancellationToken>()).Returns(PoolHosts.NotKnown);

        var thrown = await ((Func<Task>)(() => Sut().ListAsync(actor).WaitAsync(HangGuard))).Should().ThrowAsync<PluginPoolRefusedException>();

        thrown.Which.Code.Should().Be(PoolRequestRefusals.PoolHostsUnreadableCode);
        thrown.Which.Message.Should().Contain("cannot be read");
    }

    [Fact]
    public async Task An_unclustered_host_names_no_host_and_reads_no_host_table()
    {
        PublishPool("edge");

        var edge = (await Sut().ListAsync(actor).WaitAsync(HangGuard)).Single(view => view.Id == "edge");

        edge.Connected.Should().BeTrue();
        edge.HostReplicaId.Should().BeNull();
        await hostTable.DidNotReceiveWithAnyArgs().ReadAsync(default);
    }

    [Fact]
    public async Task List_answers_a_pool_named_default_like_any_other_pool()
    {
        await AddDefaultRowAsync();
        var home = PublishPool(PoolIds.Default);

        var list = await Sut().ListAsync(actor).WaitAsync(HangGuard);

        list.Select(view => view.Id).Should().Equal(PoolIds.Default, "edge");
        list[0].Should().Match<PluginPoolView>(view =>
            view.Name == "Default" && view.Connected && view.ReplicaId == home.ReplicaId.Value);
    }

    [Fact]
    public async Task The_list_answers_the_types_placed_in_each_pool_and_the_types_without_a_row_apart()
    {
        const string SecondTypeId = "acme-second";
        var secondRegistry = RegistryWith(SecondTypeId);
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(SecondTypeId, "edge", Now));
        var older = Guid.Parse("00000000-0000-4000-8000-000000000001");
        var newer = Guid.Parse("00000000-0000-4000-8000-000000000002");
        db.PluginInstances.Add(new PluginInstance(newer, TypeId, "Hall", true, Now));
        db.PluginInstances.Add(new PluginInstance(Guid.NewGuid(), TypeId, "Attic", false, Now));
        db.PluginInstances.Add(new PluginInstance(older, TypeId, "Hall", true, Now));
        db.PluginInstances.Add(new PluginInstance(Guid.NewGuid(), SecondTypeId, "Shed", true, Now));
        await db.SaveChangesAsync();

        var list = await Sut(registryOverride: secondRegistry).ListAsync(actor).WaitAsync(HangGuard);
        var unplaced = await Sut(registryOverride: secondRegistry).ListUnplacedAsync(actor).WaitAsync(HangGuard);

        list.Select(view => view.Id).Should().Equal("edge");
        var moved = list[0].Types.Should().ContainSingle().Subject;
        moved.PluginTypeId.Should().Be(SecondTypeId);
        moved.Instances.Should().ContainSingle().Which.Name.Should().Be("Shed");
        var held = unplaced.Should().ContainSingle().Subject;
        held.PluginTypeId.Should().Be(TypeId);
        held.DisplayName.Should().Be("Fixture");
        held.Instances.Select(instance => instance.Name).Should().Equal("Attic", "Hall", "Hall");
        held.Instances.Select(instance => instance.InstanceId).Skip(1).Should().Equal(older, newer);
        held.Instances.Select(instance => instance.Enabled).Should().Equal(false, true, true);
    }

    [Fact]
    public async Task A_type_that_declares_parts_and_no_factory_is_listed_as_unplaced_until_it_has_a_row_and_then_under_its_pool()
    {
        const string PartsOnly = "acme-parts";
        registry.MarkInstanceless(PartsOnly, "1.0.0");
        partsPlacement.Declaring(PartsOnly, "1.0.0");
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(TypeId, "edge", Now));
        await db.SaveChangesAsync();

        var before = await Sut().ListUnplacedAsync(actor).WaitAsync(HangGuard);
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(PartsOnly, "edge", Now));
        await db.SaveChangesAsync();
        var after = await Sut().ListUnplacedAsync(actor).WaitAsync(HangGuard);
        var placed = await Sut().ListAsync(actor).WaitAsync(HangGuard);

        before.Select(type => type.PluginTypeId).Should().Equal(PartsOnly);
        before.Single().Instances.Should().BeEmpty();
        after.Should().BeEmpty();
        placed.Single().Types.Select(type => type.PluginTypeId).Should().BeEquivalentTo([TypeId, PartsOnly]);
    }

    [Fact]
    public async Task A_type_that_declares_parts_and_no_factory_is_assigned_verified_in_the_pool_and_written_as_a_row()
    {
        const string PartsOnly = "acme-parts";
        registry.MarkInstanceless(PartsOnly, "1.0.0");
        partsPlacement.Declaring(PartsOnly, "1.0.0");
        var edge = PublishPool("edge");

        await AssignAsync("edge", pluginTypeId: PartsOnly);

        (await db.PluginPoolAssignments.AsNoTracking().SingleAsync()).Should().Match<PluginPoolAssignment>(
            row => row.PluginTypeId == PartsOnly && row.PoolId == "edge");
        partsPlacement.Verified.Should().Equal([("edge", PartsOnly)]);
        edge.PoolId.Should().Be("edge");
        (await db.AuditEntries.AsNoTracking().SingleAsync()).EventType.Should().Be(PluginPoolService.AssignedAuditEvent);
    }

    [Fact]
    public async Task A_type_that_declares_parts_and_no_factory_is_refused_for_network_egress_when_it_is_granted_and_the_section_is_missing()
    {
        await using var parts = await PartsOnlyWithOutboundGrantAsync(section: null);
        PublishPool("edge");

        var act = () => AssignAsync("edge", pluginTypeId: PartsTypeId);

        (await act.Should().ThrowAsync<PoolAssignmentRefusedException>()).Which.Code.Should().Be(PoolAssignmentRefusals.EgressProxyNotConfiguredCode);
        partsPlacement.Verified.Should().BeEmpty();
        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task A_type_that_declares_parts_and_no_factory_with_the_same_grant_is_assigned_when_the_section_is_set()
    {
        await using var parts = await PartsOnlyWithOutboundGrantAsync(Section);
        PublishPool("edge");

        await AssignAsync("edge", pluginTypeId: PartsTypeId);

        (await db.PluginPoolAssignments.AsNoTracking().SingleAsync()).PoolId.Should().Be("edge");
    }

    [Fact]
    public async Task A_type_that_declares_parts_and_no_factory_without_the_grant_is_assigned_without_the_section()
    {
        await using var parts = await PartsOnlyWithOutboundGrantAsync(section: null, granted: false);
        PublishPool("edge");

        await AssignAsync("edge", pluginTypeId: PartsTypeId);

        (await db.PluginPoolAssignments.AsNoTracking().SingleAsync()).PoolId.Should().Be("edge");
    }

    [Fact]
    public async Task A_type_that_declares_parts_and_no_factory_is_refused_when_the_installed_version_is_not_the_one_that_declares_them()
    {
        const string PartsOnly = "acme-parts";
        registry.MarkInstanceless(PartsOnly, "1.0.0");
        partsPlacement.Declaring(PartsOnly, "1.0.0");
        stateView.TryGet().Returns(new PluginTypeState(new Dictionary<string, PluginTypeEntry>
        {
            [PartsOnly] = new(PartsOnly, null, "2.0.0", null, null),
        }.ToFrozenDictionary()));
        PublishPool("edge");

        var act = () => AssignAsync("edge", pluginTypeId: PartsOnly);

        (await act.Should().ThrowAsync<PoolAssignmentRefusedException>()).Which.Code.Should().Be(PoolAssignmentRefusals.TypeNotOfferedCode);
        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task A_name_that_is_no_type_of_this_host_is_still_not_found_when_other_types_declare_parts()
    {
        registry.MarkInstanceless("acme-parts", "1.0.0");
        partsPlacement.Declaring("acme-parts", "1.0.0");
        PublishPool("edge");

        var act = () => AssignAsync("edge", pluginTypeId: "acme-nothing");

        await act.Should().ThrowAsync<PluginTypeNotFoundException>();
        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task A_default_change_whose_previous_default_is_deleted_meanwhile_names_the_deleted_pool_and_not_the_target()
    {
        db.PluginPools.Add(new PluginPool("far", "Far", "hash", Now));
        (await db.PluginPools.SingleAsync(pool => pool.Id == "edge")).MakeDefault();
        await db.SaveChangesAsync();
        var racing = RacingDeleteOf("edge");

        var refused = await RefusedAsync(() => Sut(context: racing).SetDefaultAsync(actor, "far"));

        refused.Code.Should().Be(PoolRequestRefusals.PoolUnknownCode);
        refused.Message.Should().Contain("'edge'").And.NotContain("'far'");
    }

    [Fact]
    public async Task A_type_this_host_does_not_offer_is_listed_under_its_pool_without_a_name()
    {
        db.PluginPoolAssignments.Add(new PluginPoolAssignment("acme-ghost", "edge", Now));
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(TypeId, "edge", Now));
        db.PluginInstances.Add(new PluginInstance(Guid.NewGuid(), TypeId, "Hall", true, Now));
        await db.SaveChangesAsync();
        stateView.TryGet().Returns(new PluginTypeState(new Dictionary<string, PluginTypeEntry>
        {
            [TypeId] = new(TypeId, null, null, null, Now),
        }.ToFrozenDictionary()));

        var list = await Sut().ListAsync(actor).WaitAsync(HangGuard);

        list[0].Types.Select(type => type.PluginTypeId).Should().Equal("acme-ghost", TypeId);
        list[0].Types.Should().OnlyContain(type => type.DisplayName == null && type.Instances.Count == 0);
    }

    [Fact]
    public async Task A_row_of_a_type_that_is_not_pooled_is_listed_under_its_pool_without_a_name()
    {
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(NativeTypeId, "edge", Now));
        db.PluginInstances.Add(new PluginInstance(Guid.NewGuid(), NativeTypeId, "Native", true, Now));
        await db.SaveChangesAsync();

        var list = await Sut().ListAsync(actor).WaitAsync(HangGuard);

        var listed = list[0].Types.Should().ContainSingle().Subject;
        listed.PluginTypeId.Should().Be(NativeTypeId);
        listed.DisplayName.Should().BeNull();
        listed.Instances.Should().BeEmpty();
    }

    [Fact]
    public async Task An_instance_is_listed_with_the_pool_it_runs_in_and_none_when_it_does_not_run()
    {
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(TypeId, "edge", Now));
        var stranded = Guid.Parse("00000000-0000-4000-8000-00000000000a");
        var settled = Guid.Parse("00000000-0000-4000-8000-00000000000b");
        var idle = Guid.Parse("00000000-0000-4000-8000-00000000000c");
        db.PluginInstances.Add(new PluginInstance(stranded, TypeId, "A stranded", true, Now));
        db.PluginInstances.Add(new PluginInstance(settled, TypeId, "B settled", true, Now));
        db.PluginInstances.Add(new PluginInstance(idle, TypeId, "C idle", false, Now));
        await db.SaveChangesAsync();
        placements.Running[stranded] = PoolIds.Default;
        placements.Running[settled] = "edge";
        placements.Refusals[(stranded, "edge")] = "the pool refused the type";
        placements.Refusals[(settled, "edge")] = "an old reason";
        placements.Refusals[(idle, "edge")] = "never shown";

        var list = await Sut().ListAsync(actor).WaitAsync(HangGuard);

        var instances = list[0].Types.Should().ContainSingle().Subject.Instances;
        instances.Select(instance => (instance.InstanceId, instance.RunningPoolId, instance.MoveRefusal)).Should().Equal(
            (stranded, PoolIds.Default, "the pool refused the type"),
            (settled, "edge", null),
            (idle, null, null));
    }

    [Fact]
    public async Task An_instance_in_another_pool_than_its_types_is_listed_with_the_reason()
    {
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(TypeId, "edge", Now));
        var stranded = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(stranded, TypeId, "Stranded", true, Now));
        await db.SaveChangesAsync();
        placements.Running[stranded] = PoolIds.Default;
        placements.Refusals[(stranded, "edge")] = "the pool refused the type";

        var list = await Sut().ListAsync(actor).WaitAsync(HangGuard);

        var instance = list[0].Types.Should().ContainSingle().Subject.Instances.Should().ContainSingle().Subject;
        instance.RunningPoolId.Should().Be(PoolIds.Default);
        instance.MoveRefusal.Should().Be("the pool refused the type");
    }

    [Fact]
    public async Task A_kept_reason_of_an_instance_the_database_no_longer_holds_is_not_listed()
    {
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(TypeId, "edge", Now));
        var kept = Guid.NewGuid();
        var gone = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(kept, TypeId, "Kept", true, Now));
        await db.SaveChangesAsync();
        placements.Running[kept] = PoolIds.Default;
        placements.Running[gone] = PoolIds.Default;
        placements.Refusals[(kept, "edge")] = "the pool refused the type";
        placements.Refusals[(gone, "edge")] = "the pool refused the type";

        var list = await Sut().ListAsync(actor).WaitAsync(HangGuard);

        list.SelectMany(pool => pool.Types).SelectMany(type => type.Instances).Select(instance => instance.InstanceId)
            .Should().Equal(kept);
    }

    [Fact]
    public async Task The_list_names_the_pool_a_request_just_assigned_before_the_state_follows()
    {
        PublishPool("edge");
        await AssignAsync("edge");

        var list = await Sut().ListAsync(actor).WaitAsync(HangGuard);

        list.Should().ContainSingle().Which.Types.Should().ContainSingle().Which.PluginTypeId.Should().Be(TypeId);
    }

    private PluginRegistry RegistryWith(string pooledTypeId)
    {
        var second = PooledFactories
            .FactoriesOver(directory, new PoolCalls(() => directory), new PooledBindings(), TimeProvider.System, verification: verification)
            .Create(pooledTypeId, "1.0.0", assemblyPath, PooledFactories.MinimalDeclaration);
        return new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase)
            {
                [TypeId] = registry.GetAll().OfType<PooledPluginFactory>().Single(),
                [pooledTypeId] = second,
            },
            new DiscoveryMatcherIndex([]));
    }

    private sealed class FakePlacements : IPoolPlacements
    {
        internal Dictionary<Guid, string> Running { get; } = [];

        internal Dictionary<(Guid InstanceId, string AssignedPoolId), string> Refusals { get; } = [];

        public IReadOnlyDictionary<Guid, string> RunningPools() => Running;

        public string? MoveRefusalOf(Guid instanceId, string assignedPoolId) => Refusals.GetValueOrDefault((instanceId, assignedPoolId));
    }

    [Fact]
    public async Task A_caller_without_the_permission_is_refused_before_anything_is_read()
    {
        authz.EnsurePermissionAsync(actor, PermissionCodes.IntegrationsManage, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new UnauthorizedAccessException("no")));
        var unusable = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase($"pool-request-{Guid.NewGuid():N}").Options);
        await unusable.DisposeAsync();
        var service = new PluginPoolService(unusable, authz, clock, registry, directory, stateView, DeploymentCapabilities.All, directory, sessions, coordination, placements, new PoolFailures(), identity, () => hostTable, () => new PoolHostRefusals(hostRule, () => hostTable, generations, processIdentity), () => NoAssignmentForward.Instance, new FixedPartsPlacement(), applications, tokens, workloads, workloadOperations, activeIntents);

        await ((Func<Task>)(() => DeployAsync(service, "garage", "Garage"))).Should().ThrowAsync<UnauthorizedAccessException>();
        await ((Func<Task>)(() => service.RotateTokenAsync(actor, "edge"))).Should().ThrowAsync<UnauthorizedAccessException>();
        await ((Func<Task>)(() => service.DeleteAsync(actor, "edge"))).Should().ThrowAsync<UnauthorizedAccessException>();
        await ((Func<Task>)(() => service.ListAsync(actor))).Should().ThrowAsync<UnauthorizedAccessException>();
        sessions.Closes.Should().BeEmpty();
    }

    [Fact]
    public async Task A_switched_off_capability_refuses_a_create_before_the_permission_is_asked_and_the_list_does_not_need_it()
    {
        var off = Sut(DeploymentCapabilities.Off(CapabilitySwitches.PluginInstall));

        await ((Func<Task>)(() => DeployAsync(off, "garage", "Garage"))).Should().ThrowAsync<CapabilitySwitchedOffException>();
        await authz.DidNotReceiveWithAnyArgs().EnsurePermissionAsync(default, default!, default);
        (await off.ListAsync(actor)).Should().HaveCount(1);
        await AssertNothingWrittenAsync();
        await AssertNoPoolRowAsync("garage");
    }

    [Fact]
    public async Task A_switched_off_capability_still_lets_a_pool_token_be_rotated_with_the_permission_asked()
    {
        sessions.WatchedHash = "hash";
        var off = Sut(DeploymentCapabilities.Off(CapabilitySwitches.PluginInstall));

        await off.RotateTokenAsync(actor, "edge").WaitAsync(HangGuard);

        (await db.PluginPools.AsNoTracking().SingleAsync(pool => pool.Id == "edge")).TokenHash.Should().NotBe("hash");
        sessions.Closes.Should().ContainSingle().Which.Reason.Should().Be(PluginPoolService.TokenRotatedCloseReason);
        await authz.Received(1).EnsurePermissionAsync(actor, PermissionCodes.IntegrationsManage, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_switched_off_capability_still_lets_a_pool_be_deleted_with_the_permission_asked()
    {
        var off = Sut(DeploymentCapabilities.Off(CapabilitySwitches.PluginInstall));

        await off.DeleteAsync(actor, "edge").WaitAsync(HangGuard);

        await AssertNoPoolRowAsync("edge");
        sessions.Closes.Should().ContainSingle().Which.Reason.Should().Be(PluginPoolService.DeletedCloseReason);
        await authz.Received(1).EnsurePermissionAsync(actor, PermissionCodes.IntegrationsManage, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_switched_off_capability_still_refuses_a_rotation_without_the_permission()
    {
        authz.EnsurePermissionAsync(actor, PermissionCodes.IntegrationsManage, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new UnauthorizedAccessException("no")));
        var off = Sut(DeploymentCapabilities.Off(CapabilitySwitches.PluginInstall));

        await ((Func<Task>)(() => off.RotateTokenAsync(actor, "edge"))).Should().ThrowAsync<UnauthorizedAccessException>();
        await ((Func<Task>)(() => off.DeleteAsync(actor, "edge"))).Should().ThrowAsync<UnauthorizedAccessException>();
        sessions.Closes.Should().BeEmpty();
        await AssertNothingWrittenAsync();
    }

    private ReeveDbContext RacingDeleteOf(string poolId) =>
        RacingContext(async rival =>
        {
            rival.PluginPools.Remove(await rival.PluginPools.SingleAsync(pool => pool.Id == poolId));
            await rival.SaveChangesAsync();
        });

    private ReeveDbContext RacingContext(Func<ReeveDbContext, Task> rival) =>
        new(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(databaseName, databaseRoot)
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .AddInterceptors(new RivalBeforeFirstSave(databaseName, databaseRoot, rival))
            .Options);

    private sealed class RivalBeforeFirstSave(string databaseName, Microsoft.EntityFrameworkCore.Storage.InMemoryDatabaseRoot root, Func<ReeveDbContext, Task> rival) : SaveChangesInterceptor
    {
        private int fired;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref fired, 1) == 0)
            {
                await using var other = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
                    .UseInMemoryDatabase(databaseName, root).Options);
                await rival(other);
            }

            return result;
        }
    }

    private static async Task<PluginPoolRefusedException> RefusedAsync(Func<Task> request) =>
        (await request.Should().ThrowAsync<PluginPoolRefusedException>()).Which;

    private async Task AssertNoPoolRowAsync(string poolId) =>
        (await db.PluginPools.CountAsync(pool => pool.Id == poolId)).Should().Be(0, "no row of that pool is stored");

    private sealed class RecordingSessions(ReeveDbContext db, PluginPoolsOptions pools) : IExternalPoolSessions
    {
        internal sealed record Close(string PoolId, string Reason, bool RowPresentAtClose, bool HashDifferedAtClose);

        internal string? WatchedHash { get; set; }

        internal List<Close> Closes { get; } = [];

        internal HashSet<string> InGrace { get; } = [];

        public TimeSpan Grace => pools.SessionGrace();

        public bool IsInGrace(string poolId) => InGrace.Contains(poolId);

        public long CloseStamp(string poolId) => 0;

        public Task AcceptAsync(string poolId, string? tokenHash, long closeStamp, Stream socket, CancellationToken aborted, Func<CancellationToken, Task<string?>>? currentTokenHash, Func<Task>? handshakeAccepted = null) =>
            throw new NotSupportedException();

        public Task CloseRevokedAsync(IReadOnlyDictionary<string, string> tokenHashes, CancellationToken superseded) =>
            throw new NotSupportedException();

        public async Task<bool> CloseAsync(string poolId, string reason)
        {
            var row = await db.PluginPools.AsNoTracking().SingleOrDefaultAsync(pool => pool.Id == poolId);
            Closes.Add(new Close(poolId, reason, row is not null, row is not null && row.TokenHash != WatchedHash));
            return true;
        }

        public bool TryTakeCloseReason(PoolReplicaId replicaId, [NotNullWhen(true)] out string? reason)
        {
            reason = null;
            return false;
        }
    }

    [Fact]
    public async Task Setting_the_default_of_an_unknown_pool_is_refused_as_unknown()
    {
        var setRefused = await RefusedAsync(() => Sut().SetDefaultAsync(actor, "nowhere"));
        var clearRefused = await RefusedAsync(() => Sut().ClearDefaultAsync(actor, "nowhere"));

        setRefused.Code.Should().Be(PoolRequestRefusals.PoolUnknownCode);
        clearRefused.Code.Should().Be(PoolRequestRefusals.PoolUnknownCode);
    }

    [Fact]
    public async Task Clearing_the_default_clears_the_flag_and_audits_it_and_clearing_a_pool_that_is_not_the_default_writes_nothing()
    {
        (await db.PluginPools.SingleAsync()).MakeDefault();
        await db.SaveChangesAsync();
        db.PluginPools.Add(new PluginPool("far", "Far", "hash", Now));
        await db.SaveChangesAsync();

        await Sut().ClearDefaultAsync(actor, "far").WaitAsync(HangGuard);
        (await db.AuditEntries.CountAsync()).Should().Be(0);
        await Sut().ClearDefaultAsync(actor, "edge").WaitAsync(HangGuard);

        (await db.PluginPools.AsNoTracking().AnyAsync(pool => pool.IsDefault)).Should().BeFalse();
        var entry = await db.AuditEntries.AsNoTracking().SingleAsync();
        entry.EventType.Should().Be(PluginPoolService.DefaultClearedAuditEvent);
        entry.MetadataJson.Should().Contain("edge");
    }

    [Fact]
    public async Task Deleting_the_default_pool_is_allowed_leaves_no_default_and_audits_that_it_was_the_default()
    {
        (await db.PluginPools.SingleAsync()).MakeDefault();
        await db.SaveChangesAsync();

        await Sut().DeleteAsync(actor, "edge").WaitAsync(HangGuard);

        (await db.PluginPools.CountAsync()).Should().Be(0);
        (await db.AuditEntries.AsNoTracking().SingleAsync()).MetadataJson.Should().Contain("\"wasDefault\":true");
    }

    [Fact]
    public async Task A_row_of_a_type_that_is_not_installed_goes_with_the_pool_and_is_audited_as_unassigned()
    {
        db.PluginPoolAssignments.Add(new PluginPoolAssignment("acme-gone", "edge", Now));
        await db.SaveChangesAsync();

        await Sut().DeleteAsync(actor, "edge").WaitAsync(HangGuard);

        (await db.PluginPoolAssignments.CountAsync()).Should().Be(0);
        var unassigned = await db.AuditEntries.AsNoTracking().SingleAsync(entry => entry.EventType == PluginPoolService.AssignedAuditEvent);
        unassigned.MetadataJson.Should().Contain("acme-gone").And.Contain("\"toPoolId\":null");
    }

    private static readonly PoolEgressProxyOptions Section =
        new() { ListenAddress = "127.0.0.1", Port = 0, AdvertisedHost = "egress.pools.test" };

    private static readonly PluginDeclaration EgressDeclaration = new(
        PluginDeclarationSchema.Current,
        new PluginFactoryDescriptor("Fixture", "A fixture", PluginCategory.InputOutput, [], [], [PluginPermissions.HttpOutbound], [], [], true),
        new PluginPartsDescriptor([], [], []));

    private const string PartsTypeId = "acme-parts";

    private async Task<PooledEgressParts> PartsOnlyWithOutboundGrantAsync(PoolEgressProxyOptions? section, bool granted = true)
    {
        registry.MarkInstanceless(PartsTypeId, "1.0.0");
        var installation = new PluginInstallation(Guid.NewGuid(), PartsTypeId, "1.0.0", actor, Now);
        installation.SetArtifactSnapshot(
            null,
            """{"pluginTypeId":"acme-parts","version":"1.0.0","displayName":"Parts","dllAssetName":"Parts.dll","sha256":"0000000000000000000000000000000000000000000000000000000000000000","permissions":["http.outbound"],"hosts":["api.example.com"]}""");
        db.PluginInstallations.Add(installation);
        await db.SaveChangesAsync();
        var scopes = new ServiceCollection()
            .AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(databaseName, databaseRoot))
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();
        var parts = await PooledEgressParts.StartAsync(
            section, new FixedGrantStore(granted ? [PluginPermissions.HttpOutbound] : []), scopes);
        partsPlacement.Declaring(PartsTypeId, "1.0.0").WithEgress(parts.Access);
        return parts;
    }

    private PluginPoolService EgressService(PooledEgressParts parts)
    {
        var factories = PooledFactories.FactoriesOver(
            directory, new PoolCalls(() => directory), new PooledBindings(), TimeProvider.System, verification: verification, egress: parts.Access);
        var types = new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase)
        {
            [EgressTypeId] = factories.Create(EgressTypeId, "1.0.0", assemblyPath, EgressDeclaration),
            [PlainTypeId] = factories.Create(PlainTypeId, "1.0.0", assemblyPath, PooledFactories.MinimalDeclaration),
        };
        return Sut(registryOverride: new PluginRegistry(types, new DiscoveryMatcherIndex([])));
    }

    private PluginRegistry RegistryAtVersionOne() =>
        new(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase)
            {
                [TypeId] = registry.GetAll().OfType<PooledPluginFactory>().Single(),
            },
            new DiscoveryMatcherIndex([]),
            versions: new Dictionary<string, string?> { [TypeId] = "1.0.0" });

    private void InstalledAt(string version) =>
        stateView.TryGet().Returns(new PluginTypeState(new Dictionary<string, PluginTypeEntry>
        {
            [TypeId] = new(TypeId, null, version, null, null),
        }.ToFrozenDictionary()));

    private PluginPoolService Sut(IDeploymentCapabilities? capabilities = null, PluginRegistry? registryOverride = null, ReeveDbContext? context = null) =>
        new(context ?? db, authz, clock, registryOverride ?? registry, directory, stateView, capabilities ?? DeploymentCapabilities.All, directory, sessions, coordination, placements, new PoolFailures(), identity, () => hostTable, () => new PoolHostRefusals(hostRule, () => hostTable, generations, processIdentity), () => new PoolAssignmentForward(hostRule, () => hostTable, processIdentity, () => typeForward), partsPlacement, applications, tokens, workloads, workloadOperations, activeIntents);

    private (PluginPoolService Service, IPoolCaller Caller) ServiceOverARefusingEdgePool()
    {
        var caller = Substitute.For<IPoolCaller>();
        var edge = new PoolReplica("edge", PoolReplicaId.New(), Environment.ProcessId, caller, CancellationToken.None);
        publications.Add(directory.Publish(edge, _ => { }, CancellationToken.None));
        caller.CallAsync(
                LifecycleTargets.Describe,
                Arg.Any<DescribeTypeRequest>(),
                Arg.Any<JsonTypeInfo<DescribeTypeRequest>>(),
                Arg.Any<JsonTypeInfo<PluginTypeDescriptor>>(),
                Arg.Any<PoolCallOptions>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromException<PluginTypeDescriptor>(new PoolCallException(PluginCallCodes.TypeNotFound, "The assembly exports no such type.")));
        var real = new PooledTypeVerification(
            time, new PoolCalls(() => directory), InertFileOffers.Instance, () => TestPluginRuntimeRecords.Create(),
            auditServices.GetRequiredService<IServiceScopeFactory>(), NullLogger<PooledTypeVerification>.Instance);
        var pooled = PooledFactories
            .FactoriesOver(directory, new PoolCalls(() => directory), new PooledBindings(), TimeProvider.System, verification: real)
            .Create(TypeId, "1.0.0", assemblyPath, PooledFactories.MinimalDeclaration);
        var realRegistry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase) { [TypeId] = pooled },
            new DiscoveryMatcherIndex([]));
        return (Sut(registryOverride: realRegistry), caller);
    }

    private void HostsAre(params PoolHost[] hosts) => hostTable.ReadAsync(Arg.Any<CancellationToken>()).Returns(PoolHosts.Of(hosts));

    private void ForwardedAssignmentAt(string hostReplicaId)
    {
        coordination.IsClustered.Returns(true);
        hostRule.HostedElsewhere("edge");
        HostsAre(new PoolHost("edge", hostReplicaId, Guid.NewGuid(), Guid.NewGuid(), Now, "9.9.9", []));
    }

    private void ForwardAnswers(JsonElement answer) =>
        typeForward.ForwardAsync(default!, default!, default, default, default, default, default).ReturnsForAnyArgs(Task.FromResult(answer));

    private void ForwardFails(Exception exception) =>
        typeForward.ForwardAsync(default!, default!, default, default, default, default, default).ReturnsForAnyArgs(Task.FromException<JsonElement>(exception));

    private async Task AssertUnconfirmedAsync()
    {
        var refused = (await ((Func<Task>)(() => AssignAsync("edge"))).Should().ThrowAsync<PoolAssignmentRefusedException>()).Which;

        refused.Code.Should().Be(PoolAssignmentRefusals.AssignmentUnconfirmedCode);
        refused.Message.Should().Be(
            $"The assignment of the plugin type '{TypeId}' to the pool 'edge' by replica 'reeve-1', which hosts the pool, was not confirmed. It may have been assigned; read the pool list before you try again.");
        await AssertNothingWrittenAsync();
    }

    private ForwardedPoolAssignment HostOperation(PluginPoolService service)
    {
        var provider = new ServiceCollection().AddScoped(_ => service).BuildServiceProvider();
        publications.Add(provider);
        return new ForwardedPoolAssignment(provider.GetRequiredService<IServiceScopeFactory>());
    }

    private static PoolTypeForwardRequest ForwardedAssignment(string poolId, Guid forwardedActor, CapabilityCaller caller, string pluginTypeId = TypeId) =>
        new(
            PoolBuild.Current, poolId, Guid.NewGuid(), pluginTypeId, PoolTypeForwardOperations.PoolAssign,
            PoolTypeForwardWire.WriteAssignRequest(new PoolTypeAssignRequest(forwardedActor, caller)), 30_000);

    private Task AssignAsync(string poolId, PluginPoolService? service = null, string pluginTypeId = TypeId) =>
        (service ?? Sut()).AssignAsync(actor, pluginTypeId, poolId).WaitAsync(HangGuard);

    private async Task AddDefaultRowAsync()
    {
        db.PluginPools.Add(PluginPool.ForApplication(PoolIds.Default, "Default", "hash", "protected-default", Guid.NewGuid(), Now));
        await db.SaveChangesAsync();
    }

    private static readonly IReadOnlyDictionary<string, string?> DeployParameters =
        new Dictionary<string, string?> { ["security.runAsUser"] = "1654" };

    private Task<PluginPoolView> DeployAsync(PluginPoolService service, string? poolId, string? name, int? requiredProcesses = null) =>
        service.DeployAsync(
            actor,
            new PluginPoolDeployRequest
            {
                Id = poolId,
                Name = name,
                RequiredProcesses = requiredProcesses,
                Parameters = DeployParameters,
                RequirementsFingerprint = "fingerprint",
            });

    private PoolReplica PublishPool(string poolId)
    {
        var replica = new PoolReplica(poolId, PoolReplicaId.New(), Environment.ProcessId, Substitute.For<IPoolCaller>(), CancellationToken.None);
        publications.Add(directory.Publish(replica, _ => { }, CancellationToken.None));
        return replica;
    }

    private async Task AssertNothingWrittenAsync()
    {
        (await db.PluginPoolAssignments.CountAsync()).Should().Be(0, "a refusal is thrown before the assignment is written");
        (await db.AuditEntries.CountAsync()).Should().Be(0, "a refusal writes no audit entry");
    }
}
