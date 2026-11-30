using System.Data.Common;
using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Reeve.Infrastructure.Tests.Plugins.Runtime;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Lifecycle;

public sealed class LaneRunsOutsideTheCallersContextTests : PluginInstanceManagerExitTestBase
{
    private readonly string _database = "lane_context_" + Guid.NewGuid().ToString("N");
    private readonly FakeGenerationStore _store = new();
    private readonly AmbientScopes _scopes = new();
    private readonly PluginGenerationGuard _guard;

    public LaneRunsOutsideTheCallersContextTests() =>
        _guard = new PluginGenerationGuard(new PinningGenerations(_store, _scopes), _scopes);

    protected override IPluginInstanceRowStore CreateInstanceRowStore(IServiceScopeFactory scopeFactory) =>
        new GenerationPluginInstanceRowStore(_guard);

    protected override IPluginGenerationGuard CreateGenerationGuard() => _guard;

    protected override IServiceScopeFactory ScopeFactory(IServiceCollection services)
    {
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(_database));
        services.AddSingleton(Substitute.For<IAuditWriter>());
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddScoped(provider => IntegrationSettingsStoreTestFactory.Create(
            provider.GetRequiredService<ReeveDbContext>(), new EphemeralDataProtectionProvider(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<IntegrationSettingsStore>.Instance));
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private void Publish(params Guid[] enabled) =>
        _store.Publish(
            (PluginInstanceConvergence.AggregateType, PluginInstanceState.Build(enabled.Select(id => (id, TypeId, true, 1L)), null)),
            (PluginGrantConvergence.AggregateType, PluginGrantState.Build(
                [new PluginGrant(PluginGrant.BundledRepositoryId, TypeId, [], [], [], DateTimeOffset.UtcNow)], null)));

    private bool Admits(Guid id)
    {
        using var view = _guard.OpenDispatch();
        return view.Admits(id, TypeId, 1);
    }

    [Fact]
    public async Task A_start_requested_inside_a_scope_whose_pin_predates_the_instance_does_not_read_through_that_pin()
    {
        var id = Guid.NewGuid();
        Publish(Guid.NewGuid());
        bool? admittedInStart = null;
        IClusterScope? scopeInStart = null;
        var manager = NewManager(new StubFactory
        {
            Plugin = new StubPlugin { OnStart = _ => { scopeInStart = _scopes.Current; admittedInStart = Admits(id); } },
        });

        using var caller = _scopes.BeginBackground();
        Admits(id).Should().BeFalse("the caller's scope pins the generation before the instance's row");
        Publish(id);
        var result = await manager.StartInstanceWithResultAsync(id, default);

        result.Should().BeOfType<CallResult.Ok>(result.ToString());
        scopeInStart.Should().NotBeSameAs(caller.Scope, "the start is the lane's, not the caller's unit of work");
        admittedInStart.Should().BeTrue("a dispatch check inside the start pins a generation of its own, which holds the row");
        Admits(id).Should().BeFalse("the caller keeps the pin it took");
    }

    [Fact]
    public async Task A_restart_requested_inside_a_roll_turn_raises_its_reload_fence_under_that_turn()
    {
        var id = Guid.NewGuid();
        Publish(id);
        var guard = new RecordingReloadGuard();
        _reloadGuard = guard;
        var manager = NewManager(new StubFactory());
        (await manager.StartInstanceWithResultAsync(id, default)).Should().BeOfType<CallResult.Ok>();

        var turn = await RestartInsideATurnAsync(manager, id);

        guard.Turns.Should().ContainSingle().Which.Should().BeSameAs(turn, "the turn's lease licenses every fence its activation raises");
    }

    private static async Task<PluginRollTurnHandle> RestartInsideATurnAsync(PluginInstanceManager manager, Guid id)
    {
        using var turn = PluginRollAmbientTurn.Begin(TypeId, Guid.NewGuid(), Guid.NewGuid());
        await manager.RestartInstanceAsync(id, default);
        return turn;
    }

    [Fact]
    public async Task A_start_runs_in_a_trace_of_its_own_that_links_to_the_callers()
    {
        using var callerSource = new ActivitySource("lane-context-test-caller-" + Guid.NewGuid().ToString("N"));
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == callerSource.Name || source.Name == PluginLaneTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        var id = Guid.NewGuid();
        Publish(id);
        Activity? inStart = null;
        var manager = NewManager(new StubFactory { Plugin = new StubPlugin { OnStart = _ => inStart = Activity.Current } });

        using var caller = callerSource.StartActivity("caller")!;
        (await manager.StartInstanceWithResultAsync(id, default)).Should().BeOfType<CallResult.Ok>();

        inStart.Should().NotBeNull();
        inStart!.Source.Name.Should().Be(PluginLaneTelemetry.SourceName);
        inStart.TraceId.Should().NotBe(caller.TraceId, "work the plugin starts outlives the request that asked for it");
        inStart.Links.Should().ContainSingle().Which.Context.SpanId.Should().Be(caller.SpanId);
    }

    [Fact]
    public async Task A_failed_start_ends_its_span_as_an_error_that_names_the_result()
    {
        var id = Guid.NewGuid();
        using var listener = LaneListener(id, out var stopped);
        Publish(id);
        var manager = NewManager(new StubFactory
        {
            Plugin = new StubPlugin { OnStart = _ => throw new InvalidOperationException("the device is unreachable") },
        });

        (await manager.StartInstanceWithResultAsync(id, default)).Should().BeOfType<CallResult.Failed>();

        var span = stopped.Should().ContainSingle().Subject;
        span.Status.Should().Be(ActivityStatusCode.Error);
        span.StatusDescription.Should().BeNull("the failure's text comes from plugin code, which spans never carry");
        span.GetTagItem(PluginLaneTelemetry.ResultTag).Should().Be("failed");
    }

    [Fact]
    public async Task A_start_that_runs_ends_its_span_without_an_error()
    {
        var id = Guid.NewGuid();
        using var listener = LaneListener(id, out var stopped);
        Publish(id);
        var manager = NewManager(new StubFactory());

        (await manager.StartInstanceWithResultAsync(id, default)).Should().BeOfType<CallResult.Ok>();

        var span = stopped.Should().ContainSingle().Subject;
        span.Status.Should().Be(ActivityStatusCode.Unset);
        span.GetTagItem(PluginLaneTelemetry.ResultTag).Should().Be("ok");
    }

    private static ActivityListener LaneListener(Guid id, out List<Activity> stopped)
    {
        var ended = new List<Activity>();
        stopped = ended;
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == PluginLaneTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (Equals(activity.GetTagItem("reeve.plugin.instance_id"), id.ToString()))
                    lock (ended) ended.Add(activity);
            },
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private sealed class RecordingReloadGuard : IPluginReloadGuard
    {
        internal List<PluginRollTurnHandle?> Turns { get; } = [];

        public ValueTask<IAsyncDisposable> BeginAsync(Guid instanceId, CancellationToken cancellationToken)
        {
            lock (Turns) Turns.Add(PluginRollAmbientTurn.Current);
            return IPluginReloadGuard.None.BeginAsync(instanceId, cancellationToken);
        }
    }

    private sealed class AmbientScopes : IClusterScopeAccessor
    {
        private static readonly AsyncLocal<AmbientScope?> Ambient = new();

        public IClusterScope? Current => Ambient.Value;

        public IClusterScopeHandle BeginUnitOfWork() => Begin(ClusterScopeKind.UnitOfWork);

        public IClusterScopeHandle BeginBackground() => Begin(ClusterScopeKind.Background);

        private static AmbientScope Begin(ClusterScopeKind kind)
        {
            var scope = new AmbientScope(kind, Ambient.Value);
            Ambient.Value = scope;
            return scope;
        }

        internal sealed class AmbientScope(ClusterScopeKind kind, AmbientScope? parent) : IClusterScope, IClusterScopeHandle
        {
            public ClusterScopeKind Kind => kind;
            public IReadOnlyList<long> Seqs => [];
            public bool CommitRefused => false;
            public bool AcknowledgedAtCommit => false;
            public IGeneration? PinnedGeneration { get; set; }
            public IReadOnlyCollection<DbTransaction> OpenTransactions => [];
            public IClusterScope Scope => this;
            public void Dispose() => Ambient.Value = parent;
        }
    }

    private sealed class PinningGenerations(FakeGenerationStore store, AmbientScopes scopes) : IClusterGenerations
    {
        public IGeneration? Current => store.Current;

        public IGeneration? TryPin() => scopes.Current is AmbientScopes.AmbientScope scope
            ? scope.PinnedGeneration ??= store.TryPin()
            : throw new InvalidOperationException("TryPin needs a live scope");
    }
}
