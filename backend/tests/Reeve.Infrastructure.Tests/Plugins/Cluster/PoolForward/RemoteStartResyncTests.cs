using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;

public sealed class RemoteStartResyncTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private readonly IWorkloadSessionResyncRequester requester = Substitute.For<IWorkloadSessionResyncRequester>();
    private readonly IPluginInstanceManager plugins = Substitute.For<IPluginInstanceManager>();
    private readonly List<Guid> asked = [];
    private readonly TaskCompletionSource<bool> allAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int expected;
    private IWorkloadDeviceIngestionResolver? ingestion;

    public RemoteStartResyncTests()
    {
        plugins.GetLoadedPlugin(Arg.Any<Guid>()).Returns((IReevePlugin?)null);
        requester.RequestResyncAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            lock (asked)
            {
                asked.Add(call.Arg<Guid>());
                if (asked.Count == expected) allAsked.TrySetResult(true);
            }

            return new ValueTask<int>(1);
        });
    }

    private RemoteStartResync Observer()
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => requester);
        if (ingestion is not null)
            services.AddSingleton(ingestion);
        return new RemoteStartResync(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            new Lazy<IPluginInstanceManager>(plugins),
            Substitute.For<IHostApplicationLifetime>(),
            NullLogger<RemoteStartResync>.Instance);
    }

    private static RemoteRefresh Refresh(params Guid[] started) =>
        new(new HashSet<Guid>(), new Dictionary<string, Guid>()) { Started = started.ToHashSet() };

    [Fact]
    public async Task The_requester_is_asked_once_for_each_started_instance_and_for_no_other()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        expected = 2;

        Observer().OnRefreshed(Refresh(first, second));
        await allAsked.Task.WaitAsync(Guard);

        asked.Should().BeEquivalentTo([first, second]);
    }

    [Fact]
    public async Task A_refresh_that_started_nothing_closes_no_session()
    {
        var later = Guid.NewGuid();
        expected = 1;

        Observer().OnRefreshed(Refresh());
        Observer().OnRefreshed(Refresh(later));
        await allAsked.Task.WaitAsync(Guard);

        asked.Should().Equal(later);
    }

    [Fact]
    public async Task A_refresh_that_started_only_instances_running_here_closes_no_session()
    {
        var local = Guid.NewGuid();
        var later = Guid.NewGuid();
        plugins.GetLoadedPlugin(local).Returns(Substitute.For<IReevePlugin>());
        expected = 1;

        Observer().OnRefreshed(Refresh(local));
        Observer().OnRefreshed(Refresh(later));
        await allAsked.Task.WaitAsync(Guard);

        asked.Should().Equal(later);
    }

    [Fact]
    public async Task An_instance_that_runs_here_is_left_to_the_start_path_that_closes_its_own_sessions()
    {
        var local = Guid.NewGuid();
        var remote = Guid.NewGuid();
        plugins.GetLoadedPlugin(local).Returns(Substitute.For<IReevePlugin>());
        plugins.GetLoadedPlugin(remote).Returns((IReevePlugin?)null);
        expected = 1;

        Observer().OnRefreshed(Refresh(local, remote));
        await allAsked.Task.WaitAsync(Guard);

        asked.Should().Equal(remote);
    }

    [Fact]
    public async Task A_requester_that_throws_does_not_stop_the_other_instances()
    {
        var failing = Guid.NewGuid();
        var other = Guid.NewGuid();
        requester.RequestResyncAsync(failing, Arg.Any<CancellationToken>()).Returns<ValueTask<int>>(_ => throw new InvalidOperationException("the database is down"));

        await Observer().ResyncAsync([failing, other]);

        asked.Should().Equal(other);
    }

    [Fact]
    public async Task The_instance_resolves_again_before_its_sessions_are_asked_to_reconnect()
    {
        var instance = Guid.NewGuid();
        var order = new List<string>();
        ingestion = Substitute.For<IWorkloadDeviceIngestionResolver>();
        ingestion.TryActivatePluginInstanceAsync(instance).Returns(_ =>
        {
            order.Add("activate");
            return ValueTask.FromResult(true);
        });
        requester.RequestResyncAsync(instance, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            order.Add("resync");
            return new ValueTask<int>(1);
        });

        await Observer().ResyncAsync([instance]);

        order.Should().Equal("activate", "resync");
    }
}
