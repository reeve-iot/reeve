using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class BootWaitTests : IDisposable
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private readonly CancellationTokenSource _stopping = new();
    private readonly PluginRuntimeRecords _records;

    public BootWaitTests() => _records = Records();

    public void Dispose() => _stopping.Dispose();

    [Fact]
    public async Task After_boot_has_finished_nothing_waits()
    {
        _records.MarkBootFinished();
        _stopping.Cancel();

        (await _records.WaitForBootAsync(CancellationToken.None).WaitAsync(Bound)).Should().BeTrue();
    }

    [Fact]
    public async Task A_caller_that_gives_up_the_wait_is_cancelled_not_stopped()
    {
        using var caller = new CancellationTokenSource();
        var wait = _records.WaitForBootAsync(caller.Token);

        caller.Cancel();

        await FluentActions.Awaiting(() => wait.WaitAsync(Bound)).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Boot_is_marked_finished_once_the_plugin_start_pass_has_settled()
    {
        var startup = new PluginStartupState();
        var bootFinish = new PluginBootFinish(_records, startup);

        await bootFinish.StartAsync(CancellationToken.None);
        await Spin.UntilAsync(() => startup.SettleWaiters == 1, because: "nothing waited for the pass");
        _records.IsBootFinished.Should().BeFalse("the pass has not settled");

        startup.MarkSettled();

        await _records.BootFinished.WaitAsync(Bound);
        await bootFinish.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Stopping_before_the_plugin_start_pass_settled_ends_the_wait_without_finishing_boot()
    {
        var bootFinish = new PluginBootFinish(_records, new PluginStartupState());
        await bootFinish.StartAsync(CancellationToken.None);

        await bootFinish.StopAsync(CancellationToken.None).WaitAsync(Bound);

        _records.IsBootFinished.Should().BeFalse();
    }

    private PluginRuntimeRecords Records()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-a");
        var membership = new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>());
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(_stopping.Token);
        return new PluginRuntimeRecords(
            TestPluginRegistry.Of(), identity, membership,
            Substitute.For<ISystemClock>(), lifetime);
    }
}
