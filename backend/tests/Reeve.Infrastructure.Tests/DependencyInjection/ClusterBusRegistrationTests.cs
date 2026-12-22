using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BackendCluster.Link;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.DependencyInjection;
using Xunit;

namespace Reeve.Infrastructure.Tests.DependencyInjection;

public sealed class ClusterBusRegistrationTests
{
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task Without_a_silo_the_one_bus_sends_nothing_and_still_reconciles_a_subscriber()
    {
        await using var services = Compose();
        var bus = services.GetRequiredService<IClusterBus>();
        var reconciled = new TaskCompletionSource();
        var received = 0;

        using var subscription = bus.Subscribe<string>(
            "channel",
            (_, _) =>
            {
                received++;
                return Task.CompletedTask;
            },
            _ =>
            {
                reconciled.TrySetResult();
                return Task.CompletedTask;
            });
        await reconciled.Task.WaitAsync(Generous);

        (await bus.PublishCountedAsync("channel", "hello")).Should().Be(0);
        received.Should().Be(0);
        services.GetRequiredService<Lazy<IClusterBus>>().Value.Should().BeSameAs(bus);
    }

    [Fact]
    public async Task Without_a_silo_a_request_to_the_own_replica_is_answered_and_one_to_another_is_gone()
    {
        await using var services = Compose(registrations => registrations.AddReplicaRequestHandler<Doubling, Number, int>());
        var requests = services.GetRequiredService<IReplicaRequests>();

        (await requests.AskAsync<Number, int>("replica-a", new Number(21), Generous, CancellationToken.None))
            .Should().Be(new ReplicaAnswer<int>.Answered(42));
        (await requests.AskAsync<Number, int>("replica-b", new Number(21), Generous, CancellationToken.None))
            .Should().Be(new ReplicaAnswer<int>.Gone());
    }

    [Fact]
    public void A_second_handler_for_a_request_is_refused_when_it_is_registered()
    {
        var services = new ServiceCollection().AddReplicaRequestHandler<Doubling, Number, int>();

        var second = () => services.AddReplicaRequestHandler<Halving, Number, int>();

        second.Should().Throw<InvalidOperationException>().WithMessage("*Number already has a handler*");
    }

    private static ServiceProvider Compose(Action<IServiceCollection>? more = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [ReplicaIdResolver.EnvironmentKey] = "replica-a" })
            .Build());
        services.AddSingleton(Substitute.For<IAppVersionProvider>());
        services.AddClusterBus();
        more?.Invoke(services);
        return services.BuildServiceProvider(validateScopes: true);
    }

    private sealed record Number(int Value);

    private sealed class Doubling : IReplicaRequestHandler<Number, int>
    {
        public Task<int> HandleAsync(Number request, CancellationToken ct) => Task.FromResult(request.Value * 2);
    }

    private sealed class Halving : IReplicaRequestHandler<Number, int>
    {
        public Task<int> HandleAsync(Number request, CancellationToken ct) => Task.FromResult(request.Value / 2);
    }
}
