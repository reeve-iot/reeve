using System.Collections.Frozen;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PluginPoolServiceTests : IDisposable
{
    private const string TypeId = "acme-pooled";
    private const string NativeTypeId = "acme-native";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    private readonly ReeveDbContext db;
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly ISystemClock clock = Substitute.For<ISystemClock>();
    private readonly IConfigView<PluginTypeState> stateView = Substitute.For<IConfigView<PluginTypeState>>();
    private readonly IPooledTypeVerification verification = Substitute.For<IPooledTypeVerification>();
    private readonly PoolReplicaDirectory directory = new(NullLogger<PoolReplicaDirectory>.Instance, TimeProvider.System);
    private readonly List<IDisposable> publications = [];
    private readonly string assemblyPath = Path.GetTempFileName();
    private readonly Guid actor = Guid.NewGuid();
    private readonly PluginRegistry registry;

    public PluginPoolServiceTests()
    {
        db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase($"pool-assign-{Guid.NewGuid():N}").Options);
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
        db.PluginPools.Add(new PluginPool("edge", "Edge", "hash", Now));
        db.SaveChanges();
    }

    public void Dispose()
    {
        foreach (var publication in publications)
        {
            publication.Dispose();
        }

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
        refused.Message.Should().Contain(problem);
        await verification.Received(1).EnsureAsync(edge, Arg.Any<PooledTypeSource>(), Arg.Any<CancellationToken>());
        (await db.PluginPoolAssignments.AsNoTracking().SingleAsync()).PoolId.Should().Be("far");
        (await db.AuditEntries.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_target_that_is_not_running_when_asked_is_refused_as_not_answering()
    {
        var edge = PublishPool("edge");
        verification.EnsureAsync(edge, Arg.Any<PooledTypeSource>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(PooledCallFailures.PoolNotRunningForVerification(TypeId, "edge", "the pool process ended")));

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
            .Returns(Task.FromException(PooledCallFailures.DescribeOverran(TypeId, "edge", PooledTypeVerification.DescribeBudget)));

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
            .Returns(Task.FromException(PooledCallFailures.PoolNotRunningForVerification(TypeId, "edge", "the pool process ended")));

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

        var failure = (await act.Should().ThrowAsync<PooledPluginCallException>()).Which;
        failure.Code.Should().Be(PluginCallCodes.AssemblyNotLoadable);
        failure.Message.Should().Contain(Path.GetFileName(assemblyPath));
        await verification.DidNotReceiveWithAnyArgs().EnsureAsync(default!, default!, default);
        await AssertNothingWrittenAsync();
    }

    [Theory]
    [InlineData("Edge")]
    [InlineData("has space")]
    [InlineData("")]
    [InlineData("has_underscore")]
    public async Task A_pool_id_of_the_wrong_shape_is_refused_as_unknown_before_the_database_is_asked(string poolId)
    {
        var unusable = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase($"pool-assign-{Guid.NewGuid():N}").Options);
        await unusable.DisposeAsync();
        var service = new PluginPoolService(unusable, authz, clock, registry, directory, stateView, DeploymentCapabilities.All);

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
    public async Task Assigning_the_default_pool_to_a_type_with_no_row_writes_nothing_and_verifies_nothing()
    {
        await AssignAsync(PoolIds.Default);

        await verification.DidNotReceiveWithAnyArgs().EnsureAsync(default!, default!, default);
        await AssertNothingWrittenAsync();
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
        entry.MetadataJson.Should().Contain(TypeId).And.Contain("edge").And.Contain(PoolIds.Default);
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
    public async Task Assigning_back_to_the_default_pool_removes_the_row_after_the_default_pool_verified_the_type()
    {
        var home = PublishPool(PoolIds.Default);
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(TypeId, "edge", Now.AddDays(-1)));
        await db.SaveChangesAsync();

        await AssignAsync(PoolIds.Default);

        await verification.Received(1).EnsureAsync(home, Arg.Any<PooledTypeSource>(), Arg.Any<CancellationToken>());
        (await db.PluginPoolAssignments.CountAsync()).Should().Be(0);
        (await db.AuditEntries.AsNoTracking().SingleAsync()).EventType.Should().Be(PluginPoolService.AssignedAuditEvent);
    }

    private PluginPoolService Sut(IDeploymentCapabilities? capabilities = null) =>
        new(db, authz, clock, registry, directory, stateView, capabilities ?? DeploymentCapabilities.All);

    private Task AssignAsync(string poolId, PluginPoolService? service = null, string pluginTypeId = TypeId) =>
        (service ?? Sut()).AssignAsync(actor, pluginTypeId, poolId).WaitAsync(HangGuard);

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
