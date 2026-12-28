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
using Reeve.Infrastructure.Tests.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Application.Plugins;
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
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Domain.DesiredSpec;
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
    private readonly FakePluginConfigView stateView = new();
    private readonly IPooledTypeVerification verification = Substitute.For<IPooledTypeVerification>();
    private readonly FakeTimeProvider time = new(Now);
    private Reeve.Tests.Shared.RecordingPoolClusterErasure erasure = new();
    private readonly FakeClientRoster clientRoster = new();
    private readonly Reeve.Infrastructure.Plugins.Pools.Supervision.PoolEnsureSignal ensureSignal = new();
    private readonly Reeve.Infrastructure.Plugins.Pools.Supervision.IPoolSupervisors supervisors = Substitute.For<Reeve.Infrastructure.Plugins.Pools.Supervision.IPoolSupervisors>();
    private readonly Reeve.Infrastructure.Plugins.Pools.PoolMembershipReadings membershipReadings = new();
    private readonly LevelLog<Reeve.Infrastructure.Plugins.Pools.PluginPoolService> logs = new();
    private readonly Reeve.Infrastructure.Plugins.Pools.Supervision.IPoolActivations activations = Substitute.For<Reeve.Infrastructure.Plugins.Pools.Supervision.IPoolActivations>();
    private readonly Reeve.Infrastructure.Plugins.Pools.Clients.IPoolMembership membership = Substitute.For<Reeve.Infrastructure.Plugins.Pools.Clients.IPoolMembership>();
    private readonly PluginPoolsOptions poolsOptions = new();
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
    private readonly FixedPartsPlacement partsPlacement = new();
    private readonly string databaseName = $"pool-assign-{Guid.NewGuid():N}";
    private readonly Microsoft.EntityFrameworkCore.Storage.InMemoryDatabaseRoot databaseRoot = new();

    public PluginPoolServiceTests()
    {
        db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(databaseName, databaseRoot)
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options);
        workloadOperations.RestartAsync(default, default)
            .ReturnsForAnyArgs(WorkloadOperationResult.Success(Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstanceState.Deploying));
        applications.RemovePluginPoolAsync(default, default, null!, default).ReturnsForAnyArgs(async call =>
        {
            if (call.ArgAt<Func<CancellationToken, Task>?>(4) is { } beforeTeardown)
            {
                await beforeTeardown(call.ArgAt<CancellationToken>(3));
            }

            await call.ArgAt<Func<CancellationToken, Task>>(2)(call.ArgAt<CancellationToken>(3));
            return true;
        });
        clock.UtcNow.Returns(Now);
        stateView.Unload();
        verification.EnsureAsync(default!, default!, default).ReturnsForAnyArgs(Task.CompletedTask);
        var pooled = PooledFactories
            .FactoriesOver(new PooledBindings(), TimeProvider.System, verification: verification)
            .Create(TypeId, "1.0.0", new PluginBuildRef.InDirectory(assemblyPath), PooledFactories.MinimalDeclaration);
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
        auditServices.Dispose();
        db.Dispose();
        File.Delete(assemblyPath);
    }

    [Fact]
    public async Task A_viewer_reads_the_pools_and_changes_none_of_them()
    {
        PublishPool("edge");
        PermissionHolder.Grant(authz, PermissionCodes.IntegrationsView);

        (await Sut().ListAsync(actor).WaitAsync(HangGuard)).Should().ContainSingle().Which.Id.Should().Be("edge");
        (await Sut().GetDetailsAsync(actor, "edge").WaitAsync(HangGuard)).Should().NotBeNull();
        await Sut().ListUnplacedAsync(actor).WaitAsync(HangGuard);
        Func<Task>[] writes =
        [
            () => DeployAsync(Sut(), "garage", "Garage"),
            () => Sut().SpreadAsync(actor, "edge"),
            () => Sut().RotateTokenAsync(actor, "edge"),
            () => Sut().DeleteAsync(actor, "edge"),
            () => Sut().SetDefaultAsync(actor, "edge"),
            () => Sut().ClearDefaultAsync(actor, "edge"),
        ];
        foreach (var write in writes)
        {
            await write.Should().ThrowAsync<UnauthorizedAccessException>();
        }

        db.PluginPools.AsNoTracking().Should().ContainSingle();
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
    public async Task A_type_that_is_installed_and_not_registered_is_refused_as_not_offered_and_writes_no_row()
    {
        PublishPool("edge");
        stateView.Publish(types: new PluginTypeState(new Dictionary<string, PluginTypeEntry>
        {
            ["acme-absent"] = new("acme-absent", Guid.NewGuid(), "2.0.0", null, SignatureStatus.Verified),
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

    private const string NeedsPython315 = """{"versions":["3.15"]}""";

    [Theory]
    [InlineData(null, "has no Python")]
    [InlineData("none", "has no Python")]
    [InlineData("3.14", "has Python 3.14")]
    [InlineData("latest", "has the latest Python and moves to each new Python by itself")]
    public async Task A_type_whose_python_the_settings_of_the_pool_do_not_offer_is_refused_before_the_pool_is_asked(string? setting, string offered)
    {
        PublishPool("edge");
        await InstallWithPythonAsync(NeedsPython315);
        SetPython(setting);

        var act = () => AssignAsync("edge");

        var refused = (await act.Should().ThrowAsync<PoolAssignmentRefusedException>()).Which;
        refused.Code.Should().Be("pool_python_unfit");
        refused.Message.Should().StartWith($"The plugin '{TypeId}' 1.0.0 runs on Python 3.15. The pool 'edge' {offered}.");
        await verification.DidNotReceiveWithAnyArgs().EnsureAsync(default!, default!, default);
        await AssertNothingWrittenAsync();
    }

    [Theory]
    [InlineData(NeedsPython315, "3.15")]
    [InlineData("""{"minimum":"3.14"}""", "latest")]
    [InlineData(null, null)]
    public async Task A_type_is_assigned_to_a_pool_whose_settings_offer_the_python_it_needs(string? python, string? setting)
    {
        PublishPool("edge");
        await InstallWithPythonAsync(python);
        SetPython(setting);

        await AssignAsync("edge");

        (await db.PluginPoolAssignments.AsNoTracking().SingleAsync()).PoolId.Should().Be("edge");
    }

    [Fact]
    public async Task A_pool_whose_installed_python_does_not_fit_refuses_the_type_with_its_own_text()
    {
        var edge = PublishPool("edge");
        const string problem = "The plugin runs on Python 3.16 or later. The pool 'edge' has Python 3.15.3.";
        verification.EnsureAsync(edge, Arg.Any<PooledTypeSource>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new PooledPluginCallException(PluginCallCodes.PythonUnfit, problem)));

        var act = () => AssignAsync("edge");

        var refused = (await act.Should().ThrowAsync<PoolAssignmentRefusedException>()).Which;
        refused.Code.Should().Be("pool_python_unfit");
        refused.Message.Should().Be(problem);
        await AssertNothingWrittenAsync();
    }

    [Theory]
    [InlineData(null, "No Python")]
    [InlineData("none", "No Python")]
    [InlineData("recommended", "Python 3.14")]
    [InlineData("3.15", "Python 3.15")]
    [InlineData("latest", "Latest Python")]
    public async Task The_list_says_which_python_the_settings_give_a_pool(string? setting, string shown)
    {
        SetPython(setting);
        db.PluginPools.Add(new PluginPool("far", "Far", "hash", Now));
        await db.SaveChangesAsync();

        var list = await Sut().ListAsync(actor).WaitAsync(HangGuard);

        list.Select(view => (view.Id, view.Python)).Should().Equal(("edge", shown), ("far", null));
        await workloads.ReceivedWithAnyArgs(1).ListByPluginInstanceAsync(default, default);
    }

    [Theory]
    [InlineData(NeedsPython315, "3.14", "Python 3.15", true)]
    [InlineData(NeedsPython315, "3.15", "Python 3.15", false)]
    [InlineData(null, "none", null, false)]
    public async Task The_list_and_the_details_mark_a_type_whose_python_the_settings_of_its_pool_do_not_offer(
        string? python, string setting, string? needed, bool refused)
    {
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(TypeId, "edge", Now));
        await InstallWithPythonAsync(python);
        SetPython(setting);

        var type = (await Sut().ListAsync(actor).WaitAsync(HangGuard)).Single().Types.Single();
        var details = await Sut().GetDetailsAsync(actor, "edge").WaitAsync(HangGuard);

        type.Python.Should().Be(needed);
        if (refused)
        {
            type.PythonRefusal.Should().StartWith($"The plugin '{TypeId}' 1.0.0 runs on Python 3.15. The pool 'edge' has Python 3.14.");
        }
        else
        {
            type.PythonRefusal.Should().BeNull();
        }

        details.Pool.Types.Should().ContainSingle().Which.Should().BeEquivalentTo(type);
        details.Pool.Python.Should().NotBeNull();
    }

    [Fact]
    public async Task A_type_no_pool_holds_says_which_python_it_needs()
    {
        await InstallWithPythonAsync(NeedsPython315);

        (await Sut().ListUnplacedAsync(actor).WaitAsync(HangGuard)).Should().ContainSingle()
            .Which.Should().Match<PluginPoolTypeView>(type => type.Python == "Python 3.15" && type.PythonRefusal == null);
    }

    [Fact]
    public async Task The_list_reads_the_python_of_a_type_installed_without_a_manifest_from_its_release()
    {
        var installation = new PluginInstallation(Guid.NewGuid(), TypeId, "1.0.0", actor, Now);
        db.PluginInstallations.Add(installation);
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), installation.RepositoryId, "1.0.0", Now, ManifestWithPython(NeedsPython315), "registry.example/acme:1.0.0", new string('0', 64), isYanked: false, Now));
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(TypeId, "edge", Now));
        await db.SaveChangesAsync();
        SetPython("3.14");

        var type = (await Sut().ListAsync(actor).WaitAsync(HangGuard)).Single().Types.Single();

        type.Python.Should().Be("Python 3.15");
        type.PythonRefusal.Should().Contain("The pool 'edge' has Python 3.14.");
    }

    private async Task InstallWithPythonAsync(string? python)
    {
        var installation = new PluginInstallation(Guid.NewGuid(), TypeId, "1.0.0", actor, Now);
        installation.SetArtifactSnapshot(null, ManifestWithPython(python));
        db.PluginInstallations.Add(installation);
        await db.SaveChangesAsync();
    }

    private static string ManifestWithPython(string? python) =>
        $$"""{"pluginTypeId":"{{TypeId}}","version":"1.0.0","displayName":"Acme","executable":"acme","builds":[{"runtimeIdentifier":"linux-x64","sha256":"0000000000000000000000000000000000000000000000000000000000000000","minSdkVersion":"1.0.0"}]{{(python is null ? "" : $",\"python\":{python}")}}}""";

    private void SetPython(string? setting) => PoolPythonSetting.Set(workloads, EdgeApplication, setting);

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
        var service = new PluginPoolService(unusable, authz, clock, registry, stateView, DeploymentCapabilities.All, placements, new PoolFailures(), new FixedPartsPlacement(), applications, tokens, workloads, workloadOperations, activeIntents, () => Reeve.Tests.Shared.NoPoolClients.Instance, new Reeve.Tests.Shared.RecordingPoolClusterErasure(), new Reeve.Infrastructure.Plugins.Pools.PoolDeleteLimit(TimeProvider.System), membership, TimeProvider.System, new Reeve.Infrastructure.Plugins.Pools.PoolMembershipReadings(), () => Substitute.For<Reeve.Infrastructure.Plugins.Pools.Supervision.IPoolSupervisors>(), new Reeve.Infrastructure.Plugins.Pools.Supervision.PoolEnsureSignal(), Reeve.Tests.Shared.NoPoolClients.RuntimeReader(), Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Plugins.Pools.PluginPoolService>.Instance);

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
        refused.Message.Should().Be("A pool's required process count is 0 (no alert when the pool is away) or 1.");
        await AssertNoPoolRowAsync("garage");
        (await db.AuditEntries.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_spread_answers_the_number_asked_to_move_and_audits_it()
    {
        PublishPool("edge");
        SpreadAnswers(new SpreadAnswer.Moving(3));

        using var waiting = new CancellationTokenSource(HangGuard);
        var signalled = ensureSignal.WaitAsync(waiting.Token);

        var moved = await Sut().SpreadAsync(actor, "edge").WaitAsync(HangGuard);

        moved.Should().Be(3);
        var entry = await db.AuditEntries.AsNoTracking().SingleAsync();
        entry.EventType.Should().Be(PluginPoolService.SpreadAuditEvent);
        entry.UserId.Should().Be(actor);
        entry.MetadataJson.Should().Contain("edge").And.Contain("3");
        await signalled;
    }

    [Theory]
    [InlineData(SpreadRefusals.TooFewReplicasCode)]
    [InlineData(SpreadRefusals.MixedBuildsCode)]
    [InlineData(SpreadRefusals.UnderWayCode)]
    public async Task A_spread_the_pool_refuses_carries_its_code_and_text_and_writes_nothing(string code)
    {
        PublishPool("edge");
        SpreadAnswers(new SpreadAnswer.Refused(code, "Do this instead."));

        var refused = await RefusedAsync(() => Sut().SpreadAsync(actor, "edge"));

        refused.Code.Should().Be(code);
        refused.Message.Should().Be("Do this instead.");
        (await db.AuditEntries.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_spread_of_a_pool_that_is_not_connected_is_refused_and_nothing_is_sent()
    {
        var refused = await RefusedAsync(() => Sut().SpreadAsync(actor, "edge"));

        refused.Code.Should().Be(PoolRequestRefusals.PoolNotConnectedCode);
        await supervisors.DidNotReceiveWithAnyArgs().SpreadAsync(default!, default);
    }

    [Fact]
    public async Task A_spread_the_pool_does_not_answer_is_refused_and_audited_with_an_unknown_outcome()
    {
        PublishPool("edge");
        supervisors.SpreadAsync(default!, default).ReturnsForAnyArgs(Task.FromException<SpreadAnswer>(new TimeoutException("late")));

        var refused = await RefusedAsync(() => Sut().SpreadAsync(actor, "edge"));

        refused.Code.Should().Be(PoolRequestRefusals.SpreadUnansweredCode);
        var entry = await db.AuditEntries.AsNoTracking().SingleAsync();
        entry.EventType.Should().Be(PluginPoolService.SpreadAuditEvent);
        entry.MetadataJson.Should().Contain("edge").And.Contain("unknown");
    }

    [Fact]
    public async Task A_spread_of_a_pool_without_a_row_is_refused_as_unknown()
    {
        var refused = await RefusedAsync(() => Sut().SpreadAsync(actor, "nowhere"));

        refused.Code.Should().Be(PoolRequestRefusals.PoolUnknownCode);
    }

    [Fact]
    public async Task A_spread_no_replica_answered_in_time_is_refused_as_unconfirmed_and_audited_with_an_unknown_outcome()
    {
        PublishPool("edge");
        SpreadAnswers(new SpreadAnswer.Unanswered());

        var refused = (await ((Func<Task>)(() => Sut().SpreadAsync(actor, "edge").WaitAsync(HangGuard))).Should().ThrowAsync<PluginPoolRefusedException>()).Which;

        refused.Code.Should().Be(PoolRequestRefusals.SpreadUnansweredCode);
        (await db.AuditEntries.AsNoTracking().SingleAsync()).MetadataJson.Should().Contain("edge").And.Contain("unknown");
    }

    [Fact]
    public async Task A_spread_whose_request_is_abandoned_is_audited_with_an_unknown_outcome()
    {
        PublishPool("edge");
        using var abandoned = new CancellationTokenSource();
        supervisors.SpreadAsync(default!, default).ReturnsForAnyArgs(new Func<NSubstitute.Core.CallInfo, Task<SpreadAnswer>>(async _ =>
        {
            await abandoned.CancelAsync();
            abandoned.Token.ThrowIfCancellationRequested();
            return new SpreadAnswer.Moving(0);
        }));

        await ((Func<Task>)(() => Sut().SpreadAsync(actor, "edge", abandoned.Token).WaitAsync(HangGuard))).Should().ThrowAsync<OperationCanceledException>();

        (await db.AuditEntries.AsNoTracking().SingleAsync()).MetadataJson.Should().Contain("unknown");
    }

    private void SpreadAnswers(SpreadAnswer answer) => supervisors.SpreadAsync(default!, default).ReturnsForAnyArgs(answer);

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

    [Fact]
    public async Task An_update_naming_neither_count_is_refused_with_its_own_code_naming_both_fields()
    {
        var refused = await RefusedAsync(() => Sut().UpdateAsync(actor, "edge", null));

        refused.Code.Should().Be(PoolRequestRefusals.UpdateEmptyCode);
        refused.Message.Should().Contain("requiredProcesses").And.Contain("replicas");
        (await db.AuditEntries.CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    public async Task An_update_to_a_count_beyond_none_or_one_is_refused_and_changes_nothing(int count)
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
    public async Task A_pool_created_without_replicas_runs_one_and_asks_the_workload_for_no_replica_parameter()
    {
        var created = await DeployAsync(Sut(), "garage", "Garage").WaitAsync(HangGuard);

        created.Replicas.Should().Be(1);
        (await db.PluginPools.AsNoTracking().SingleAsync(pool => pool.Id == "garage")).Replicas.Should().Be(1);
        await applications.DidNotReceiveWithAnyArgs().PluginPoolReplicaSupportAsync(default, default);
        await applications.Received(1).DeployPluginPoolAsync(
            actor, Arg.Any<Guid>(),
            Arg.Is<ApplicationDeployRequest>(request => !request.Parameters!.ContainsKey(WorkloadParameterResolver.ReplicasParameterName)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_pool_created_with_replicas_stores_them_passes_them_to_the_workload_and_audits_them()
    {
        OfferReplicas();

        var created = await DeployAsync(Sut(), "garage", "Garage", replicas: 3).WaitAsync(HangGuard);

        created.Replicas.Should().Be(3);
        (await db.PluginPools.AsNoTracking().SingleAsync(pool => pool.Id == "garage")).Replicas.Should().Be(3);
        await applications.Received(1).DeployPluginPoolAsync(
            actor, Arg.Any<Guid>(),
            Arg.Is<ApplicationDeployRequest>(request =>
                request.Parameters![WorkloadParameterResolver.ReplicasParameterName] == "3"
                && request.Parameters.Count == DeployParameters.Count + 1),
            Arg.Any<CancellationToken>());
        (await db.AuditEntries.AsNoTracking().SingleAsync()).MetadataJson.Should().Contain("\"replicas\":3");
    }

    [Fact]
    public async Task A_replica_parameter_the_request_carries_is_replaced_by_the_replica_count()
    {
        OfferReplicas();
        var request = new PluginPoolDeployRequest
        {
            Id = "garage",
            Name = "Garage",
            Replicas = 2,
            Parameters = new Dictionary<string, string?>(DeployParameters) { [WorkloadParameterResolver.ReplicasParameterName] = "9" },
            RequirementsFingerprint = "fingerprint",
        };

        await Sut().DeployAsync(actor, request).WaitAsync(HangGuard);

        await applications.Received(1).DeployPluginPoolAsync(
            actor, Arg.Any<Guid>(),
            Arg.Is<ApplicationDeployRequest>(deployed => deployed.Parameters![WorkloadParameterResolver.ReplicasParameterName] == "2"),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(21)]
    public async Task Creating_a_pool_with_replicas_beyond_one_to_twenty_is_refused_and_writes_nothing(int replicas)
    {
        OfferReplicas();

        var refused = await RefusedAsync(() => DeployAsync(Sut(), "garage", "Garage", replicas: replicas));

        refused.Code.Should().Be(PoolRequestRefusals.ReplicasInvalidCode);
        refused.Message.Should().Be("A pool's replica count is a whole number from 1 to 20.");
        await AssertNoPoolRowAsync("garage");
        (await db.AuditEntries.CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(20)]
    public async Task Creating_a_pool_with_the_lowest_or_highest_replica_count_is_accepted(int replicas)
    {
        OfferReplicas();

        var created = await DeployAsync(Sut(), "garage", "Garage", replicas: replicas).WaitAsync(HangGuard);

        created.Replicas.Should().Be(replicas);
    }

    [Fact]
    public async Task Creating_a_pool_with_several_replicas_on_a_provider_without_replicas_is_refused_naming_the_provider()
    {
        applications.PluginPoolReplicaSupportAsync(null, Arg.Any<CancellationToken>())
            .Returns(new PoolReplicaSupport.NotOffered("Docker"));

        var refused = await RefusedAsync(() => DeployAsync(Sut(), "garage", "Garage", replicas: 2));

        refused.Code.Should().Be(PoolRequestRefusals.ReplicasUnsupportedCode);
        refused.Code.Should().Be("pool_replicas_unsupported");
        refused.Message.Should().Contain("'Docker'");
        await AssertNoPoolRowAsync("garage");
        await applications.DidNotReceiveWithAnyArgs().DeployPluginPoolAsync(default, default, default!, default);
    }

    [Fact]
    public async Task A_replica_update_passes_the_count_to_the_workload_stores_it_and_writes_one_audit_entry()
    {
        OfferReplicas();
        RunTheRecordingStep();

        await Sut().UpdateAsync(actor, "edge", null, 3).WaitAsync(HangGuard);

        await applications.Received(1).SetPluginPoolReplicasAsync(
            actor, EdgeApplication, 3, Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>());
        (await db.PluginPools.AsNoTracking().SingleAsync()).Replicas.Should().Be(3);
        var entry = await db.AuditEntries.AsNoTracking().SingleAsync();
        entry.EventType.Should().Be(PluginPoolService.ReplicasChangedAuditEvent);
        entry.UserId.Should().Be(actor);
        entry.MetadataJson.Should().Contain("\"fromReplicas\":1").And.Contain("\"toReplicas\":3");
    }

    [Fact]
    public async Task A_replica_update_to_the_count_the_row_has_still_reaches_the_workload_so_a_drifted_workload_can_be_set_back()
    {
        RunTheRecordingStep();

        await Sut().UpdateAsync(actor, "edge", null, 1).WaitAsync(HangGuard);

        await applications.Received(1).SetPluginPoolReplicasAsync(
            actor, EdgeApplication, 1, Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_replica_update_records_the_row_and_the_audit_only_inside_the_workload_change()
    {
        OfferReplicas();
        var rowBeforeRecording = 0;
        var auditBeforeRecording = -1;
        applications.SetPluginPoolReplicasAsync(actor, EdgeApplication, 2, Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                rowBeforeRecording = (await db.PluginPools.AsNoTracking().SingleAsync()).Replicas;
                auditBeforeRecording = await db.AuditEntries.CountAsync();
                await call.ArgAt<Func<CancellationToken, Task>>(3)(call.ArgAt<CancellationToken>(4));
            });

        await Sut().UpdateAsync(actor, "edge", null, 2).WaitAsync(HangGuard);

        (rowBeforeRecording, auditBeforeRecording).Should().Be((1, 0));
        (await db.PluginPools.AsNoTracking().SingleAsync()).Replicas.Should().Be(2);
        (await db.AuditEntries.CountAsync()).Should().Be(1);
    }

    private void RunTheRecordingStep() =>
        applications.SetPluginPoolReplicasAsync(
                Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(3)(call.ArgAt<CancellationToken>(4)));

    [Theory]
    [InlineData(0)]
    [InlineData(21)]
    public async Task A_replica_update_beyond_one_to_twenty_is_refused_and_changes_nothing(int replicas)
    {
        var refused = await RefusedAsync(() => Sut().UpdateAsync(actor, "edge", null, replicas));

        refused.Code.Should().Be(PoolRequestRefusals.ReplicasInvalidCode);
        (await db.PluginPools.AsNoTracking().SingleAsync()).Replicas.Should().Be(1);
        await applications.DidNotReceiveWithAnyArgs().SetPluginPoolReplicasAsync(default, default, default, default!, default);
        (await db.AuditEntries.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_replica_update_above_one_on_a_provider_without_replicas_is_refused_and_changes_nothing()
    {
        applications.PluginPoolReplicaSupportAsync(EdgeApplication, Arg.Any<CancellationToken>())
            .Returns(new PoolReplicaSupport.NotOffered("Docker"));

        var refused = await RefusedAsync(() => Sut().UpdateAsync(actor, "edge", null, 2));

        refused.Code.Should().Be(PoolRequestRefusals.ReplicasUnsupportedCode);
        refused.Message.Should().Contain("'Docker'");
        (await db.PluginPools.AsNoTracking().SingleAsync()).Replicas.Should().Be(1);
        await applications.DidNotReceiveWithAnyArgs().SetPluginPoolReplicasAsync(default, default, default, default!, default);
        (await db.AuditEntries.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_replica_update_leaves_the_count_alone_when_the_workload_refuses_it()
    {
        OfferReplicas();
        applications.SetPluginPoolReplicasAsync(actor, EdgeApplication, 2, Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new ApplicationRefusedException(ApplicationRefusedException.Busy, "The pool is being updated.")));

        var act = () => Sut().UpdateAsync(actor, "edge", null, 2);

        await act.Should().ThrowAsync<ApplicationRefusedException>();
        (await db.PluginPools.AsNoTracking().SingleAsync()).Replicas.Should().Be(1);
        (await db.AuditEntries.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task An_update_whose_replica_change_the_workload_refuses_saves_neither_count_nor_audit_entry()
    {
        OfferReplicas();
        applications.SetPluginPoolReplicasAsync(actor, EdgeApplication, 2, Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new ApplicationRefusedException(ApplicationRefusedException.Busy, "The pool is being updated.")));

        var act = () => Sut().UpdateAsync(actor, "edge", 0, 2);

        await act.Should().ThrowAsync<ApplicationRefusedException>();
        var row = await db.PluginPools.AsNoTracking().SingleAsync();
        (row.RequiredProcesses, row.Replicas).Should().Be((1, 1));
        (await db.AuditEntries.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task One_update_may_change_the_required_count_and_the_replicas_each_with_its_own_audit_entry()
    {
        OfferReplicas();
        RunTheRecordingStep();

        await Sut().UpdateAsync(actor, "edge", 0, 2).WaitAsync(HangGuard);

        var row = await db.PluginPools.AsNoTracking().SingleAsync();
        (row.RequiredProcesses, row.Replicas).Should().Be((0, 2));
        (await db.AuditEntries.AsNoTracking().Select(entry => entry.EventType).ToListAsync())
            .Should().BeEquivalentTo(PluginPoolService.RequiredProcessesChangedAuditEvent, PluginPoolService.ReplicasChangedAuditEvent);
    }

    [Fact]
    public async Task The_list_answers_the_replicas_of_each_pool_row_and_the_active_silos_of_its_cluster()
    {
        db.PluginPools.Single().SetReplicas(3);
        await db.SaveChangesAsync();
        membership.ReadAllAsync("edge", Arg.Any<CancellationToken>()).Returns(Table(
            Silo("10.0.0.7", Orleans.Runtime.SiloStatus.Active),
            Silo("10.0.0.8", Orleans.Runtime.SiloStatus.Active),
            Silo("10.0.0.9", Orleans.Runtime.SiloStatus.Dead),
            Silo("10.0.0.10", Orleans.Runtime.SiloStatus.Joining)));

        var list = await Sut().ListAsync(actor).WaitAsync(HangGuard);

        list.Single().Should().Match<PluginPoolView>(view => view.Replicas == 3 && view.ActiveReplicas == 2);
    }

    [Fact]
    public async Task The_list_does_not_count_an_active_silo_that_has_not_reported_alive_within_the_freshness_bound()
    {
        membership.ReadAllAsync("edge", Arg.Any<CancellationToken>()).Returns(Table(
            Silo("10.0.0.7", Orleans.Runtime.SiloStatus.Active),
            Silo("10.0.0.8", Orleans.Runtime.SiloStatus.Active, Reeve.Infrastructure.Plugins.Pools.Supervision.PoolSiloLiveness.FreshnessBound + TimeSpan.FromSeconds(1))));

        var list = await Sut().ListAsync(actor).WaitAsync(HangGuard);

        list.Single().ActiveReplicas.Should().Be(1);
    }

    [Fact]
    public async Task The_list_does_not_fail_and_names_no_active_count_when_the_membership_cannot_be_read()
    {
        membership.ReadAllAsync("edge", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<Orleans.MembershipTableData>(new InvalidOperationException("no table")));

        var list = await Sut().ListAsync(actor).WaitAsync(HangGuard);

        list.Single().ActiveReplicas.Should().BeNull();
    }

    [Fact]
    public async Task An_unreadable_membership_is_warned_about_once_while_it_stays_unreadable()
    {
        membership.ReadAllAsync("edge", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<Orleans.MembershipTableData>(new InvalidOperationException("no table")));

        await Sut().ListAsync(actor).WaitAsync(HangGuard);
        await Sut().ListAsync(actor).WaitAsync(HangGuard);

        logs.Levels.Should().Equal(Microsoft.Extensions.Logging.LogLevel.Warning, Microsoft.Extensions.Logging.LogLevel.Debug);
    }

    [Fact]
    public async Task A_membership_that_becomes_unreadable_again_after_a_good_read_is_warned_about_again()
    {
        membership.ReadAllAsync("edge", Arg.Any<CancellationToken>())
            .Returns(
                Task.FromException<Orleans.MembershipTableData>(new InvalidOperationException("no table")),
                Task.FromResult(Table(Silo("10.0.0.1", Orleans.Runtime.SiloStatus.Active))),
                Task.FromException<Orleans.MembershipTableData>(new InvalidOperationException("no table")));

        await Sut().ListAsync(actor).WaitAsync(HangGuard);
        await Sut().ListAsync(actor).WaitAsync(HangGuard);
        await Sut().ListAsync(actor).WaitAsync(HangGuard);

        logs.Levels.Should().Equal(Microsoft.Extensions.Logging.LogLevel.Warning, Microsoft.Extensions.Logging.LogLevel.Warning);
    }

    private sealed class LevelLog<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        private readonly List<Microsoft.Extensions.Logging.LogLevel> levels = [];

        public IReadOnlyList<Microsoft.Extensions.Logging.LogLevel> Levels => levels;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            levels.Add(logLevel);
    }

    private void OfferReplicas() =>
        applications.PluginPoolReplicaSupportAsync(Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(new PoolReplicaSupport.Offered("Kubernetes"));

    [Fact]
    public async Task The_details_of_a_pool_that_does_not_exist_are_refused_as_unknown()
    {
        var act = () => Sut().GetDetailsAsync(actor, "nowhere");

        (await act.Should().ThrowAsync<PluginPoolRefusedException>()).Which.Code.Should().Be(PoolRequestRefusals.PoolUnknownCode);
    }

    [Fact]
    public async Task The_details_name_the_instances_of_the_placed_types_the_state_the_pool_gives_and_the_replica_that_runs_them()
    {
        var instanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(instanceId, TypeId, "Hall", true, Now));
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(TypeId, "edge", Now));
        await db.SaveChangesAsync();
        var running = Silo("10.0.0.7", Orleans.Runtime.SiloStatus.Active);
        membership.ReadAllAsync("edge", Arg.Any<CancellationToken>()).Returns(Table(running));
        clientRoster.Connect("edge");
        supervisors.ObserveAsync(default!, default).ReturnsForAnyArgs(new PoolObserved(
            "1.0.0", [new ObservedInstance(instanceId, 1, new InstanceState.Stopped())], new ObservationStamp(Guid.NewGuid(), 1, 1)));
        activations.ReadAsync(default!, default!, default).ReturnsForAnyArgs(
            new Dictionary<Guid, IReadOnlyList<Orleans.Runtime.SiloAddress>> { [instanceId] = [running.SiloAddress] });

        var details = await Sut().GetDetailsAsync(actor, "edge").WaitAsync(HangGuard);

        details.Pool.ActiveReplicas.Should().Be(1);
        details.StatesReadable.Should().BeTrue();
        details.PlacementReadable.Should().BeTrue();
        var instance = details.Instances.Should().ContainSingle().Which;
        instance.Name.Should().Be("Hall");
        instance.State.Should().Be(PluginPoolInstanceState.Stopped);
        instance.ReplicaKey.Should().Be(details.Replicas.Should().ContainSingle().Which.Key);
    }

    [Theory]
    [InlineData(PermissionCodes.IntegrationsView, null, null)]
    [InlineData(PermissionCodes.IntegrationsManage, "Connected to broker.local:1883.", "ref:vault:app#KEY is unknown.")]
    public async Task The_text_a_plugin_wrote_about_an_instance_of_a_pool_is_shown_only_to_a_manager(
        string held, string? health, string? fault)
    {
        var running = Guid.NewGuid();
        var failed = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(running, TypeId, "Hall", true, Now));
        db.PluginInstances.Add(new PluginInstance(failed, TypeId, "Yard", true, Now));
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(TypeId, "edge", Now));
        await db.SaveChangesAsync();
        PermissionHolder.Grant(authz, held);
        clientRoster.Connect("edge");
        supervisors.ObserveAsync(default!, default).ReturnsForAnyArgs(new PoolObserved(
            "1.0.0",
            [
                new ObservedInstance(running, 1, new InstanceState.Running(
                    [], new InstanceBuild(TypeId, "sha", null, 1), ReadOnlyMemory<byte>.Empty,
                    new InstanceHealth(InstanceHealthStatus.Degraded, "Connected to broker.local:1883.", Now), 1)),
                new ObservedInstance(failed, 1, new InstanceState.Failed(
                    new Fault(Reeve.PluginHost.Grains.Supervision.InstanceFaults.StartFailed, "ref:vault:app#KEY is unknown.", new Dictionary<string, string>()))),
            ],
            new ObservationStamp(Guid.NewGuid(), 1, 1)));

        var details = await Sut().GetDetailsAsync(actor, "edge").WaitAsync(HangGuard);

        var shownRunning = details.Instances.Single(instance => instance.InstanceId == running);
        var shownFailed = details.Instances.Single(instance => instance.InstanceId == failed);
        shownRunning.HealthStatus.Should().Be(nameof(InstanceHealthStatus.Degraded));
        shownRunning.HealthMessage.Should().Be(health);
        shownFailed.FaultCode.Should().Be(Reeve.PluginHost.Grains.Supervision.InstanceFaults.StartFailed);
        shownFailed.FaultMessage.Should().Be(fault);
    }

    [Fact]
    public async Task The_details_of_a_pool_that_is_not_connected_and_has_an_unreadable_membership_still_name_its_instances()
    {
        db.PluginInstances.Add(new PluginInstance(Guid.NewGuid(), TypeId, "Hall", true, Now));
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(TypeId, "edge", Now));
        await db.SaveChangesAsync();
        membership.ReadAllAsync("edge", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<Orleans.MembershipTableData>(new InvalidOperationException("no table")));

        var details = await Sut().GetDetailsAsync(actor, "edge").WaitAsync(HangGuard);

        details.Replicas.Should().BeNull();
        details.Pool.ActiveReplicas.Should().BeNull();
        details.StatesReadable.Should().BeFalse();
        details.PlacementReadable.Should().BeFalse();
        details.Instances.Should().ContainSingle().Which.State.Should().BeNull();
        await supervisors.DidNotReceiveWithAnyArgs().ObserveAsync(default!, default);
    }

    private static Orleans.MembershipTableData Table(params Orleans.MembershipEntry[] entries) =>
        new([.. entries.Select(entry => Tuple.Create(entry, "etag"))], new Orleans.TableVersion(1, "v"));

    private Orleans.MembershipEntry Silo(string address, Orleans.Runtime.SiloStatus status, TimeSpan? age = null) => new()
    {
        StartTime = time.GetUtcNow().UtcDateTime - (age ?? TimeSpan.Zero),
        IAmAliveTime = time.GetUtcNow().UtcDateTime - (age ?? TimeSpan.Zero),
        SiloAddress = Orleans.Runtime.SiloAddress.New(new System.Net.IPEndPoint(System.Net.IPAddress.Parse(address), 11111), 1),
        Status = status,
        SiloName = "reeve-pool/1.2.3/0000a",
    };

    [Fact]
    public async Task Rotating_an_unknown_pool_is_refused_with_its_code_and_text()
    {
        var refused = await RefusedAsync(() => Sut().RotateTokenAsync(actor, "nowhere"));

        refused.Code.Should().Be(PoolRequestRefusals.PoolUnknownCode);
        refused.Message.Should().Be("The pool 'nowhere' does not exist.");
    }

    [Fact]
    public async Task Rotate_is_refused_while_the_pool_is_updated_and_keeps_the_token()
    {
        activeIntents.GetActiveIntentIdAsync(EdgeApplication, Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());

        var act = () => Sut().RotateTokenAsync(actor, "edge").WaitAsync(HangGuard);

        (await act.Should().ThrowAsync<ApplicationRefusedException>()).Which.Code.Should().Be(ApplicationRefusedException.Busy);
        (await db.PluginPools.AsNoTracking().SingleAsync(pool => pool.Id == "edge")).TokenHash.Should().Be("hash");
        await workloadOperations.DidNotReceiveWithAnyArgs().RestartAsync(default, default);
    }

    [Fact]
    public async Task Rotate_whose_restart_meets_an_update_that_began_meanwhile_keeps_the_new_token_and_says_it_was_not_restarted()
    {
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
    }

    [Fact]
    public async Task Rotate_replaces_the_hash_and_the_protected_token_and_restarts_the_pool_s_workloads_with_it()
    {
        var workloadId = Guid.NewGuid();
        var workload = Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance.Create(
            workloadId, EdgeApplication, PluginPoolApplication.TypeId, PluginPoolApplication.TypeId, Now);
        workloads.ListByPluginInstanceAsync(EdgeApplication, Arg.Any<CancellationToken>()).Returns([workload]);

        await Sut().RotateTokenAsync(actor, "edge").WaitAsync(HangGuard);

        var row = await db.PluginPools.AsNoTracking().SingleAsync(pool => pool.Id == "edge");
        var token = tokens.Unprotect("edge", row.ProtectedToken!);
        (row.TokenHash == PoolTokens.Hash(token)).Should().BeTrue("the stored hash is the hash of the new protected token");
        row.TokenHash.Should().NotBe("hash");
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
            "The pool 'edge' still holds the installed plugin types type-a, type-b, type-c, type-d, type-e, type-f, type-g, type-h, type-i, type-j and 2 more. Move them to another pool in Extensions > Plugins > Pools, or uninstall them, before deleting it.");
        (await db.PluginPools.CountAsync(pool => pool.Id == "edge")).Should().Be(1);
        await applications.DidNotReceiveWithAnyArgs().RemovePluginPoolAsync(default, default, null!, default);
        (await db.AuditEntries.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_pool_that_holds_types_is_refused_before_its_cluster_is_touched()
    {
        db.PluginPoolAssignments.Add(new PluginPoolAssignment("type-a", "edge", Now));
        db.PluginInstallations.Add(new PluginInstallation(Guid.NewGuid(), "type-a", "1.0.0", actor, Now));
        await db.SaveChangesAsync();

        var refused = await RefusedAsync(() => Sut().DeleteAsync(actor, "edge"));

        refused.Code.Should().Be(PoolRequestRefusals.PoolHasTypesCode);
        erasure.Erased.Should().BeEmpty();
    }

    [Fact]
    public async Task A_delete_erases_the_cluster_of_the_pool_before_its_application_is_removed()
    {
        var erasedAtTeardown = new List<string>();
        var tokenAtTeardown = string.Empty;
        applications.RemovePluginPoolAsync(actor, EdgeApplication, Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>(), Arg.Any<Func<CancellationToken, Task>?>())
            .Returns(async call =>
            {
                await call.ArgAt<Func<CancellationToken, Task>?>(4)!(CancellationToken.None);
                erasedAtTeardown.AddRange(erasure.Erased);
                tokenAtTeardown = (await db.PluginPools.AsNoTracking().SingleAsync(pool => pool.Id == "edge")).TokenHash;
                await call.ArgAt<Func<CancellationToken, Task>>(2)(CancellationToken.None);
                return true;
            });

        await Sut().DeleteAsync(actor, "edge").WaitAsync(HangGuard);

        erasedAtTeardown.Should().Equal("edge");
        tokenAtTeardown.Should().NotBe("hash", "the token is revoked before the cluster is erased");
        await AssertNoPoolRowAsync("edge");
    }

    [Fact]
    public async Task A_delete_the_application_refuses_leaves_the_token_and_the_cluster_untouched()
    {
        applications.RemovePluginPoolAsync(actor, EdgeApplication, Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>(), Arg.Any<Func<CancellationToken, Task>?>())
            .Returns(Task.FromException<bool>(new ApplicationRefusedException(ApplicationRefusedException.Busy, "Another change is in progress.")));

        var act = () => Sut().DeleteAsync(actor, "edge").WaitAsync(HangGuard);

        (await act.Should().ThrowAsync<ApplicationRefusedException>()).Which.Code.Should().Be(ApplicationRefusedException.Busy);
        erasure.Erased.Should().BeEmpty();
        (await db.PluginPools.AsNoTracking().SingleAsync(pool => pool.Id == "edge")).TokenHash.Should().Be("hash");
    }

    [Fact]
    public async Task A_delete_whose_cluster_erasure_is_refused_keeps_the_row_and_removes_no_application()
    {
        erasure = new Reeve.Tests.Shared.RecordingPoolClusterErasure((poolId, _) => Task.FromException(PoolRequestRefusals.PoolClusterBusy(poolId)));

        var refused = await RefusedAsync(() => Sut().DeleteAsync(actor, "edge"));

        refused.Code.Should().Be(PoolRequestRefusals.PoolClusterBusyCode);
        (await db.PluginPools.CountAsync(pool => pool.Id == "edge")).Should().Be(1);
        await applications.Received(1).RemovePluginPoolAsync(
            actor, EdgeApplication, Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>(), Arg.Any<Func<CancellationToken, Task>?>());
        (await db.PluginPoolAssignments.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_delete_that_does_not_finish_within_its_limit_is_refused_and_a_second_delete_finishes_it()
    {
        var hanging = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        erasure = new Reeve.Tests.Shared.RecordingPoolClusterErasure(async (_, token) =>
        {
            hanging.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        });
        var delete = RefusedAsync(() => Sut().DeleteAsync(actor, "edge"));
        await hanging.Task.WaitAsync(HangGuard);

        time.Advance(PoolDeleteLimit.Span);
        var refused = await delete.WaitAsync(HangGuard);

        refused.Code.Should().Be(PoolRequestRefusals.PoolDeleteTimedOutCode);
        (await db.PluginPools.CountAsync(pool => pool.Id == "edge")).Should().Be(1);
        erasure = new Reeve.Tests.Shared.RecordingPoolClusterErasure();
        await Sut().DeleteAsync(actor, "edge").WaitAsync(HangGuard);
        await AssertNoPoolRowAsync("edge");
    }

    [Fact]
    public async Task A_delete_the_caller_abandons_is_cancelled_and_not_reported_as_out_of_time()
    {
        using var abandoned = new CancellationTokenSource();
        var hanging = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        erasure = new Reeve.Tests.Shared.RecordingPoolClusterErasure(async (_, token) =>
        {
            hanging.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        });
        var delete = Sut().DeleteAsync(actor, "edge", abandoned.Token);
        await hanging.Task.WaitAsync(HangGuard);

        await abandoned.CancelAsync();

        await ((Func<Task>)(() => delete.WaitAsync(HangGuard))).Should().ThrowAsync<OperationCanceledException>();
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
    public async Task Delete_removes_the_pool_s_application_then_the_row()
    {
        var rowPresentAtRemoval = false;
        applications.RemovePluginPoolAsync(actor, EdgeApplication, Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>(), Arg.Any<Func<CancellationToken, Task>?>())
            .Returns(async call =>
            {
                rowPresentAtRemoval = await db.PluginPools.AsNoTracking().AnyAsync(pool => pool.Id == "edge");
                await call.ArgAt<Func<CancellationToken, Task>>(2)(CancellationToken.None);
                return true;
            });

        await Sut().DeleteAsync(actor, "edge").WaitAsync(HangGuard);

        rowPresentAtRemoval.Should().BeTrue("the application is removed before the row");
        await applications.Received(1).RemovePluginPoolAsync(
            actor, EdgeApplication, Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>(), Arg.Any<Func<CancellationToken, Task>?>());
        await AssertNoPoolRowAsync("edge");
        var entry = await db.AuditEntries.AsNoTracking().SingleAsync();
        entry.EventType.Should().Be(PluginPoolService.DeletedAuditEvent);
        entry.MetadataJson.Should().Contain("edge");
    }

    [Fact]
    public async Task A_delete_whose_application_removal_is_refused_keeps_the_row()
    {
        applications.RemovePluginPoolAsync(actor, EdgeApplication, Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>(), Arg.Any<Func<CancellationToken, Task>?>())
            .Returns(Task.FromException<bool>(new ApplicationRefusedException(ApplicationRefusedException.Busy, "Remove it again.")));

        var act = () => Sut().DeleteAsync(actor, "edge").WaitAsync(HangGuard);

        (await act.Should().ThrowAsync<ApplicationRefusedException>()).Which.Code.Should().Be(ApplicationRefusedException.Busy);
        (await db.PluginPools.CountAsync(pool => pool.Id == "edge")).Should().Be(1);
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
        PublishPool("edge");
        clientRoster.SetSince("alpha", Now.AddMinutes(-5));
        clientRoster.SetSince("edge", Now.AddMinutes(-3));

        var list = await Sut().ListAsync(actor).WaitAsync(HangGuard);

        list.Select(view => view.Id).Should().Equal("alpha", "edge", "zeta");
        list[0].Should().Match<PluginPoolView>(view =>
            view.Name == "Alpha" && !view.Connected && view.Since == Now.AddMinutes(-5) && view.Build == null);
        list[1].Should().Match<PluginPoolView>(view =>
            view.Name == "Edge" && view.Connected && view.Since == Now.AddMinutes(-3) && view.Build == PoolBuild.Current);
        list[2].Should().Match<PluginPoolView>(view =>
            view.Name == "Zeta" && !view.Connected && view.Since == null && view.Build == null);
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

        var list = await Sut(registryOverride: TestPluginRegistry.Of()).ListAsync(actor).WaitAsync(HangGuard);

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
    public async Task A_kept_reason_of_an_instance_the_database_no_longer_holds_is_not_listed()
    {
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(TypeId, "edge", Now));
        var kept = Guid.NewGuid();
        var gone = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(kept, TypeId, "Kept", true, Now));
        await db.SaveChangesAsync();
        placements.Running[kept] = PoolIds.Default;
        placements.Running[gone] = PoolIds.Default;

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
            .FactoriesOver(new PooledBindings(), TimeProvider.System, verification: verification)
            .Create(pooledTypeId, "1.0.0", new PluginBuildRef.InDirectory(assemblyPath), PooledFactories.MinimalDeclaration);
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

        public IReadOnlyDictionary<Guid, string> RunningPools() => Running;
    }

    [Fact]
    public async Task A_caller_without_the_permission_is_refused_before_anything_is_read()
    {
        PermissionHolder.Grant(authz);
        var unusable = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase($"pool-request-{Guid.NewGuid():N}").Options);
        await unusable.DisposeAsync();
        var service = new PluginPoolService(unusable, authz, clock, registry, stateView, DeploymentCapabilities.All, placements, new PoolFailures(), new FixedPartsPlacement(), applications, tokens, workloads, workloadOperations, activeIntents, () => Reeve.Tests.Shared.NoPoolClients.Instance, new Reeve.Tests.Shared.RecordingPoolClusterErasure(), new Reeve.Infrastructure.Plugins.Pools.PoolDeleteLimit(TimeProvider.System), membership, TimeProvider.System, new Reeve.Infrastructure.Plugins.Pools.PoolMembershipReadings(), () => Substitute.For<Reeve.Infrastructure.Plugins.Pools.Supervision.IPoolSupervisors>(), new Reeve.Infrastructure.Plugins.Pools.Supervision.PoolEnsureSignal(), Reeve.Tests.Shared.NoPoolClients.RuntimeReader(), Microsoft.Extensions.Logging.Abstractions.NullLogger<Reeve.Infrastructure.Plugins.Pools.PluginPoolService>.Instance);

        await ((Func<Task>)(() => DeployAsync(service, "garage", "Garage"))).Should().ThrowAsync<UnauthorizedAccessException>();
        await ((Func<Task>)(() => service.RotateTokenAsync(actor, "edge"))).Should().ThrowAsync<UnauthorizedAccessException>();
        await ((Func<Task>)(() => service.DeleteAsync(actor, "edge"))).Should().ThrowAsync<UnauthorizedAccessException>();
        await ((Func<Task>)(() => service.SpreadAsync(actor, "edge"))).Should().ThrowAsync<UnauthorizedAccessException>();
        await ((Func<Task>)(() => service.ListAsync(actor))).Should().ThrowAsync<UnauthorizedAccessException>();
        await ((Func<Task>)(() => service.GetDetailsAsync(actor, "edge"))).Should().ThrowAsync<UnauthorizedAccessException>();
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

    public static TheoryData<string> PoolWrites =>
    [
        "required processes", "replicas", "spread", "rotate the token", "delete", "set the default", "clear the default",
    ];

    [Theory]
    [MemberData(nameof(PoolWrites))]
    public async Task With_plugin_install_off_a_pool_write_is_refused_before_the_permission_is_asked_and_changes_nothing(string write)
    {
        (await db.PluginPools.SingleAsync()).MakeDefault();
        await db.SaveChangesAsync();
        PublishPool("edge");
        var off = Sut(DeploymentCapabilities.Off(CapabilitySwitches.PluginInstall));
        Func<Task> act = write switch
        {
            "required processes" => () => off.UpdateAsync(actor, "edge", 2),
            "replicas" => () => off.UpdateAsync(actor, "edge", null, 2),
            "spread" => () => off.SpreadAsync(actor, "edge"),
            "rotate the token" => () => off.RotateTokenAsync(actor, "edge"),
            "delete" => () => off.DeleteAsync(actor, "edge"),
            "set the default" => () => off.SetDefaultAsync(actor, "edge"),
            "clear the default" => () => off.ClearDefaultAsync(actor, "edge"),
            _ => throw new ArgumentOutOfRangeException(nameof(write), write, null),
        };

        (await act.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be("plugin-install");

        await authz.DidNotReceiveWithAnyArgs().EnsurePermissionAsync(default, default!, default);
        var row = await db.PluginPools.AsNoTracking().SingleAsync();
        row.TokenHash.Should().Be("hash");
        row.IsDefault.Should().BeTrue();
        row.RequiredProcesses.Should().Be(PluginPool.DefaultRequiredProcesses);
        row.Replicas.Should().Be(PluginPool.DefaultReplicas);
        await supervisors.DidNotReceiveWithAnyArgs().SpreadAsync(default!, default);
        await workloadOperations.DidNotReceiveWithAnyArgs().RestartAsync(default, default);
        applications.ReceivedCalls().Should().BeEmpty();
        await AssertNothingWrittenAsync();
    }

    [Fact]
    public async Task With_plugin_install_off_the_pools_their_details_and_the_unplaced_types_are_still_read()
    {
        var off = Sut(DeploymentCapabilities.Off(CapabilitySwitches.PluginInstall));

        (await off.ListAsync(actor)).Should().ContainSingle();
        (await off.GetDetailsAsync(actor, "edge")).Should().NotBeNull();
        (await off.ListUnplacedAsync(actor)).Should().NotBeNull();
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
        new PluginPartsDescriptor([], []));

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
        var factories = PooledFactories.FactoriesOver(new PooledBindings(), TimeProvider.System, verification: verification, egress: parts.Access);
        var types = new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase)
        {
            [EgressTypeId] = factories.Create(EgressTypeId, "1.0.0", new PluginBuildRef.InDirectory(assemblyPath), EgressDeclaration),
            [PlainTypeId] = factories.Create(PlainTypeId, "1.0.0", new PluginBuildRef.InDirectory(assemblyPath), PooledFactories.MinimalDeclaration),
        };
        return Sut(registryOverride: new PluginRegistry(types, new DiscoveryMatcherIndex([])));
    }

    private PluginPoolService Sut(IDeploymentCapabilities? capabilities = null, PluginRegistry? registryOverride = null, ReeveDbContext? context = null) =>
        new(context ?? db, authz, clock, registryOverride ?? registry, stateView, capabilities ?? DeploymentCapabilities.All, placements, new PoolFailures(), partsPlacement, applications, tokens, workloads, workloadOperations, activeIntents, () => clientRoster, erasure, new Reeve.Infrastructure.Plugins.Pools.PoolDeleteLimit(time), membership, time, membershipReadings, () => supervisors, ensureSignal, new PoolRuntimeReader(() => clientRoster, () => supervisors, activations, time, NullLogger<PoolRuntimeReader>.Instance), logs);

    private sealed class FakeClientRoster : Reeve.Infrastructure.Plugins.Pools.Clients.IPoolClientRoster
    {
        private readonly List<string> connected = [];
        private readonly Dictionary<string, DateTimeOffset> since = [];

        public void SetSince(string poolId, DateTimeOffset at) => since[poolId] = at;

        public DateTimeOffset? SinceOf(string poolId) => since.TryGetValue(poolId, out var at) ? at : null;

        public void Connect(string poolId) => connected.Add(poolId);

        public IReadOnlyList<Reeve.Infrastructure.Plugins.Pools.Clients.ConnectedPool> Connected() =>
            [.. connected.Select(poolId => new Reeve.Infrastructure.Plugins.Pools.Clients.ConnectedPool(poolId, Substitute.For<Orleans.IClusterClient>()))];

        public IReadOnlySet<string> Known() => connected.ToHashSet();

        public Task NextConnectionAsync(CancellationToken cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken);
    }

    private Task AssignAsync(string poolId, PluginPoolService? service = null, string pluginTypeId = TypeId) =>
        (service ?? Sut()).AssignAsync(actor, pluginTypeId, poolId).WaitAsync(HangGuard);

    private async Task AddDefaultRowAsync()
    {
        db.PluginPools.Add(PluginPool.ForApplication(PoolIds.Default, "Default", "hash", "protected-default", Guid.NewGuid(), Now));
        await db.SaveChangesAsync();
    }

    private static readonly IReadOnlyDictionary<string, string?> DeployParameters =
        new Dictionary<string, string?> { ["security.runAsUser"] = "1654" };

    private Task<PluginPoolView> DeployAsync(PluginPoolService service, string? poolId, string? name, int? requiredProcesses = null, int? replicas = null) =>
        service.DeployAsync(
            actor,
            new PluginPoolDeployRequest
            {
                Id = poolId,
                Name = name,
                RequiredProcesses = requiredProcesses,
                Replicas = replicas,
                Parameters = DeployParameters,
                RequirementsFingerprint = "fingerprint",
            });

    private string PublishPool(string poolId)
    {
        clientRoster.Connect(poolId);
        return poolId;
    }

    private async Task AssertNothingWrittenAsync()
    {
        (await db.PluginPoolAssignments.CountAsync()).Should().Be(0, "a refusal is thrown before the assignment is written");
        (await db.AuditEntries.CountAsync()).Should().Be(0, "a refusal writes no audit entry");
    }
}
