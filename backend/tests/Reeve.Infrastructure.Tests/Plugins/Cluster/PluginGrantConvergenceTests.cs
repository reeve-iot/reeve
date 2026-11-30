using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster;

public sealed class PluginGrantConvergenceTests : IDisposable
{
    private const string TypeT = "acme-type-t";
    private const string TypeU = "acme-type-u";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(15);

    private readonly FakeGenerationStore _store = new();
    private readonly FakeRunningGrants _running = new();
    private readonly TimerLog _time = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly PluginRegistry _registry = new(
        new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]),
        timeProvider: TimeProvider.System,
        bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
    private PluginRuntimeRecords _records;

    public PluginGrantConvergenceTests()
    {
        _records = Records();
        _records.MarkBootFinished();
    }

    public void Dispose() => _stopping.Dispose();

    private PluginGrantConvergence Convergence(bool safeMode = false, IAlertSubscriberGrants? subscribers = null)
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(_stopping.Token);
        var reconciler = new PluginGrantReconciler(
            _running, new NoArmedTriggers(), subscribers ?? Plugins.NoAlertSubscriberGrants.Instance,
            NullLogger<PluginGrantReconciler>.Instance);
        return new PluginGrantConvergence(
            reconciler, _records, new SafeModeState(safeMode, safeMode ? "test" : null), Options.Create(new PluginsOptions()), _time,
            NullLogger<PluginGrantConvergence>.Instance, lifetime);
    }

    private PluginRuntimeRecords Records()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-a");
        var membership = new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Plugins.Mqtt.IReplicaIdentity>());
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(_stopping.Token);
        return new PluginRuntimeRecords(
            _registry, new NativeBootLedger(), new SafeModeState(false, null), identity, membership,
            Substitute.For<ISystemClock>(), lifetime);
    }

    private static PluginManifestPermissions Requested() =>
        new([PluginPermissions.DevicesRead], Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());

    private static RunningPluginGrant Wired(string typeId, Guid instanceId)
    {
        var requested = Requested();
        return new RunningPluginGrant(instanceId,
            new PluginGrantSnapshot(typeId, Guid.NewGuid(), requested, PluginEffectiveGrant.AtRequested(requested)));
    }

    private FakeGeneration Publish(params PluginGrant[] grants) => _store.Publish(("plugin_grant", PluginGrantState.Build(grants, null)));

    private static PluginGrant Grant(Guid repository, string typeId) => new(repository, typeId, [], [], [], DateTimeOffset.UtcNow);

    private Task Run(FakeGeneration generation, CancellationToken? superseded = null) =>
        Convergence().RunAsync(generation, superseded ?? CancellationToken.None);

    private async Task Verified(Task run)
    {
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);
        run.IsCompleted.Should().BeFalse("the request has not been seen to land");
        _time.Advance(RetryDelay);
        await run.WaitAsync(Bound);
    }

    private static PluginGrant Granting(Guid repository, string typeId, params string[] codes) =>
        new(repository, typeId, codes, [], [], DateTimeOffset.UtcNow);

    [Fact]
    public async Task A_type_whose_reload_has_not_landed_is_still_converged_when_another_types_grant_supersedes_the_walk()
    {
        var t = Wired(TypeT, Guid.NewGuid());
        var u = Wired(TypeU, Guid.NewGuid());
        _running.Running.AddRange([t, u]);
        _running.FailingReloads = 1;
        var first = Publish(Granting(t.Grant.RepositoryId, TypeT), Granting(u.Grant.RepositoryId, TypeU, PluginPermissions.DevicesRead));
        using var firstSuperseded = new CancellationTokenSource();
        var firstRun = Run(first, firstSuperseded.Token);
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);
        _running.Running.First().Grant.Effective.Codes.Should().NotBeEmpty("the revocation of T has not landed");

        var second = Publish(Granting(t.Grant.RepositoryId, TypeT), Granting(u.Grant.RepositoryId, TypeU, PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound));
        await firstSuperseded.CancelAsync();
        await firstRun.WaitAsync(Bound);
        await Verified(Run(second));

        _running.Running.First(r => r.InstanceId == t.InstanceId).Grant.Effective.Codes.Should()
            .BeEmpty("the newer generation names only U, and still takes T onto its row");
    }

    [Fact]
    public async Task Whatever_walks_are_cancelled_by_newer_generations_the_last_one_leaves_every_type_on_its_rows()
    {
        var t = Wired(TypeT, Guid.NewGuid());
        var u = Wired(TypeU, Guid.NewGuid());
        var v = Wired("acme-type-v", Guid.NewGuid());
        _running.Running.AddRange([t, u, v]);
        _running.FailingReloads = 2;
        var first = Publish(
            Granting(t.Grant.RepositoryId, TypeT), Granting(u.Grant.RepositoryId, TypeU),
            Granting(v.Grant.RepositoryId, "acme-type-v", PluginPermissions.DevicesRead));
        using var firstSuperseded = new CancellationTokenSource();
        var firstRun = Run(first, firstSuperseded.Token);
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);
        _running.Running.Count(r => r.Grant.Effective.Codes.Count > 0).Should().Be(3, "both reloads failed and V already agrees");

        var second = Publish(
            Granting(t.Grant.RepositoryId, TypeT), Granting(u.Grant.RepositoryId, TypeU),
            Granting(v.Grant.RepositoryId, "acme-type-v", PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound));
        await firstSuperseded.CancelAsync();
        await firstRun.WaitAsync(Bound);
        await Verified(Run(second));

        _running.Running.Where(r => r.InstanceId != v.InstanceId).Should().NotBeEmpty().And.OnlyContain(
            r => r.Grant.Effective.Codes.Count == 0, "what the cancelled walk left unsettled is settled by the one that cancelled it");
    }

    [Fact]
    public async Task Applying_a_grant_generation_starts_the_recovery_waits_over_and_safe_mode_applies_none()
    {
        await Convergence(safeMode: true).RunAsync(Publish(Grant(Guid.NewGuid(), TypeT)), CancellationToken.None).WaitAsync(Bound);
        _running.BackoffResets.Should().Be(0);

        await Run(Publish(Grant(Guid.NewGuid(), TypeT))).WaitAsync(Bound);

        _running.BackoffResets.Should().Be(1);
    }

    [Fact]
    public async Task A_pass_with_no_named_types_re_checks_every_running_instance()
    {
        var t = Wired(TypeT, Guid.NewGuid());
        var u = Wired(TypeU, Guid.NewGuid());
        _running.Running.AddRange([t, u]);
        var generation = Publish(Grant(t.Grant.RepositoryId, TypeT), Grant(u.Grant.RepositoryId, TypeU));

        await Verified(Run(generation));

        _running.Reloads.Should().BeEquivalentTo(new[] { t.InstanceId, u.InstanceId });
    }

    [Fact]
    public async Task A_pass_judges_the_instance_by_the_generations_rows_and_leaves_an_agreeing_one_alone()
    {
        var t = Wired(TypeT, Guid.NewGuid());
        _running.Running.Add(t);
        var generation = _store.Publish(("plugin_grant", PluginGrantState.Build(
            [new PluginGrant(t.Grant.RepositoryId, TypeT, [PluginPermissions.DevicesRead], [], [], DateTimeOffset.UtcNow)], null)));

        await Run(generation).WaitAsync(Bound);

        _running.Reloads.Should().BeEmpty("the committed row still grants what the instance was wired with");
    }

    [Fact]
    public async Task A_pass_that_failed_is_walked_again_after_the_retry_delay()
    {
        var t = Wired(TypeT, Guid.NewGuid());
        _running.Running.Add(t);
        _running.ThrowOnce = true;
        var generation = Publish(Grant(t.Grant.RepositoryId, TypeT));

        var run = Run(generation);
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);
        run.IsCompleted.Should().BeFalse();
        _time.Advance(RetryDelay);
        await _time.TimerWithDue(RetryDelay * 2).WaitAsync(Bound);
        _time.Advance(RetryDelay * 2);
        await run.WaitAsync(Bound);

        _running.Reloads.Should().Equal(t.InstanceId);
    }


    [Fact]
    public async Task A_reload_that_failed_is_issued_again_until_the_instance_agrees_with_the_rows()
    {
        var t = Wired(TypeT, Guid.NewGuid());
        _running.Running.Add(t);
        _running.FailingReloads = 1;
        var generation = Publish(Grant(t.Grant.RepositoryId, TypeT));

        var run = Run(generation);
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);
        _running.Reloads.Should().HaveCount(1);
        _running.Running.Single().Grant.Effective.Matches(PluginEffectiveGrant.AtRequested(Requested())).Should().BeTrue("the failed reload left the wide grant");
        _time.Advance(RetryDelay);
        await _time.TimerWithDue(RetryDelay * 2).WaitAsync(Bound);
        _running.Reloads.Should().HaveCount(2, "the second pass issued the reload again");
        _time.Advance(RetryDelay * 2);
        await run.WaitAsync(Bound);

        _running.Reloads.Should().HaveCount(2, "the third pass found the instance on the rows and issued nothing");
    }

    [Fact]
    public async Task A_reload_that_is_still_pending_keeps_the_walk_going_until_it_lands()
    {
        var t = Wired(TypeT, Guid.NewGuid());
        _running.Running.Add(t);
        _running.PendingPasses = 1;
        var generation = Publish(Grant(t.Grant.RepositoryId, TypeT));

        var run = Run(generation);
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);
        _time.Advance(RetryDelay);
        await _time.TimerWithDue(RetryDelay * 2).WaitAsync(Bound);
        run.IsCompleted.Should().BeFalse("the reload another request owns has not landed, so a pass that found it pending is not the last");
        _time.Advance(RetryDelay * 2);
        await run.WaitAsync(Bound);

        _running.Running.Single().Grant.Effective.Matches(PluginEffectiveGrant.AtRequested(Requested())).Should().BeFalse();
    }

    [Fact]
    public async Task An_alert_subscriber_whose_rebuild_failed_is_rebuilt_again_after_the_retry_delay()
    {
        var requested = Requested();
        var repository = Guid.NewGuid();
        var subscribers = new FakeSubscribers(new PluginGrantSnapshot(TypeT, repository, requested, PluginEffectiveGrant.AtRequested(requested)))
        {
            FailingRebuilds = 1,
        };
        var generation = Publish(Grant(repository, TypeT));

        var run = Convergence(subscribers: subscribers).RunAsync(generation, CancellationToken.None);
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
    public async Task A_provisional_grant_that_stays_unresolved_is_walked_again_until_it_resolves()
    {
        var requested = PluginManifestPermissions.Empty;
        var resolutions = 0;
        var provisional = new PluginGrantSnapshot(TypeT, PluginGrant.BundledRepositoryId, requested, PluginEffectiveGrant.AtRequested(requested),
            ResolveProvisionalAsync: _ => ++resolutions == 1
                ? throw new InvalidOperationException("resolver unavailable")
                : Task.FromResult((RepositoryId: Guid.NewGuid(), Requested: requested)));
        _running.Running.Add(new RunningPluginGrant(Guid.NewGuid(), provisional));
        var generation = Publish();

        var run = Run(generation);
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);
        _time.Advance(RetryDelay);
        await _time.TimerWithDue(RetryDelay * 2).WaitAsync(Bound);
        _time.Advance(RetryDelay * 2);
        await run.WaitAsync(Bound);

        resolutions.Should().Be(2, "the second pass resolved it and reloaded it onto a resolved grant, so the third resolves nothing");
    }

    [Fact]
    public async Task A_generation_superseded_while_it_waits_to_retry_checks_nothing_more()
    {
        var t = Wired(TypeT, Guid.NewGuid());
        _running.Running.Add(t);
        _running.ThrowOnce = true;
        var generation = Publish(Grant(t.Grant.RepositoryId, TypeT));
        using var superseded = new CancellationTokenSource();

        var run = Run(generation, superseded.Token);
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);
        await superseded.CancelAsync();
        await run.WaitAsync(Bound);

        _running.Reloads.Should().BeEmpty("a newer generation walks every facade against its own rows");
    }

    [Fact]
    public async Task Safe_mode_applies_nothing()
    {
        var t = Wired(TypeT, Guid.NewGuid());
        _running.Running.Add(t);
        var generation = Publish(Grant(t.Grant.RepositoryId, TypeT));

        await Convergence(safeMode: true).RunAsync(generation, CancellationToken.None).WaitAsync(Bound);

        _running.Reloads.Should().BeEmpty();
    }

    [Fact]
    public async Task Nothing_is_applied_before_boot_has_finished()
    {
        _records = Records();
        var t = Wired(TypeT, Guid.NewGuid());
        _running.Running.Add(t);
        var generation = Publish(Grant(t.Grant.RepositoryId, TypeT));

        var run = Run(generation);
        run.IsCompleted.Should().BeFalse();
        _running.Reloads.Should().BeEmpty();

        _records.MarkBootFinished();
        await Verified(run);

        _running.Reloads.Should().Equal(t.InstanceId);
    }

    private sealed class NoArmedTriggers : IArmedTriggerGrants
    {
        public IReadOnlyList<ArmedTriggerGrant> ArmedGrants() => [];

        public void RequestRearm(ArmedTriggerGrant seen)
        {
        }
    }

    private sealed class FakeRunningGrants : IRunningPluginGrants
    {
        public List<RunningPluginGrant> Running { get; } = [];
        public List<Guid> Reloads { get; } = [];
        public bool ThrowOnce { get; set; }
        public int BackoffResets { get; private set; }

        public void ResetRecoveryBackoffs() => BackoffResets++;

        public int FailingReloads { get; set; }

        public int PendingPasses { get; set; }

        public IReadOnlyList<RunningPluginGrant> RunningGrants()
        {
            if (ThrowOnce)
            {
                ThrowOnce = false;
                throw new InvalidOperationException("the running set is unavailable");
            }

            return Running.ToArray();
        }

        public bool TryRequestReloadForGrant(Guid instanceId, PluginEffectiveGrant current, out Task<PluginInstanceManager.LaneAnswer> completion)
        {
            if (PendingPasses > 0)
            {
                PendingPasses--;
                completion = Task.FromResult(
                    new PluginInstanceManager.LaneAnswer(new CallResult.NotApplicable(), PluginInstanceManager.AnswerThrow.None, null));
                return false;
            }

            Reloads.Add(instanceId);
            if (FailingReloads > 0)
            {
                FailingReloads--;
                completion = Task.FromResult(
                    new PluginInstanceManager.LaneAnswer(new CallResult.Failed("pre-flight refused", null), PluginInstanceManager.AnswerThrow.None, null));
                return true;
            }

            var index = Running.FindIndex(r => r.InstanceId == instanceId);
            if (index >= 0)
                Running[index] = Running[index] with { Grant = Running[index].Grant with { Effective = current, ResolveProvisionalAsync = null } };
            completion = Task.FromResult(
                new PluginInstanceManager.LaneAnswer(new CallResult.Ok("1.0.0"), PluginInstanceManager.AnswerThrow.None, null));
            return true;
        }
    }

    private sealed class FakeSubscribers(PluginGrantSnapshot wired) : IAlertSubscriberGrants
    {
        private PluginGrantSnapshot _grant = wired;

        public int FailingRebuilds { get; set; }
        public int Rebuilds { get; private set; }
        public bool Withdrawn { get; private set; }

        public IReadOnlyList<AlertSubscriberGrant> SubscriberGrants() => [new AlertSubscriberGrant("acme-alerts", _grant, Withdrawn)];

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
