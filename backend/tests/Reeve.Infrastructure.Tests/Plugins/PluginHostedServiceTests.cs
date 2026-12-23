using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginHostedServiceTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private readonly IPluginInstanceManager _manager = Substitute.For<IPluginInstanceManager>();
    private readonly IPluginInstanceRowStore _rows = Substitute.For<IPluginInstanceRowStore>();
    private readonly PluginStartupState _startup = new();
    private readonly Guid _first = Guid.NewGuid();
    private readonly Guid _second = Guid.NewGuid();

    public PluginHostedServiceTests()
    {
        _rows.LoadEnabledAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<(Guid Id, string PluginTypeId)>>([(_first, "acme.driver"), (_second, "acme.driver")]));
        _manager.StartInstanceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
    }

    [Fact]
    public async Task Every_enabled_instance_is_started_at_boot()
    {
        await Service().StartAsync(CancellationToken.None);
        await _startup.WaitSettledAsync(CancellationToken.None).WaitAsync(Bound);

        await _manager.Received(1).StartInstanceAsync(_first, Arg.Any<CancellationToken>());
        await _manager.Received(1).StartInstanceAsync(_second, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_boot_is_not_finished_until_the_start_pass_settled()
    {
        var starting = new TaskCompletionSource();
        _manager.StartInstanceAsync(_first, Arg.Any<CancellationToken>()).Returns(starting.Task);
        var records = Records();
        var finish = new PluginBootFinish(records, _startup);

        await Service().StartAsync(CancellationToken.None).WaitAsync(Bound);
        await finish.StartAsync(CancellationToken.None).WaitAsync(Bound);
        records.IsBootFinished.Should().BeFalse("the first instance has not started, so the convergence must keep waiting");

        starting.SetResult();
        await records.BootFinished.WaitAsync(Bound);

        _startup.IsSettled.Should().BeTrue();
        await finish.StopAsync(CancellationToken.None);
    }

    private PluginHostedService Service() =>
        new(_manager, _rows, _startup, NullLogger<PluginHostedService>.Instance);

    private static PluginRuntimeRecords Records(PluginRegistry? registry = null)
    {
        registry ??= new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]));
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-a");
        var membership = new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>());
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(CancellationToken.None);
        return new PluginRuntimeRecords(
            registry, identity, membership,
            Substitute.For<ISystemClock>(), lifetime);
    }
}
