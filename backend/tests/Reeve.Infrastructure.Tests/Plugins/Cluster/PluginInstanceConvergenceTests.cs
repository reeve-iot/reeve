using Reeve.Tests.Shared;
using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster;

public sealed class PluginInstanceConvergenceTests : IDisposable
{
    private const string Type = "acme.driver";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private readonly FakePluginConfigView _store = new();
    private readonly FakeRefusals _refusals = new();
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

    private PluginInstanceConvergence Convergence() =>
        new(_refusals, _records, NullLogger<PluginInstanceConvergence>.Instance);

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

    private PluginConfig Publish(params (Guid Id, bool Enabled)[] rows) =>
        _store.Publish(PluginInstanceState.Build(rows.Select(row => (row.Id, Type, row.Enabled, 1L)), null));

    private Task<bool> Run(PluginConfig config) => Convergence().RunAsync(config, CancellationToken.None).WaitAsync(Bound);

    [Fact]
    public async Task The_rows_of_the_generation_decide_which_instances_stand_refused()
    {
        var enabled = Guid.NewGuid();
        var disabled = Guid.NewGuid();

        await Run(Publish((enabled, true), (disabled, false)));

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
        await run;

        _refusals.Settled.Should().ContainSingle();
    }

    [Fact]
    public async Task Only_a_change_of_membership_tells_the_targetable_cache()
    {
        var instance = Guid.NewGuid();
        var signals = 0;
        _records.TargetableMayHaveChanged += () => signals++;
        var convergence = Convergence();
        await convergence.RunAsync(Publish((instance, true)), CancellationToken.None).WaitAsync(Bound);
        signals.Should().Be(1);

        await convergence.RunAsync(Publish((instance, true)), CancellationToken.None).WaitAsync(Bound);
        signals.Should().Be(1, "the same instances are enabled");

        await convergence.RunAsync(Publish((instance, false)), CancellationToken.None).WaitAsync(Bound);
        signals.Should().Be(2);
    }

    [Fact]
    public async Task A_pass_that_failed_leaves_the_work_unfinished_until_the_next_run()
    {
        _refusals.ThrowOnce = true;
        var config = Publish((Guid.NewGuid(), true));

        (await Run(config)).Should().BeFalse();
        (await Run(config)).Should().BeTrue();

        _refusals.Settled.Should().ContainSingle();
    }

    private sealed class FakeRefusals : IPluginInstanceRefusals
    {
        public List<IReadOnlyDictionary<Guid, PluginInstanceRowState>> Settled { get; } = [];
        public bool ThrowOnce { get; set; }

        public Task SettleAsync(IReadOnlyDictionary<Guid, PluginInstanceRowState> rows, CancellationToken cancellationToken)
        {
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
