using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster;

public sealed class PluginTypeCatchUpTests : IDisposable
{
    private const string Type = "acme.driver";
    private static readonly Guid Repo = Guid.NewGuid();
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ApplyBound = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(15);

    private readonly FakeGenerationStore _store = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly PluginRegistry _registry = new(
        new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]),
        timeProvider: TimeProvider.System,
        bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
    private readonly TimerLog _time = new();
    private readonly FakeApplier _applier = new();
    private readonly IPluginTypeUpdateProbe _updates = Substitute.For<IPluginTypeUpdateProbe>();
    private readonly IPluginVersionPruner _pruner = Substitute.For<IPluginVersionPruner>();
    private readonly PluginTypeActivationGate _gate = new();
    private readonly CapturingLogger _log = new();
    private PluginRuntimeRecords _records;
    private int _signals;

    public PluginTypeCatchUpTests()
    {
        _records = Records(safeMode: false);
        _records.MarkBootFinished();
        _records.TargetableMayHaveChanged += () => _signals++;
        _updates.HasOpenUpdateAsync(default!, default).ReturnsForAnyArgs(Task.FromResult(false));
        _applier.OnCommit = evt => RegisterFactory(evt.PluginTypeId, evt.Version);
    }

    public void Dispose() => _stopping.Dispose();

    [Fact]
    public async Task A_superseded_install_never_registers()
    {
        var v1 = State(null, (Type, "1.0.0"));
        var g1 = _store.Publish(("plugin_type", v1));
        var run = Catch().RunAsync(g1, g1.Superseded("plugin_type"));
        await _applier.Prepared("1.0.0").WaitAsync(Bound);

        _store.Publish(("plugin_type", State(v1, (Type, "2.0.0"))));
        _applier.Release("1.0.0");
        await run.WaitAsync(Bound);

        _applier.Writes.Should().BeEmpty();
        _applier.Refused.Should().Equal("1.0.0");
        _store.Activations.Should().Be(0);
    }

    [Fact]
    public async Task An_install_refused_only_because_another_type_changed_commits_on_current()
    {
        RegisterAt("acme.other", "1.0.0");
        var v1 = State(null, (Type, "1.0.0"), ("acme.other", "1.0.0"));
        var g1 = _store.Publish(("plugin_type", v1));
        var run = Catch().RunAsync(g1, g1.Superseded("plugin_type"));
        await _applier.Prepared("1.0.0").WaitAsync(Bound);

        _store.Publish(("plugin_type", State(v1, (Type, "1.0.0"), ("acme.other", "2.0.0"))));
        _applier.Release("1.0.0");
        await run.WaitAsync(Bound);

        _applier.Writes.Should().Equal("1.0.0");
        _store.Activations.Should().Be(1);
    }

    [Fact]
    public async Task Two_versions_of_one_type_never_prepare_at_once()
    {
        var v1 = State(null, (Type, "1.0.0"));
        var g1 = _store.Publish(("plugin_type", v1));
        var first = Catch().RunAsync(g1, g1.Superseded("plugin_type"));
        await _applier.Prepared("1.0.0").WaitAsync(Bound);
        var g2 = _store.Publish(("plugin_type", State(v1, (Type, "2.0.0"))));

        var second = Catch().RunAsync(g2, g2.Superseded("plugin_type"));

        _applier.PrepareStarts.Should().Equal("1.0.0");
        _applier.Release("1.0.0");
        await _applier.Prepared("2.0.0").WaitAsync(Bound);
        _applier.Release("2.0.0");
        await Task.WhenAll(first, second).WaitAsync(Bound);
        _applier.MaxInFlight.Should().Be(1);
        _applier.Writes.Should().Equal("2.0.0");
    }

    [Fact]
    public async Task A_type_already_registered_at_its_version_is_not_applied()
    {
        RegisterAt(Type, "1.0.0");
        RegisterInstanceless("acme.trigger", "3.0.0");
        var g = _store.Publish(("plugin_type", State(null, (Type, " 1.0.0 "), ("acme.trigger", "3.0.0"))));

        await Catch().RunAsync(g, g.Superseded("plugin_type")).WaitAsync(Bound);

        _applier.PrepareStarts.Should().BeEmpty();
    }

    [Fact]
    public async Task A_type_at_another_version_is_applied()
    {
        RegisterAt(Type, "1.0.0");
        var g = _store.Publish(("plugin_type", State(null, (Type, "1.1.0"))));
        var run = Catch().RunAsync(g, g.Superseded("plugin_type"));
        await _applier.Prepared("1.1.0").WaitAsync(Bound);

        _applier.Release("1.1.0");
        await run.WaitAsync(Bound);

        _applier.Writes.Should().Equal("1.1.0");
    }

    [Fact]
    public async Task A_platform_owned_type_is_never_applied()
    {
        var platform = Reeve.Infrastructure.Persistence.SeedData.SeedIds.SystemPluginTypeId;
        var g = _store.Publish(("plugin_type", State(null, (platform, "1.0.0"))));

        await Catch().RunAsync(g, g.Superseded("plugin_type")).WaitAsync(Bound);

        _applier.PrepareStarts.Should().BeEmpty();
    }

    [Fact]
    public async Task A_type_with_an_open_update_intent_is_left_to_its_roll()
    {
        _updates.HasOpenUpdateAsync(Type, Arg.Any<CancellationToken>()).Returns(Task.FromResult(true));
        var v1 = State(null, (Type, "1.0.0"));
        var g = _store.Publish(("plugin_type", v1));
        var run = Catch().RunAsync(g, g.Superseded("plugin_type"));
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);

        _applier.PrepareStarts.Should().BeEmpty();
        _store.Publish(("plugin_type", State(v1, (Type, "1.0.0"), ("acme.other", "1.0.0"))));
        await run.WaitAsync(Bound);
    }

    [Fact]
    public async Task Safe_mode_applies_nothing()
    {
        _records = Records(safeMode: true);
        _records.MarkBootFinished();
        var g = _store.Publish(("plugin_type", State(null, (Type, "1.0.0"))));

        await Catch(safeMode: true).RunAsync(g, g.Superseded("plugin_type")).WaitAsync(Bound);

        _applier.PrepareStarts.Should().BeEmpty();
        _applier.Orphans.Should().BeNull();
    }

    [Fact]
    public async Task Nothing_runs_before_boot_finished()
    {
        _records = Records(safeMode: false);
        var g = _store.Publish(("plugin_type", State(null, (Type, "1.0.0"))));

        var run = Catch().RunAsync(g, g.Superseded("plugin_type"));

        run.IsCompleted.Should().BeFalse();
        _applier.PrepareStarts.Should().BeEmpty();
        _records.MarkBootFinished();
        await _applier.Prepared("1.0.0").WaitAsync(Bound);
        _applier.Release("1.0.0");
        await run.WaitAsync(Bound);
        _applier.Writes.Should().Equal("1.0.0");
    }

    [Fact]
    public async Task A_failing_entry_does_not_stop_the_rest()
    {
        _applier.Script("1.0.0", (_, _) => throw new InvalidOperationException("prepare failed"));
        var g = _store.Publish(("plugin_type", State(null, (Type, "1.0.0"), ("acme.other", "2.0.0"))));
        var run = Catch().RunAsync(g, g.Superseded("plugin_type"));
        await _applier.Prepared("2.0.0").WaitAsync(Bound);

        _applier.Release("2.0.0");
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);
        _applier.Writes.Should().Equal("2.0.0");
        _time.Advance(RetryDelay);
        await _applier.Prepared("1.0.0").WaitAsync(Bound);
        _applier.Release("1.0.0");
        await run.WaitAsync(Bound);
    }

    [Fact]
    public async Task The_replaced_version_is_pruned_once_the_install_committed()
    {
        RegisterAt(Type, "1.0.0");
        var g = _store.Publish(("plugin_type", State(null, (Type, "2.0.0"))));
        var run = Catch().RunAsync(g, g.Superseded("plugin_type"));
        await _applier.Prepared("2.0.0").WaitAsync(Bound);

        _applier.Release("2.0.0");
        await run.WaitAsync(Bound);

        await _pruner.Received(1).PruneAsync(Repo, Type, "2.0.0", "1.0.0", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_block_write_superseded_after_the_type_committed_leaves_the_install_counted_as_committed()
    {
        RegisterAt(Type, "1.0.0");
        var v = State(null, (Type, "2.0.0"));
        var g = _store.Publish(("plugin_type", v));
        bool? blockWrite = null;
        _applier.Script("2.0.0", (commit, _) =>
        {
            commit(() => RegisterFactory(Type, "2.0.0"));
            _store.Publish(("plugin_type", State(v, (Type, "3.0.0"))));
            blockWrite = commit(() => { });
            return Task.FromResult(ActivationOutcome.Ran(
                "2.0.0",
                [new ActivationCall(CallKind.Registration, new FaultSubject.Registration(Type), new CallResult.Ok("2.0.0"))],
                null,
                stopping: false));
        });

        await Catch().RunAsync(g, g.Superseded("plugin_type")).WaitAsync(Bound);

        blockWrite.Should().BeFalse();
        await _pruner.Received(1).PruneAsync(Repo, Type, "2.0.0", "1.0.0", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Nothing_is_pruned_when_the_commit_was_refused()
    {
        RegisterAt(Type, "1.0.0");
        var v = State(null, (Type, "2.0.0"));
        var g = _store.Publish(("plugin_type", v));
        var run = Catch().RunAsync(g, g.Superseded("plugin_type"));
        await _applier.Prepared("2.0.0").WaitAsync(Bound);

        _store.Publish(("plugin_type", State(v, (Type, "3.0.0"))));
        _applier.Release("2.0.0");
        await run.WaitAsync(Bound);

        await _pruner.DidNotReceiveWithAnyArgs().PruneAsync(default, default!, default!, default, default);
    }

    [Fact]
    public async Task Uninstalled_entries_are_handed_to_the_orphan_sweep_and_a_reinstall_cancels_the_removal()
    {
        var at = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
        var v1 = PluginTypeState.Build([], [("Acme.Gone", at)], null);
        var g1 = _store.Publish(("plugin_type", v1));

        await Catch().RunAsync(g1, g1.Superseded("plugin_type")).WaitAsync(Bound);

        _applier.Orphans.Should().NotBeNull();
        _applier.Orphans!.Should().ContainKey("Acme.Gone").WhoseValue.Should().Be(at);
        _applier.StillUninstalled("acme.gone").Should().BeTrue();

        _store.Publish(("plugin_type", PluginTypeState.Build([Install("acme.gone", "1.0.0")], [], v1)));

        _applier.StillUninstalled("acme.gone").Should().BeFalse();
    }

    [Fact]
    public async Task An_apply_that_fails_is_retried_after_a_backoff_and_converges()
    {
        _applier.Script("1.0.0", (_, _) => throw new InvalidOperationException("object store fault"));
        var g = _store.Publish(("plugin_type", State(null, (Type, "1.0.0"))));
        var run = Catch().RunAsync(g, g.Superseded("plugin_type"));
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);

        _applier.Attempts("1.0.0").Should().Be(1);
        _time.Advance(RetryDelay);
        await _applier.Prepared("1.0.0").WaitAsync(Bound);
        _applier.Release("1.0.0");
        await run.WaitAsync(Bound);

        _applier.Writes.Should().Equal("1.0.0");
    }

    [Fact]
    public async Task An_apply_that_did_not_run_for_want_of_the_artifact_is_retried()
    {
        _applier.Script("1.0.0", (_, _) => Task.FromResult(ActivationOutcome.NotRun("1.0.0", DidNotRunReason.NotReady, "artifact not present")));
        var g = _store.Publish(("plugin_type", State(null, (Type, "1.0.0"))));
        var run = Catch().RunAsync(g, g.Superseded("plugin_type"));
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);

        _time.Advance(RetryDelay);
        await _applier.Prepared("1.0.0").WaitAsync(Bound);
        _applier.Release("1.0.0");
        await run.WaitAsync(Bound);

        _applier.Writes.Should().Equal("1.0.0");
    }

    [Fact]
    public async Task A_pull_cut_off_by_the_bound_is_retried_with_a_longer_bound()
    {
        _applier.Script("1.0.0", async (_, ct) =>
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            return ActivationOutcome.Ran("1.0.0", [], "cancelled before the activation ran", stopping: false);
        });
        var g = _store.Publish(("plugin_type", State(null, (Type, "1.0.0"))));
        var run = Catch().RunAsync(g, g.Superseded("plugin_type"));
        await _time.TimerWithDue(ApplyBound).WaitAsync(Bound);
        _time.Advance(ApplyBound);
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);

        _time.Advance(RetryDelay);
        await _applier.Prepared("1.0.0").WaitAsync(Bound);
        _time.Advance(TimeSpan.FromSeconds(30));

        _applier.LastToken.IsCancellationRequested.Should().BeFalse("the second attempt may take twice the first bound");
        _applier.Release("1.0.0");
        await run.WaitAsync(Bound);
        _applier.Writes.Should().Equal("1.0.0");
    }

    [Fact]
    public async Task The_wait_between_retries_doubles()
    {
        _applier.Script("1.0.0", (_, _) => throw new InvalidOperationException("one"), (_, _) => throw new InvalidOperationException("two"));
        var g = _store.Publish(("plugin_type", State(null, (Type, "1.0.0"))));
        var run = Catch().RunAsync(g, g.Superseded("plugin_type"));
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);
        _time.Advance(RetryDelay);
        await _time.TimerWithDue(RetryDelay * 2).WaitAsync(Bound);

        _time.Advance(RetryDelay);

        _applier.Attempts("1.0.0").Should().Be(2, "the second wait is twice the first");
        _time.Advance(RetryDelay);
        await _applier.Prepared("1.0.0").WaitAsync(Bound);
        _applier.Release("1.0.0");
        await run.WaitAsync(Bound);
        _applier.Writes.Should().Equal("1.0.0");
    }

    [Fact]
    public async Task An_artifact_the_install_judged_wanting_is_left_for_the_next_change()
    {
        _applier.Script("1.0.0", (_, _) => Task.FromResult(ActivationOutcome.Ran(
            "1.0.0",
            [new ActivationCall(CallKind.Registration, new FaultSubject.Registration(Type), new CallResult.Failed("sha256_mismatch", "1.0.0") { RepeatsOnBoot = true })],
            null,
            stopping: false)));
        var g = _store.Publish(("plugin_type", State(null, (Type, "1.0.0"))));

        await Catch().RunAsync(g, g.Superseded("plugin_type")).WaitAsync(Bound);

        _applier.Attempts("1.0.0").Should().Be(1);
    }

    [Fact]
    public async Task A_retry_waiting_on_its_backoff_ends_when_a_newer_generation_supersedes_it()
    {
        _applier.Script("1.0.0", (_, _) => throw new InvalidOperationException("fault"));
        var v1 = State(null, (Type, "1.0.0"));
        var g1 = _store.Publish(("plugin_type", v1));
        var run = Catch().RunAsync(g1, g1.Superseded("plugin_type"));
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);

        _store.Publish(("plugin_type", State(v1, (Type, "2.0.0"))));
        await run.WaitAsync(Bound);

        _time.Advance(TimeSpan.FromMinutes(10));
        _applier.Attempts("1.0.0").Should().Be(1);
    }

    [Fact]
    public async Task A_type_left_to_its_roll_is_applied_once_the_update_closes()
    {
        _updates.HasOpenUpdateAsync(Type, Arg.Any<CancellationToken>()).Returns(Task.FromResult(true), Task.FromResult(false));
        var g = _store.Publish(("plugin_type", State(null, (Type, "1.0.0"))));
        var run = Catch().RunAsync(g, g.Superseded("plugin_type"));
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);
        _applier.PrepareStarts.Should().BeEmpty();

        _time.Advance(RetryDelay);
        await _applier.Prepared("1.0.0").WaitAsync(Bound);
        _applier.Release("1.0.0");
        await run.WaitAsync(Bound);

        _applier.Writes.Should().Equal("1.0.0");
    }

    [Fact]
    public async Task A_removal_the_peer_deferred_is_retried_until_it_finishes()
    {
        _applier.OrphanResults(() => true, () => throw new IOException("disk"), () => false);
        var g = _store.Publish(("plugin_type", PluginTypeState.Build([], [("Acme.Gone", DateTimeOffset.UnixEpoch)], null)));
        var run = Catch().RunAsync(g, g.Superseded("plugin_type"));
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);
        _applier.OrphanCalls.Should().Be(1);

        _time.Advance(RetryDelay);
        await _time.TimerWithDue(RetryDelay * 2).WaitAsync(Bound);
        _applier.OrphanCalls.Should().Be(2);
        _time.Advance(RetryDelay * 2);
        await run.WaitAsync(Bound);

        _applier.OrphanCalls.Should().Be(3);
    }

    [Fact]
    public async Task A_commit_the_generation_refused_is_not_retried()
    {
        var v1 = State(null, (Type, "1.0.0"));
        var g1 = _store.Publish(("plugin_type", v1));
        var run = Catch().RunAsync(g1, CancellationToken.None);
        await _applier.Prepared("1.0.0").WaitAsync(Bound);
        _store.Publish(("plugin_type", State(v1, (Type, "2.0.0"))));

        _applier.Release("1.0.0");
        await run.WaitAsync(Bound);

        _applier.Refused.Should().Equal("1.0.0");
        _applier.Attempts("1.0.0").Should().Be(1);
    }

    [Fact]
    public async Task An_install_applied_on_a_peer_tells_the_publisher_to_re_read_the_targetable_set()
    {
        var g = _store.Publish(("plugin_type", State(null, (Type, "1.0.0"))));
        var run = Catch().RunAsync(g, g.Superseded("plugin_type"));
        await _applier.Prepared("1.0.0").WaitAsync(Bound);
        _applier.Release("1.0.0");
        await run.WaitAsync(Bound);

        _signals.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task A_removal_tells_the_publisher_to_re_read_the_targetable_set()
    {
        var g = _store.Publish(("plugin_type", PluginTypeState.Build([], [("Acme.Gone", DateTimeOffset.UnixEpoch)], null)));

        await Catch().RunAsync(g, g.Superseded("plugin_type")).WaitAsync(Bound);

        _signals.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task An_install_that_did_not_take_is_logged_at_warning_with_what_happens_next()
    {
        _applier.Script("1.0.0", (_, _) => Task.FromResult(ActivationOutcome.NotRun("1.0.0", DidNotRunReason.NotReady, "artifact not present")));
        var v1 = State(null, (Type, "1.0.0"));
        var g = _store.Publish(("plugin_type", v1));
        var run = Catch().RunAsync(g, g.Superseded("plugin_type"));
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);
        _store.Publish(("plugin_type", State(v1, (Type, "2.0.0"))));
        await run.WaitAsync(Bound);

        _log.Entries.Should().Contain(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("artifact not present") && entry.Message.Contains("trying again later"));
    }

    [Fact]
    public async Task An_install_whose_commit_was_superseded_logs_no_warning()
    {
        var v1 = State(null, (Type, "1.0.0"));
        var g1 = _store.Publish(("plugin_type", v1));
        var run = Catch().RunAsync(g1, g1.Superseded("plugin_type"));
        await _applier.Prepared("1.0.0").WaitAsync(Bound);
        _store.Publish(("plugin_type", State(v1, (Type, "2.0.0"))));
        _applier.Release("1.0.0");
        await run.WaitAsync(Bound);

        _log.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
    }

    private PluginTypeCatchUp Catch(bool safeMode = false)
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("this-replica");
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(_stopping.Token);
        return new PluginTypeCatchUp(
            _store, _registry, _records, new SafeModeState(safeMode, safeMode ? "test" : null), _applier, _updates, _gate,
            _pruner, identity,
            Options.Create(new PluginsOptions
            {
                TypeCatchUpTimeout = ApplyBound,
                TypeCatchUpRetryDelay = RetryDelay,
                TypeCatchUpRetryMaxDelay = TimeSpan.FromMinutes(5),
            }),
            _time, _log, lifetime);
    }

    private PluginRuntimeRecords Records(bool safeMode)
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("this-replica");
        var membership = new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Plugins.Mqtt.IReplicaIdentity>());
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(_stopping.Token);
        return new PluginRuntimeRecords(
            _registry, new NativeBootLedger(), new SafeModeState(safeMode, safeMode ? "test" : null), identity, membership,
            Substitute.For<ISystemClock>(), lifetime);
    }

    private static PluginInstallation Install(string typeId, string version) =>
        new(Repo, typeId, version, Guid.Empty, DateTimeOffset.UnixEpoch);

    private static PluginTypeState State(PluginTypeState? previous, params (string TypeId, string Version)[] types) =>
        PluginTypeState.Build(types.Select(t => Install(t.TypeId, t.Version)).ToList(), [], previous);

    private void RegisterAt(string typeId, string version) => RegisterFactory(typeId, version).Should().BeTrue();

    private bool RegisterFactory(string typeId, string version)
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(typeId);
        return _registry.TryRegister(factory, PluginFactoryOrigin.HotNativeInstall, version);
    }

    private void RegisterInstanceless(string typeId, string version) => _registry.MarkInstanceless(typeId, version);

    private sealed class CapturingLogger : ILogger<PluginTypeCatchUp>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
                Entries.Add((logLevel, formatter(state, exception)));
        }
    }

    private sealed class FakeApplier : IPluginTypeApplier
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, TaskCompletionSource> _prepared = new();
        private readonly Dictionary<string, TaskCompletionSource> _released = new();
        private readonly Dictionary<string, Queue<Func<RegistryCommit, CancellationToken, Task<ActivationOutcome>>>> _scripts = new();
        private readonly Dictionary<string, int> _attempts = new();
        private Queue<Func<bool>> _orphanResults = new();
        private int _inFlight;

        public List<string> PrepareStarts { get; } = [];
        public List<string> Writes { get; } = [];
        public List<string> Refused { get; } = [];
        public int MaxInFlight { get; private set; }
        public IReadOnlyDictionary<string, DateTimeOffset>? Orphans { get; private set; }
        public Func<string, bool> StillUninstalled { get; private set; } = _ => false;
        public int OrphanCalls { get; private set; }
        public Action<PluginInstallEvent>? OnCommit { get; set; }
        public CancellationToken LastToken { get; private set; }

        public void Script(string version, params Func<RegistryCommit, CancellationToken, Task<ActivationOutcome>>[] steps)
        {
            lock (_gate)
                _scripts[version] = new Queue<Func<RegistryCommit, CancellationToken, Task<ActivationOutcome>>>(steps);
        }

        public void OrphanResults(params Func<bool>[] results) => _orphanResults = new Queue<Func<bool>>(results);

        public int Attempts(string version)
        {
            lock (_gate)
                return _attempts.GetValueOrDefault(version);
        }

        public Task Prepared(string version) => Source(_prepared, version).Task;

        public void Release(string version) => Source(_released, version).TrySetResult();

        public async Task<ActivationOutcome> ApplyInstallAsync(PluginInstallEvent evt, RegistryCommit commit, CancellationToken ct)
        {
            Func<RegistryCommit, CancellationToken, Task<ActivationOutcome>>? step = null;
            lock (_gate)
            {
                _attempts[evt.Version] = _attempts.GetValueOrDefault(evt.Version) + 1;
                LastToken = ct;
                if (_scripts.TryGetValue(evt.Version, out var queue) && queue.Count > 0)
                    step = queue.Dequeue();
            }

            if (step is not null)
                return await step(commit, ct).ConfigureAwait(false);

            lock (_gate)
            {
                PrepareStarts.Add(evt.Version);
                MaxInFlight = Math.Max(MaxInFlight, ++_inFlight);
            }

            Source(_prepared, evt.Version).TrySetResult();
            await Source(_released, evt.Version).Task.ConfigureAwait(false);
            lock (_gate)
            {
                _inFlight--;
            }

            var ran = commit(() =>
            {
                Writes.Add(evt.Version);
                OnCommit?.Invoke(evt);
            });
            if (!ran)
                Refused.Add(evt.Version);

            return ran
                ? ActivationOutcome.Ran(
                    evt.Version,
                    [new ActivationCall(CallKind.Registration, new FaultSubject.Registration(evt.PluginTypeId), new CallResult.Ok(evt.Version))],
                    null,
                    stopping: false)
                : ActivationOutcome.Ran(evt.Version, [], "superseded", stopping: false);
        }

        public Task<bool> ReconcileOrphanedTypesAsync(
            IReadOnlyDictionary<string, DateTimeOffset> confirmedUninstalls, Func<string, bool> stillUninstalled, CancellationToken ct)
        {
            Orphans = confirmedUninstalls;
            StillUninstalled = stillUninstalled;
            OrphanCalls++;
            return Task.FromResult(_orphanResults.Count > 0 && _orphanResults.Dequeue()());
        }

        private TaskCompletionSource Source(Dictionary<string, TaskCompletionSource> map, string version)
        {
            lock (_gate)
            {
                if (!map.TryGetValue(version, out var source))
                    map[version] = source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return source;
            }
        }
    }
}
