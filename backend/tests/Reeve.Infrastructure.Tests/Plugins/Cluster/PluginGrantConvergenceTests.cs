using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster;

public sealed class PluginGrantConvergenceTests : IDisposable
{
    private const string TypeT = "acme-type-t";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(15);

    private readonly FakeGenerationStore _store = new();
    private readonly Reeve.Infrastructure.Plugins.Pools.Supervision.IPooledInstances _pooled =
        Substitute.For<Reeve.Infrastructure.Plugins.Pools.Supervision.IPooledInstances>();
    private readonly TimerLog _time = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly PluginRegistry _registry = new(
        new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]));
    private PluginRuntimeRecords _records;

    public PluginGrantConvergenceTests()
    {
        _records = Records();
        _records.MarkBootFinished();
    }

    public void Dispose() => _stopping.Dispose();

    private PluginGrantConvergence Convergence(IAlertSubscriberGrants? subscribers = null)
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(_stopping.Token);
        var reconciler = new PluginGrantReconciler(
            subscribers ?? Plugins.NoAlertSubscriberGrants.Instance,
            NullLogger<PluginGrantReconciler>.Instance);
        return new PluginGrantConvergence(
            reconciler, _pooled, _records, Options.Create(new PluginsOptions()), _time,
            NullLogger<PluginGrantConvergence>.Instance, lifetime);
    }

    private PluginRuntimeRecords Records()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-a");
        var membership = new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>());
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(_stopping.Token);
        return new PluginRuntimeRecords(
            _registry, new NativeBootLedger(), identity, membership,
            Substitute.For<ISystemClock>(), lifetime);
    }

    private static PluginManifestPermissions Requested() =>
        new([PluginPermissions.DevicesRead], Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());

    private static FakeSubscribers Subscribed(int failingRebuilds = 0)
    {
        var requested = Requested();
        return new FakeSubscribers(new PluginGrantSnapshot(TypeT, Guid.NewGuid(), requested, PluginEffectiveGrant.AtRequested(requested)))
        {
            FailingRebuilds = failingRebuilds,
        };
    }

    private FakeGeneration Publish(params PluginGrant[] grants) => _store.Publish(("plugin_grant", PluginGrantState.Build(grants, null)));

    private static PluginGrant Grant(Guid repository, string typeId) => new(repository, typeId, [], [], [], DateTimeOffset.UtcNow);

    [Fact]
    public async Task Applying_a_grant_generation_starts_the_waits_of_the_pool_supervisors_over()
    {
        await Convergence().RunAsync(Publish(Grant(Guid.NewGuid(), TypeT)), CancellationToken.None).WaitAsync(Bound);

        _pooled.Received(1).ResetBackoffs();
    }

    [Fact]
    public async Task A_pass_leaves_an_alert_subscriber_alone_that_agrees_with_the_rows_of_the_generation()
    {
        var subscribers = Subscribed();
        var generation = Publish(new PluginGrant(
            subscribers.RepositoryId, TypeT, [PluginPermissions.DevicesRead], [], [], DateTimeOffset.UtcNow));

        await Convergence(subscribers).RunAsync(generation, CancellationToken.None).WaitAsync(Bound);

        subscribers.Rebuilds.Should().Be(0, "the committed row still grants what the subscriber was wired with");
    }

    [Fact]
    public async Task A_pass_that_failed_is_walked_again_after_the_retry_delay()
    {
        var subscribers = Subscribed();
        subscribers.ThrowOnce = true;
        var run = Convergence(subscribers).RunAsync(Publish(Grant(subscribers.RepositoryId, TypeT)), CancellationToken.None);
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);
        run.IsCompleted.Should().BeFalse();

        _time.Advance(RetryDelay);
        await run.WaitAsync(Bound);

        subscribers.Rebuilds.Should().Be(1);
    }

    [Fact]
    public async Task An_alert_subscriber_whose_rebuild_failed_is_rebuilt_again_after_the_retry_delay()
    {
        var subscribers = Subscribed(failingRebuilds: 1);

        var run = Convergence(subscribers).RunAsync(Publish(Grant(subscribers.RepositoryId, TypeT)), CancellationToken.None);
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);
        subscribers.Rebuilds.Should().Be(1);
        subscribers.Withdrawn.Should().BeTrue("a failed rebuild leaves the subscriber withdrawn");
        run.IsCompleted.Should().BeFalse();
        _time.Advance(RetryDelay);
        await run.WaitAsync(Bound);

        subscribers.Rebuilds.Should().Be(2);
        subscribers.Withdrawn.Should().BeFalse();
    }

    [Fact]
    public async Task A_generation_superseded_while_it_waits_to_retry_checks_nothing_more()
    {
        var subscribers = Subscribed(failingRebuilds: 1);
        using var superseded = new CancellationTokenSource();

        var run = Convergence(subscribers).RunAsync(Publish(Grant(subscribers.RepositoryId, TypeT)), superseded.Token);
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);
        await superseded.CancelAsync();
        await run.WaitAsync(Bound);

        subscribers.Rebuilds.Should().Be(1, "a newer generation walks every facade against its own rows");
    }

    [Fact]
    public async Task Nothing_is_applied_before_boot_has_finished()
    {
        _records = Records();
        var subscribers = Subscribed();

        var run = Convergence(subscribers).RunAsync(Publish(Grant(subscribers.RepositoryId, TypeT)), CancellationToken.None);
        run.IsCompleted.Should().BeFalse();
        subscribers.Rebuilds.Should().Be(0);
        _pooled.DidNotReceive().ResetBackoffs();

        _records.MarkBootFinished();
        await run.WaitAsync(Bound);

        subscribers.Rebuilds.Should().Be(1);
    }

    private sealed class FakeSubscribers(PluginGrantSnapshot wired) : IAlertSubscriberGrants
    {
        private PluginGrantSnapshot _grant = wired;

        public Guid RepositoryId => wired.RepositoryId;
        public bool ThrowOnce { get; set; }
        public int FailingRebuilds { get; set; }
        public int Rebuilds { get; private set; }
        public bool Withdrawn { get; private set; }

        public IReadOnlyList<AlertSubscriberGrant> SubscriberGrants()
        {
            if (ThrowOnce)
            {
                ThrowOnce = false;
                throw new InvalidOperationException("the subscribers could not be read");
            }

            return [new AlertSubscriberGrant("acme-alerts", _grant, Withdrawn)];
        }

        public Task<AlertSubscriberRebuild> RebuildForGrantAsync(AlertSubscriberGrant seen, CancellationToken cancellationToken)
        {
            Rebuilds++;
            if (FailingRebuilds > 0)
            {
                FailingRebuilds--;
                Withdrawn = true;
                return Task.FromResult(AlertSubscriberRebuild.Failed);
            }

            Withdrawn = false;
            _grant = _grant with { Effective = PluginEffectiveGrant.Resolve(
                _grant.RepositoryId, _grant.Requested, (Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>())) };
            return Task.FromResult(AlertSubscriberRebuild.Rebuilt);
        }
    }
}
