using Reeve.Tests.Shared;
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
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster;

public sealed class PluginGrantConvergenceTests : IDisposable
{
    private const string TypeT = "acme-type-t";
    private const string TypeU = "acme-type-u";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private readonly FakePluginConfigView _store = new();
    private readonly FakeRunningGrants _running = new();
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
        var reconciler = new PluginGrantReconciler(
            _running, subscribers ?? Plugins.NoAlertSubscriberGrants.Instance,
            NullLogger<PluginGrantReconciler>.Instance);
        return new PluginGrantConvergence(
            reconciler, _records, NullLogger<PluginGrantConvergence>.Instance);
    }

    private PluginRuntimeRecords Records()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-a");
        var membership = new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>());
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

    private PluginConfig Publish(params PluginGrant[] grants) => _store.Publish(grants: PluginGrantState.Build(grants, null));

    private static PluginGrant Grant(Guid repository, string typeId) => new(repository, typeId, [], [], [], DateTimeOffset.UtcNow);

    private Task<bool> Run(PluginConfig generation) => Convergence().RunAsync(generation, CancellationToken.None).WaitAsync(Bound);

    private async Task Verified(PluginConfig generation)
    {
        (await Run(generation)).Should().BeFalse("the request has not been seen to land");
        (await Run(generation)).Should().BeTrue();
    }

    private static PluginGrant Granting(Guid repository, string typeId, params string[] codes) =>
        new(repository, typeId, codes, [], [], DateTimeOffset.UtcNow);

    [Fact]
    public async Task A_type_whose_reload_has_not_landed_is_still_converged_by_the_change_of_another_types_grant()
    {
        var t = Wired(TypeT, Guid.NewGuid());
        var u = Wired(TypeU, Guid.NewGuid());
        _running.Running.AddRange([t, u]);
        _running.FailingReloads = 1;
        var first = Publish(Granting(t.Grant.RepositoryId, TypeT), Granting(u.Grant.RepositoryId, TypeU, PluginPermissions.DevicesRead));
        (await Run(first)).Should().BeFalse();
        _running.Running.First().Grant.Effective.Codes.Should().NotBeEmpty("the revocation of T has not landed");

        var second = Publish(Granting(t.Grant.RepositoryId, TypeT), Granting(u.Grant.RepositoryId, TypeU, PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound));
        await Verified(second);

        _running.Running.First(r => r.InstanceId == t.InstanceId).Grant.Effective.Codes.Should()
            .BeEmpty("the newer generation names only U, and still takes T onto its row");
    }

    [Fact]
    public async Task Whatever_earlier_runs_left_unfinished_the_last_one_leaves_every_type_on_its_rows()
    {
        var t = Wired(TypeT, Guid.NewGuid());
        var u = Wired(TypeU, Guid.NewGuid());
        var v = Wired("acme-type-v", Guid.NewGuid());
        _running.Running.AddRange([t, u, v]);
        _running.FailingReloads = 2;
        var first = Publish(
            Granting(t.Grant.RepositoryId, TypeT), Granting(u.Grant.RepositoryId, TypeU),
            Granting(v.Grant.RepositoryId, "acme-type-v", PluginPermissions.DevicesRead));
        (await Run(first)).Should().BeFalse();
        _running.Running.Count(r => r.Grant.Effective.Codes.Count > 0).Should().Be(3, "both reloads failed and V already agrees");

        var second = Publish(
            Granting(t.Grant.RepositoryId, TypeT), Granting(u.Grant.RepositoryId, TypeU),
            Granting(v.Grant.RepositoryId, "acme-type-v", PluginPermissions.DevicesRead, PluginPermissions.HttpOutbound));
        await Verified(second);

        _running.Running.Where(r => r.InstanceId != v.InstanceId).Should().NotBeEmpty().And.OnlyContain(
            r => r.Grant.Effective.Codes.Count == 0, "what the first run left unfinished is finished by the next");
    }

    [Fact]
    public async Task Applying_a_grant_generation_starts_the_recovery_waits_over()
    {
        await Run(Publish(Grant(Guid.NewGuid(), TypeT)));

        _running.BackoffResets.Should().Be(1);
    }

    [Fact]
    public async Task A_pass_with_no_named_types_re_checks_every_running_instance()
    {
        var t = Wired(TypeT, Guid.NewGuid());
        var u = Wired(TypeU, Guid.NewGuid());
        _running.Running.AddRange([t, u]);
        var generation = Publish(Grant(t.Grant.RepositoryId, TypeT), Grant(u.Grant.RepositoryId, TypeU));

        await Verified(generation);

        _running.Reloads.Should().BeEquivalentTo(new[] { t.InstanceId, u.InstanceId });
    }

    [Fact]
    public async Task A_pass_judges_the_instance_by_the_generations_rows_and_leaves_an_agreeing_one_alone()
    {
        var t = Wired(TypeT, Guid.NewGuid());
        _running.Running.Add(t);
        var generation = _store.Publish(
            grants: PluginGrantState.Build(
            [new PluginGrant(t.Grant.RepositoryId, TypeT, [PluginPermissions.DevicesRead], [], [], DateTimeOffset.UtcNow)], null));

        await Run(generation);

        _running.Reloads.Should().BeEmpty("the committed row still grants what the instance was wired with");
    }

    [Fact]
    public async Task A_pass_that_failed_leaves_the_work_unfinished()
    {
        var t = Wired(TypeT, Guid.NewGuid());
        _running.Running.Add(t);
        _running.ThrowOnce = true;
        var generation = Publish(Grant(t.Grant.RepositoryId, TypeT));

        (await Run(generation)).Should().BeFalse();
        await Verified(generation);

        _running.Reloads.Should().Equal(t.InstanceId);
    }


    [Fact]
    public async Task A_reload_that_failed_is_issued_again_until_the_instance_agrees_with_the_rows()
    {
        var t = Wired(TypeT, Guid.NewGuid());
        _running.Running.Add(t);
        _running.FailingReloads = 1;
        var generation = Publish(Grant(t.Grant.RepositoryId, TypeT));

        (await Run(generation)).Should().BeFalse();
        _running.Running.Single().Grant.Effective.Matches(PluginEffectiveGrant.AtRequested(Requested())).Should().BeTrue("the failed reload left the wide grant");
        await Verified(generation);

        _running.Reloads.Should().HaveCount(2, "the third run found the instance on the rows and issued nothing");
    }

    [Fact]
    public async Task A_reload_that_is_still_pending_leaves_the_work_unfinished_until_it_lands()
    {
        var t = Wired(TypeT, Guid.NewGuid());
        _running.Running.Add(t);
        _running.PendingPasses = 1;
        var generation = Publish(Grant(t.Grant.RepositoryId, TypeT));

        (await Run(generation)).Should().BeFalse("the reload another request owns has not landed");
        await Verified(generation);

        _running.Running.Single().Grant.Effective.Matches(PluginEffectiveGrant.AtRequested(Requested())).Should().BeFalse();
    }

    [Fact]
    public async Task An_alert_subscriber_whose_rebuild_failed_is_rebuilt_by_the_next_run()
    {
        var requested = Requested();
        var repository = Guid.NewGuid();
        var subscribers = new FakeSubscribers(new PluginGrantSnapshot(TypeT, repository, requested, PluginEffectiveGrant.AtRequested(requested)))
        {
            FailingRebuilds = 1,
        };
        var generation = Publish(Grant(repository, TypeT));

        var convergence = Convergence(subscribers);
        (await convergence.RunAsync(generation, CancellationToken.None).WaitAsync(Bound)).Should().BeFalse();
        subscribers.Rebuilds.Should().Be(1);
        subscribers.Withdrawn.Should().BeTrue("a failed rebuild leaves the subscriber withdrawn");
        (await convergence.RunAsync(generation, CancellationToken.None).WaitAsync(Bound)).Should().BeTrue();

        subscribers.Rebuilds.Should().Be(2);
        subscribers.Withdrawn.Should().BeFalse();
    }

    [Fact]
    public async Task A_provisional_grant_that_stays_unresolved_leaves_the_work_unfinished_until_it_resolves()
    {
        var requested = PluginManifestPermissions.Empty;
        var resolutions = 0;
        var provisional = new PluginGrantSnapshot(TypeT, PluginGrant.BundledRepositoryId, requested, PluginEffectiveGrant.AtRequested(requested),
            ResolveProvisionalAsync: _ => ++resolutions == 1
                ? throw new InvalidOperationException("resolver unavailable")
                : Task.FromResult((RepositoryId: Guid.NewGuid(), Requested: requested)));
        _running.Running.Add(new RunningPluginGrant(Guid.NewGuid(), provisional));
        var generation = Publish();

        (await Run(generation)).Should().BeFalse();
        await Verified(generation);

        resolutions.Should().Be(2, "the second pass resolved it and reloaded it onto a resolved grant, so the third resolves nothing");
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
        (await run).Should().BeFalse("the request has not been seen to land");

        _running.Reloads.Should().Equal(t.InstanceId);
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
