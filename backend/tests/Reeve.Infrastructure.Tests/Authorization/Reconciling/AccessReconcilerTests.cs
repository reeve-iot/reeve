using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Cluster;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Authorization.Reconciling;

public sealed class AccessReconcilerTests
{
    private static AccessReconciler Reconciler(IAdminPermissionRecheckNotifier recheck, DeviceAccessChangeSource changes) =>
        new(new ReconcileDbContextFactory(Options.Create(new ClusterOptions()), Substitute.For<IServiceProvider>()), recheck, changes,
            NullLogger<AccessReconciler>.Instance);

    private static AccessRows NoRows() => new([], [], [], [], []);

    [Fact]
    public async Task Each_build_has_a_higher_version_than_the_last()
    {
        var reconciler = Reconciler(new AdminPermissionRecheckNotifierProbe(), new DeviceAccessChangeSource());

        var first = await reconciler.BuildAsync(() => Task.FromResult(NoRows()));
        var second = await reconciler.BuildAsync(() => Task.FromResult(NoRows()));

        second.Version.Should().BeGreaterThan(first.Version);
    }

    [Fact]
    public void The_deferred_work_requests_the_admin_recheck_and_tells_access_subscribers()
    {
        var recheck = new AdminPermissionRecheckNotifierProbe();
        var changes = new DeviceAccessChangeSource();
        var told = 0;
        using var subscription = changes.Subscribe(() => told++);
        var reconciler = Reconciler(recheck, changes);
        var state = AccessState.Build(NoRows(), 1);
        var generation = new FakeGenerationStore().Publish((AccessReconciler.Type, state));

        reconciler.ResultOf(state).Deferred!(generation, CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue();

        recheck.Requests.Should().Be(1);
        told.Should().Be(1);
    }

    [Fact]
    public void The_deferred_work_signals_even_when_a_newer_generation_superseded_it()
    {
        var recheck = new AdminPermissionRecheckNotifierProbe();
        var changes = new DeviceAccessChangeSource();
        var told = 0;
        using var subscription = changes.Subscribe(() => told++);
        var reconciler = Reconciler(recheck, changes);
        var store = new FakeGenerationStore();
        var older = AccessState.Build(NoRows(), 1);
        var generation = store.Publish((AccessReconciler.Type, older));
        store.Publish((AccessReconciler.Type, AccessState.Build(NoRows(), 2)));

        reconciler.ResultOf(older).Deferred!(generation, CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue();

        recheck.Requests.Should().Be(1);
        told.Should().Be(1);
    }

    private sealed class AdminPermissionRecheckNotifierProbe : IAdminPermissionRecheckNotifier
    {
        private readonly AdminPermissionRecheckNotifier inner = new();

        public AdminPermissionRecheckNotifierProbe() => inner.Requested += () => Requests++;

        public int Requests { get; private set; }

        public event Action? Requested
        {
            add => inner.Requested += value;
            remove => inner.Requested -= value;
        }

        public void Request() => inner.Request();
    }
}
