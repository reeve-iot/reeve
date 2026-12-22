using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans;
using Orleans.Hosting;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class PoolCallFromBackendGrainTests : IAsyncLifetime
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(90);

    private EnvelopeCluster pool = null!;
    private IHost backend = null!;

    public async ValueTask InitializeAsync()
    {
        pool = await EnvelopeCluster.StartAsync(_ => { }, _ => { });
        var client = await pool.ClientAsync();
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        builder.UseOrleans(orleans => orleans.UseLocalhostClustering(FreePort(), FreePort(), null, "backend", "backend"));
        builder.Services.AddSingleton(EnvelopeCluster.ClientsOf(client));
        backend = builder.Build();
        await backend.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await backend.StopAsync();
        backend.Dispose();
        await pool.DisposeAsync();
    }

    [Fact]
    public async Task A_grain_of_the_backend_cluster_calls_a_grain_of_the_pool_cluster_and_goes_on_in_its_own_turn()
    {
        var grain = backend.Services.GetRequiredService<IGrainFactory>().GetGrain<IPoolCallingGrain>(EnvelopeCluster.PoolId);

        var answers = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => grain.EnsureNothingAsync())).WaitAsync(Guard);

        answers.Should().AllSatisfy(answer => answer.Should().Be(new PoolCallAnswer(true, false)));
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

[Alias("reeve.test.IPoolCallingGrain")]
public interface IPoolCallingGrain : IGrainWithStringKey
{
    [Alias("EnsureNothing")]
    Task<PoolCallAnswer> EnsureNothingAsync();
}

[GenerateSerializer, Immutable, Alias("reeve.test.PoolCallAnswer")]
public sealed record PoolCallAnswer([property: Id(0)] bool SameTurnContext, [property: Id(1)] bool Overlapped);

internal sealed class PoolCallingGrain(IPoolClients clients) : Grain, IPoolCallingGrain
{
    private bool running;

    public async Task<PoolCallAnswer> EnsureNothingAsync()
    {
        var overlapped = running;
        running = true;
        var before = TaskScheduler.Current;
        var connected = (PoolClientResult.Connected)clients.For(this.GetPrimaryKeyString());
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var observed = await new ClusterPoolSupervisors().EnsureAsync(new ConnectedPool(this.GetPrimaryKeyString(), connected.Client), new DesiredInstances(1, []), limit.Token);
        running = false;
        return new PoolCallAnswer(ReferenceEquals(before, TaskScheduler.Current) && observed.Instances.Count == 0, overlapped);
    }
}
