using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginGrantReconcilerTests
{
    private const string TypeT = "acme-type-t";
    private const string TypeU = "acme-type-u";

    private readonly FakeRunningGrants running = new();
    private readonly FakeGrantStore store = new();

    private PluginGrantReconciler Sut()
        => new(running, NoArmedTriggers.Instance, NoAlertSubscriberGrants.Instance, NullLogger<PluginGrantReconciler>.Instance);

    private sealed class NoArmedTriggers : IArmedTriggerGrants
    {
        public static readonly NoArmedTriggers Instance = new();

        public IReadOnlyList<ArmedTriggerGrant> ArmedGrants() => [];

        public void RequestRearm(ArmedTriggerGrant seen)
        {
        }
    }

    private static PluginManifestPermissions Requested(params string[] codes)
        => new(codes, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());

    private static RunningPluginGrant Stale(string typeId, Guid instanceId, PluginManifestPermissions requested)
        => new(instanceId, new PluginGrantSnapshot(typeId, Guid.NewGuid(), requested,
            PluginEffectiveGrant.AtRequested(requested)));

    private RunningPluginGrant Current(string typeId, Guid instanceId, PluginManifestPermissions requested)
    {
        var repositoryId = Guid.NewGuid();
        return new(instanceId, new PluginGrantSnapshot(typeId, repositoryId, requested,
            PluginEffectiveGrant.Resolve(repositoryId, requested, store.RowFor(typeId))));
    }

    private void RevokeEverything(string typeId) =>
        store.Rows[typeId] = ([], Array.Empty<string>(), Array.Empty<string>());

    [Fact]
    public async Task A_pass_reloads_every_stale_instance_of_every_type_and_leaves_current_ones_alone()
    {
        var requested = Requested(PluginPermissions.DevicesRead);
        RevokeEverything(TypeT);
        RevokeEverything(TypeU);
        var staleT = Stale(TypeT, Guid.NewGuid(), requested);
        var currentT = Current(TypeT, Guid.NewGuid(), requested);
        var staleU = Stale(TypeU, Guid.NewGuid(), requested);
        running.Running.AddRange([staleT, currentT, staleU]);

        await Sut().PassAsync(store, CancellationToken.None);

        running.Reloads.Select(r => r.InstanceId).Should().BeEquivalentTo([staleT.InstanceId, staleU.InstanceId],
            "the walk covers every type, and an instance already on the row is left alone");
    }

    [Fact]
    public async Task A_pass_over_a_generations_rows_reloads_what_those_rows_contradict_and_not_what_the_table_says()
    {
        var requested = Requested(PluginPermissions.DevicesRead);
        RevokeEverything(TypeT);
        var stale = Stale(TypeT, Guid.NewGuid(), requested);
        running.Running.Add(stale);
        var committed = new RowsOf(PluginPermissions.DevicesRead);

        var pass = await Sut().PassAsync(committed, CancellationToken.None);

        pass.Reloaded.Should().Be(0, "the committed rows still grant what the instance was wired with, whatever the table says now");
        running.Reloads.Should().BeEmpty();
    }

    [Fact]
    public async Task A_provisional_grant_that_stays_unresolved_asks_for_another_pass()
    {
        var requested = PluginManifestPermissions.Empty;
        var fallback = new PluginGrantSnapshot(TypeT, Reeve.Domain.Entities.PluginGrant.BundledRepositoryId,
            requested, PluginEffectiveGrant.AtRequested(requested),
            ResolveProvisionalAsync: _ => throw new InvalidOperationException("resolver unavailable"));
        running.Running.Add(new RunningPluginGrant(Guid.NewGuid(), fallback));

        var failing = await Sut().PassAsync(store, CancellationToken.None);

        failing.Unsettled.Should().BeTrue("nothing else retries resolution, so the convergence walks again");
    }

    [Fact]
    public async Task A_pass_that_issued_a_reload_is_unsettled_until_a_later_pass_finds_the_instance_on_the_row()
    {
        var requested = Requested(PluginPermissions.DevicesRead);
        RevokeEverything(TypeT);
        running.Running.Add(Stale(TypeT, Guid.NewGuid(), requested));

        var issuing = await Sut().PassAsync(store, CancellationToken.None);
        var verifying = await Sut().PassAsync(store, CancellationToken.None);

        issuing.Reloaded.Should().Be(1);
        issuing.Unsettled.Should().BeTrue("a reload can still fail after it is issued, and nothing else retries it");
        verifying.Unsettled.Should().BeFalse("the instance now holds what the rows grant");
        verifying.Reloaded.Should().Be(0);
    }

    [Fact]
    public async Task A_reload_the_lane_already_holds_leaves_the_pass_unsettled_without_issuing_another()
    {
        var requested = Requested(PluginPermissions.DevicesRead);
        RevokeEverything(TypeT);
        running.Running.Add(Stale(TypeT, Guid.NewGuid(), requested));
        running.Pending = true;

        var pass = await Sut().PassAsync(store, CancellationToken.None);

        pass.Reloaded.Should().Be(0);
        pass.Unsettled.Should().BeTrue("the instance still disagrees with the rows, and the pending reload may yet fail");
    }

    private sealed class RowsOf(params string[] codes) : IPluginGrantStore
    {
        public Task<(IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes, IReadOnlyCollection<string> Hosts)?> LoadAsync(
            Guid repositoryId, string pluginTypeId, CancellationToken ct) =>
            Task.FromResult<(IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes, IReadOnlyCollection<string> Hosts)?>(
                (codes, Array.Empty<string>(), Array.Empty<string>()));
    }

    [Fact]
    public async Task A_provisional_trigger_retries_resolution_each_sweep_and_rearms_after_resolution()
    {
        var repositoryId = Guid.NewGuid();
        var requested = PluginManifestPermissions.Empty;
        store.RequireRepositoryRows = true;
        store.RepositoryRows[(Reeve.Domain.Entities.PluginGrant.BundledRepositoryId, TypeT)] = ([], [], []);
        store.RepositoryRows[(repositoryId, TypeT)] = ([PluginPermissions.DevicesRead], [], []);
        var attempts = 0;
        var fallback = new PluginGrantSnapshot(TypeT, Reeve.Domain.Entities.PluginGrant.BundledRepositoryId,
            requested, PluginEffectiveGrant.AtRequested(PluginManifestPermissions.Empty),
            ResolveProvisionalAsync: _ =>
            {
                attempts++;
                if (attempts == 1) throw new InvalidOperationException("resolver unavailable");
                return Task.FromResult((repositoryId, requested));
            });
        var armed = new FakeArmedTriggers(new ArmedTriggerGrant(Guid.NewGuid(), fallback));
        var reconciler = new PluginGrantReconciler(running, armed, NoAlertSubscriberGrants.Instance,
            NullLogger<PluginGrantReconciler>.Instance);

        await reconciler.PassAsync(store, CancellationToken.None);
        armed.Requests.Should().BeEmpty("the bundled identity still agrees with its empty grant while resolution fails");
        await reconciler.PassAsync(store, CancellationToken.None);
        await reconciler.PassAsync(store, CancellationToken.None);

        attempts.Should().Be(2, "after recovery the retry requests a re-arm, so the following sweep sees the replacement arm");
        armed.Requests.Should().ContainSingle();
        armed.Requests[0].Grant.RepositoryId.Should().Be(Reeve.Domain.Entities.PluginGrant.BundledRepositoryId,
            "the lane is asked to replace the exact fallback arm it compared");
    }

    [Fact]
    public async Task A_provisional_instance_retries_resolution_and_reloads_on_the_resolved_grant()
    {
        var repositoryId = Guid.NewGuid();
        var requested = Requested(PluginPermissions.DevicesRead);
        store.RequireRepositoryRows = true;
        store.RepositoryRows[(repositoryId, TypeT)] = ([PluginPermissions.DevicesRead], [], []);
        var attempts = 0;
        var provisional = new PluginGrantSnapshot(TypeT, Reeve.Domain.Entities.PluginGrant.BundledRepositoryId,
            PluginManifestPermissions.Empty, PluginEffectiveGrant.AtRequested(PluginManifestPermissions.Empty),
            ResolveProvisionalAsync: _ =>
            {
                attempts++;
                if (attempts == 1) throw new InvalidOperationException("resolver unavailable");
                return Task.FromResult((repositoryId, requested));
            });
        var instance = new RunningPluginGrant(Guid.NewGuid(), provisional);
        running.Running.Add(instance);
        var reconciler = Sut();

        await reconciler.PassAsync(store, CancellationToken.None);
        running.Reloads.Should().BeEmpty("an unresolved instance stays on its empty provisional grant");
        await reconciler.PassAsync(store, CancellationToken.None);

        attempts.Should().Be(2);
        running.Reloads.Should().ContainSingle().Which.Should().Match<(Guid InstanceId, PluginEffectiveGrant Current)>(
            reload => reload.InstanceId == instance.InstanceId
                && reload.Current.Codes.Contains(PluginPermissions.DevicesRead));
    }

    [Fact]
    public async Task A_provisional_instance_resolved_to_empty_is_reloaded_to_leave_provisional_state()
    {
        var repositoryId = Guid.NewGuid();
        store.RequireRepositoryRows = true;
        store.RepositoryRows[(repositoryId, TypeT)] = ([], [], []);
        var snapshot = new PluginGrantSnapshot(TypeT, Reeve.Domain.Entities.PluginGrant.BundledRepositoryId,
            PluginManifestPermissions.Empty, PluginEffectiveGrant.AtRequested(PluginManifestPermissions.Empty),
            ResolveProvisionalAsync: _ => Task.FromResult((repositoryId, PluginManifestPermissions.Empty)));
        var instance = new RunningPluginGrant(Guid.NewGuid(), snapshot);
        running.Running.Add(instance);

        var count = await Sut().PassAsync(store, CancellationToken.None);

        count.Reloaded.Should().Be(1);
        running.Reloads.Should().ContainSingle().Which.Current.Codes.Should().BeEmpty();
    }

    [Fact]
    public async Task Provisional_resolution_is_attempted_once_per_type_per_pass_and_warns_once_until_recovery()
    {
        var repositoryId = Guid.NewGuid();
        var requested = Requested(PluginPermissions.DevicesRead);
        var attempts = 0;
        var snapshot = new PluginGrantSnapshot(TypeT, Reeve.Domain.Entities.PluginGrant.BundledRepositoryId,
            PluginManifestPermissions.Empty, PluginEffectiveGrant.AtRequested(PluginManifestPermissions.Empty),
            ResolveProvisionalAsync: _ =>
            {
                attempts++;
                if (attempts == 3)
                    return Task.FromResult((repositoryId, requested));
                throw new InvalidOperationException("resolver unavailable");
            });
        running.Running.AddRange([
            new RunningPluginGrant(Guid.NewGuid(), snapshot),
            new RunningPluginGrant(Guid.NewGuid(), snapshot)]);
        var logger = new RecordingLogger();
        var reconciler = new PluginGrantReconciler(running, NoArmedTriggers.Instance, NoAlertSubscriberGrants.Instance,
            logger);

        await reconciler.PassAsync(store, CancellationToken.None);
        await reconciler.PassAsync(store, CancellationToken.None);

        attempts.Should().Be(2, "each pass retries once for the shared plugin type");
        logger.Records.Count(record => record.Level == LogLevel.Warning).Should().Be(1);

        await reconciler.PassAsync(store, CancellationToken.None);
        attempts.Should().Be(3);
        logger.Records.Count(record => record.Level == LogLevel.Warning).Should().Be(1,
            "a successful resolution clears the unresolved state");

        await reconciler.PassAsync(store, CancellationToken.None);
        attempts.Should().Be(4);
        logger.Records.Count(record => record.Level == LogLevel.Warning).Should().Be(2,
            "a later failure starts a new unresolved state and warns again");
    }

    [Fact]
    public async Task Provisional_resolution_cancellation_propagates_without_a_failure_warning()
    {
        using var cancellation = new CancellationTokenSource();
        var snapshot = new PluginGrantSnapshot(TypeT, Reeve.Domain.Entities.PluginGrant.BundledRepositoryId,
            PluginManifestPermissions.Empty, PluginEffectiveGrant.AtRequested(PluginManifestPermissions.Empty),
            ResolveProvisionalAsync: ct =>
            {
                cancellation.Cancel();
                return Task.FromCanceled<(Guid, PluginManifestPermissions)>(ct);
            });
        running.Running.Add(new RunningPluginGrant(Guid.NewGuid(), snapshot));
        var logger = new RecordingLogger();
        var reconciler = new PluginGrantReconciler(running, NoArmedTriggers.Instance, NoAlertSubscriberGrants.Instance,
            logger);

        await reconciler.Invoking(s => s.PassAsync(store, cancellation.Token)).Should().ThrowAsync<OperationCanceledException>();
        logger.Records.Should().NotContain(record => record.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task A_provisional_trigger_still_compares_its_bundled_identity_when_resolution_fails()
    {
        var requested = Requested(PluginPermissions.DevicesRead);
        store.Rows[TypeT] = ([], Array.Empty<string>(), Array.Empty<string>());
        var snapshot = new PluginGrantSnapshot(TypeT, Reeve.Domain.Entities.PluginGrant.BundledRepositoryId,
            requested, PluginEffectiveGrant.AtRequested(requested),
            ResolveProvisionalAsync: _ => throw new InvalidOperationException("resolver unavailable"));
        var armed = new FakeArmedTriggers(new ArmedTriggerGrant(Guid.NewGuid(), snapshot));
        var reconciler = new PluginGrantReconciler(running, armed, NoAlertSubscriberGrants.Instance,
            NullLogger<PluginGrantReconciler>.Instance);

        await reconciler.PassAsync(store, CancellationToken.None);

        armed.Requests.Should().ContainSingle("the revoked bundled row must be compared during resolver failure");
    }

    [Fact]
    public async Task A_non_provisional_trigger_keeps_the_existing_grant_comparison_path()
    {
        var requested = Requested(PluginPermissions.DevicesRead);
        var repositoryId = Guid.NewGuid();
        var effective = PluginEffectiveGrant.Resolve(repositoryId, requested, store.RowFor(TypeT));
        var armed = new FakeArmedTriggers(new ArmedTriggerGrant(Guid.NewGuid(),
            new PluginGrantSnapshot(TypeT, repositoryId, requested, effective)));
        await new PluginGrantReconciler(running, armed, NoAlertSubscriberGrants.Instance,
                NullLogger<PluginGrantReconciler>.Instance)
            .PassAsync(store, CancellationToken.None);

        armed.Requests.Should().BeEmpty();
    }

    private sealed class FakeArmedTriggers(ArmedTriggerGrant grant) : IArmedTriggerGrants
    {
        public readonly List<ArmedTriggerGrant> Requests = new();
        public IReadOnlyList<ArmedTriggerGrant> ArmedGrants() => Requests.Count == 0 ? [grant] : [];
        public void RequestRearm(ArmedTriggerGrant seen) => Requests.Add(seen);
    }

    [Fact]
    public async Task A_reload_that_failed_after_stopping_the_instance_says_recovery_restarts_it()
    {
        var requested = Requested(PluginPermissions.DevicesRead);
        RevokeEverything(TypeT);
        running.Running.Add(Stale(TypeT, Guid.NewGuid(), requested));
        running.Result = new CallResult.Failed("the new version would not load", null);
        running.RemoveOnReload = true;
        var logger = new RecordingLogger();

        await new PluginGrantReconciler(running, NoArmedTriggers.Instance, NoAlertSubscriberGrants.Instance,
                logger)
            .PassAsync(store, CancellationToken.None);

        logger.Records.Should().ContainSingle(record => record.Level == LogLevel.Warning)
            .Which.Message.Should().Contain("recovery restarts it");
    }

    [Fact]
    public async Task A_reload_refused_before_the_instance_stopped_says_it_keeps_its_old_grant()
    {
        var requested = Requested(PluginPermissions.DevicesRead);
        RevokeEverything(TypeT);
        running.Running.Add(Stale(TypeT, Guid.NewGuid(), requested));
        running.Result = new CallResult.Refused(RefusalKind.LeaseLost);
        var logger = new RecordingLogger();

        await new PluginGrantReconciler(running, NoArmedTriggers.Instance, NoAlertSubscriberGrants.Instance,
                logger)
            .PassAsync(store, CancellationToken.None);

        logger.Records.Should().ContainSingle(record => record.Level == LogLevel.Warning)
            .Which.Message.Should().Contain("the grant it was wired with");
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("stopping")]
    public async Task A_reload_that_shutdown_cancelled_is_not_warned_about(string result)
    {
        var requested = Requested(PluginPermissions.DevicesRead);
        RevokeEverything(TypeT);
        running.Running.Add(Stale(TypeT, Guid.NewGuid(), requested));
        running.Result = result == "cancelled"
            ? new CallResult.Cancelled()
            : new CallResult.Refused(RefusalKind.Stopping);
        var logger = new RecordingLogger();

        await new PluginGrantReconciler(running, NoArmedTriggers.Instance, NoAlertSubscriberGrants.Instance,
                logger)
            .PassAsync(store, CancellationToken.None);

        logger.Records.Should().NotContain(record => record.Level == LogLevel.Warning);
    }

    private sealed class RecordingLogger : ILogger<PluginGrantReconciler>
    {
        public readonly List<(LogLevel Level, string Message)> Records = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Records.Add((logLevel, formatter(state, exception)));
    }

    private sealed class FakeRunningGrants : IRunningPluginGrants
    {
        public readonly List<RunningPluginGrant> Running = new();

        public readonly List<(Guid InstanceId, PluginEffectiveGrant Current)> Reloads = new();

        public CallResult Result { get; set; } = new CallResult.Ok("1.0.0");

        public bool RemoveOnReload { get; set; }

        public bool Pending { get; set; }

        public IReadOnlyList<RunningPluginGrant> RunningGrants() => Running.ToArray();

        public bool TryRequestReloadForGrant(
            Guid instanceId, PluginEffectiveGrant current, out Task<PluginInstanceManager.LaneAnswer> completion)
        {
            if (Pending)
            {
                completion = Task.FromResult(
                    new PluginInstanceManager.LaneAnswer(new CallResult.NotApplicable(), PluginInstanceManager.AnswerThrow.None, null));
                return false;
            }

            Reloads.Add((instanceId, current));
            var index = Running.FindIndex(r => r.InstanceId == instanceId);
            if (RemoveOnReload)
            {
                Running.RemoveAll(r => r.InstanceId == instanceId);
            }
            else if (index >= 0)
            {
                Running[index] = Running[index] with { Grant = Running[index].Grant with { Effective = current } };
            }

            completion = Task.FromResult(new PluginInstanceManager.LaneAnswer(Result, PluginInstanceManager.AnswerThrow.None, null));
            return true;
        }
    }

    private sealed class FakeGrantStore : IPluginGrantStore
    {
        public readonly Dictionary<string, (IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes,
            IReadOnlyCollection<string> Hosts)> Rows = new(StringComparer.OrdinalIgnoreCase);
    public bool RequireRepositoryRows;
    public readonly Dictionary<(Guid RepositoryId, string TypeId), (IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes,
            IReadOnlyCollection<string> Hosts)> RepositoryRows = new();

        public (IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes,
            IReadOnlyCollection<string> Hosts) RowFor(string pluginTypeId) =>
            Rows.TryGetValue(pluginTypeId, out var row)
                ? row
                : (Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());

        public Task<(IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes,
            IReadOnlyCollection<string> Hosts)?> LoadAsync(
            Guid repositoryId, string pluginTypeId, CancellationToken ct)
        {
            return Task.FromResult<
            (IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes,
                 IReadOnlyCollection<string> Hosts)?>(RepositoryRows.TryGetValue((repositoryId, pluginTypeId), out var row)
                    ? row
                    : RequireRepositoryRows ? null : RowFor(pluginTypeId));
        }
    }
}
