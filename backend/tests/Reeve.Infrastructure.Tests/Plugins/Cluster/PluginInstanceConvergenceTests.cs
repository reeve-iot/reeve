using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster;

public sealed class PluginInstanceConvergenceTests : IDisposable
{
    private const string Type = "acme.driver";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(15);

    private readonly FakeGenerationStore _store = new();
    private readonly FakeRefusals _refusals = new();
    private readonly TimerLog _time = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly PluginRegistry _registry = new(
        new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]));
    private PluginRuntimeRecords _records;

    public PluginInstanceConvergenceTests()
    {
        _records = Records();
        _records.MarkBootFinished();
    }

    public void Dispose() => _stopping.Dispose();

    private PluginInstanceConvergence Convergence()
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(_stopping.Token);
        return new PluginInstanceConvergence(
            _refusals, _records, Options.Create(new PluginsOptions()), _time,
            NullLogger<PluginInstanceConvergence>.Instance, lifetime);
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

    private FakeGeneration Publish(params (Guid Id, bool Enabled)[] rows) => _store.Publish(
        ("plugin_instance", PluginInstanceState.Build(rows.Select(row => (row.Id, Type, row.Enabled, 1L)), null)));

    private Task Run(FakeGeneration generation, bool membershipChanged = false, CancellationToken? superseded = null) =>
        Convergence().RunAsync(generation, membershipChanged, superseded ?? CancellationToken.None);

    [Fact]
    public async Task The_rows_of_the_generation_decide_which_instances_stand_refused()
    {
        var enabled = Guid.NewGuid();
        var disabled = Guid.NewGuid();

        await Run(Publish((enabled, true), (disabled, false))).WaitAsync(Bound);

        _refusals.Settled.Should().ContainSingle().Which.ToDictionary(row => row.Key, row => row.Value.IsEnabled)
            .Should().Equal(new Dictionary<Guid, bool> { [enabled] = true, [disabled] = false });
    }

    [Fact]
    public async Task Nothing_is_applied_before_boot_has_finished()
    {
        _records = Records();

        var run = Run(Publish((Guid.NewGuid(), true)));
        _refusals.Settled.Should().BeEmpty();
        run.IsCompleted.Should().BeFalse();

        _records.MarkBootFinished();
        await run.WaitAsync(Bound);

        _refusals.Settled.Should().ContainSingle();
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task A_change_of_membership_tells_the_targetable_cache(bool membershipChanged, int signals)
    {
        var seen = 0;
        _records.TargetableMayHaveChanged += () => seen++;

        await Run(Publish(), membershipChanged).WaitAsync(Bound);

        seen.Should().Be(signals);
    }

    [Fact]
    public async Task A_walk_that_failed_runs_again_after_the_retry_delay()
    {
        _refusals.ThrowOnce = true;

        var run = Run(Publish((Guid.NewGuid(), true)));
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);
        run.IsCompleted.Should().BeFalse("the walk waits out the delay before it tries again");
        _time.Advance(RetryDelay);
        await run.WaitAsync(Bound);

        _refusals.Attempts.Should().Be(2);
        _refusals.Settled.Should().ContainSingle();
    }

    [Fact]
    public async Task A_generation_that_is_superseded_while_it_waits_to_retry_asks_for_nothing_more()
    {
        _refusals.ThrowOnce = true;
        using var superseded = new CancellationTokenSource();

        var run = Run(Publish((Guid.NewGuid(), true)), superseded: superseded.Token);
        await _time.TimerWithDue(RetryDelay).WaitAsync(Bound);
        await superseded.CancelAsync();
        await run.WaitAsync(Bound);

        _refusals.Attempts.Should().Be(1, "a newer generation walks every row again");
    }

    private sealed class FakeRefusals : IPluginInstanceRefusals
    {
        public List<IReadOnlyDictionary<Guid, PluginInstanceRowState>> Settled { get; } = [];
        public bool ThrowOnce { get; set; }
        public int Attempts { get; private set; }

        public Task SettleAsync(IReadOnlyDictionary<Guid, PluginInstanceRowState> rows, CancellationToken cancellationToken)
        {
            Attempts++;
            if (ThrowOnce)
            {
                ThrowOnce = false;
                throw new InvalidOperationException("the plugin directory cannot be read");
            }

            Settled.Add(rows);
            return Task.CompletedTask;
        }
    }
}
