using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Tests.Shared.Fakes;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstallApplyTests
{
    private const string TypeId = "acme.driver";
    private const string Version = "1.0.0";

    private readonly IPluginInstallActivator activator = Substitute.For<IPluginInstallActivator>();
    private readonly FakePluginInstallationRecords records = new();
    private static readonly ActivationOutcome Activated = ActivationOutcome.Ran(Version, [], null, stopping: false);

    public PluginInstallApplyTests() =>
        activator.EnsureLocalAndActivateAsync(default!, default).ReturnsForAnyArgs(Activated);

    [Fact]
    public async Task An_install_the_record_names_is_activated()
    {
        var installation = Record(Version);

        (await Build().ApplyInstallAsync(Event(installation), CancellationToken.None)).Should().BeSameAs(Activated);
        await activator.ReceivedWithAnyArgs(1).EnsureLocalAndActivateAsync(default!, default);
    }

    [Fact]
    public async Task An_install_of_a_version_the_record_no_longer_names_is_declined()
    {
        var installation = Record(Version);

        var outcome = await Build().ApplyInstallAsync(Event(installation) with { Version = "0.9.0" }, CancellationToken.None);

        outcome.DidNotRun.Should().Be(DidNotRunReason.Declined);
        await activator.DidNotReceiveWithAnyArgs().EnsureLocalAndActivateAsync(default!, default);
    }

    [Fact]
    public async Task An_apply_while_another_worker_holds_the_lock_is_busy_and_runs_nothing()
    {
        var installation = Record(Version);
        var locks = Substitute.For<IClusterMutexProvider>();
        locks.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<IClusterMutex?>(null));

        (await Build(locks).ApplyInstallAsync(Event(installation), CancellationToken.None)).DidNotRun.Should().Be(DidNotRunReason.Busy);
        await activator.DidNotReceiveWithAnyArgs().EnsureLocalAndActivateAsync(default!, default);
    }

    [Fact]
    public async Task Two_applies_of_one_type_take_one_lock_and_another_spelling_takes_another()
    {
        var installation = Record(Version);
        var keys = new List<string>();
        var locks = Substitute.For<IClusterMutexProvider>();
        locks.TryAcquireAsync(Arg.Do<string>(keys.Add), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IClusterMutex?>(Substitute.For<IClusterMutex>()));
        var broadcaster = Build(locks);

        await broadcaster.ApplyInstallAsync(Event(installation), CancellationToken.None);
        await broadcaster.ApplyInstallAsync(Event(installation), CancellationToken.None);
        await broadcaster.ApplyInstallAsync(Event(installation) with { PluginTypeId = "ACME.Driver" }, CancellationToken.None);

        keys.Should().HaveCount(3);
        keys[1].Should().Be(keys[0], "a catch-up keyed from the record and a broadcast keyed from the manifest must exclude each other");
        keys[2].Should().NotBe(keys[0], "a plugin type id is canonical, so another spelling names another type");
    }

    [Fact]
    public async Task A_lock_that_cannot_be_taken_fails_the_activation_and_runs_nothing()
    {
        var installation = Record(Version);
        var locks = Substitute.For<IClusterMutexProvider>();
        locks.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<IClusterMutex?>>(_ => throw new InvalidOperationException("lock table unreachable"));

        var outcome = await Build(locks).ApplyInstallAsync(Event(installation), CancellationToken.None);

        outcome.Verdict.Should().Be(ActivationVerdict.Failed);
        outcome.Reason.Should().Contain("lock table unreachable");
        await activator.DidNotReceiveWithAnyArgs().EnsureLocalAndActivateAsync(default!, default);
    }

    [Fact]
    public async Task A_record_read_the_caller_cancels_is_not_a_decline()
    {
        var installation = Record(Version);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var outcome = await Build().RunUnderInstallLockCoreAsync(
            Event(installation), ct => activator.EnsureLocalAndActivateAsync(Event(installation), ct), cts.Token);

        records.Reads.Should().Be(1, "the cancellation has to land at the record read, not before it");
        outcome.DidNotRun.Should().BeNull("a cancelled read proves nothing about the record");
        outcome.Verdict.Should().Be(ActivationVerdict.Failed);
        await activator.DidNotReceiveWithAnyArgs().EnsureLocalAndActivateAsync(default!, default);
    }

    [Fact]
    public async Task A_lock_that_will_not_release_keeps_the_activation_s_outcome()
    {
        var installation = Record(Version);
        var handle = Substitute.For<IClusterMutex>();
        handle.DisposeAsync().Returns<ValueTask>(_ => throw new InvalidOperationException("release"));
        var locks = Substitute.For<IClusterMutexProvider>();
        locks.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<IClusterMutex?>(handle));

        (await Build(locks).ApplyInstallAsync(Event(installation), CancellationToken.None)).Should().BeSameAs(Activated);
    }

    private PluginInstallation Record(string version) => records.Add(TypeId, version);

    private static PluginInstallEvent Event(PluginInstallation installation) =>
        new(installation.RepositoryId.ToString("D"), installation.PluginTypeId, installation.InstalledVersion, "Native", "this-replica");

    private PluginInstallBroadcaster Build(IClusterMutexProvider? locks = null)
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("this-replica");
        if (locks is null)
        {
            locks = Substitute.For<IClusterMutexProvider>();
            locks.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult<IClusterMutex?>(Substitute.For<IClusterMutex>()));
        }

        var services = new ServiceCollection();
        services.AddSingleton<IPluginInstallationRecords>(records);
        return new PluginInstallBroadcaster(
            identity, locks, activator, NullLogger<PluginInstallBroadcaster>.Instance,
            new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus(),
            activationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            scopeFactory: services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            installGate: new Reeve.Infrastructure.Plugins.PluginInstallInFlight());
    }
}
