using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Api.Services;
using Reeve.Application.Abstractions;
using StackExchange.Redis;

namespace Reeve.Api.Tests.DependencyInjection;

public sealed class WorkflowWatcherRegistrationTests
{
    [Fact]
    public void Registration_resolves_the_Redis_registry_its_refresher_and_the_application_clock_without_a_coordination_mode()
    {
        var clock = new MarkerTimeProvider();
        var bus = Substitute.For<IClusterBus>();
        bus.Subscribe<RedisWorkflowWatcherRegistry.WorkflowWatcherChange>(
                Arg.Any<string>(), Arg.Any<Func<RedisWorkflowWatcherRegistry.WorkflowWatcherChange, CancellationToken, Task>>(),
                Arg.Any<Func<CancellationToken, Task>>())
            .Returns(Substitute.For<IDisposable>());
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(bus);
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        services.AddWorkflowWatcherServices();

        using var provider = services.BuildServiceProvider();
        var registry = provider.GetRequiredService<IWorkflowWatcherRegistry>();
        var hostedServices = provider.GetServices<IHostedService>().ToArray();

        Assert.IsType<RedisWorkflowWatcherRegistry>(registry);
        Assert.Contains(hostedServices, service => service is WorkflowWatcherLeaseService);
        Assert.Same(clock, provider.GetRequiredService<TimeProvider>());
    }

    private sealed class MarkerTimeProvider : TimeProvider { }
}
