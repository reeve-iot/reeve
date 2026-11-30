using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Reeve.Infrastructure.Automations;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.DependencyInjection;

public sealed class SuspensionGaugeRegistrationTests
{
    [Fact]
    public async Task The_host_starts_the_initializer_that_points_the_gauge_at_the_store()
    {
        var services = TriggerRunDispatcherRegistrationTests.InfrastructureServices();

        var hosted = services.Where(d => d.ServiceType == typeof(IHostedService)).ToList();
        await using var provider = services.BuildServiceProvider();

        hosted.Should().Contain(d => Resolves(d, provider) is SuspensionGaugeInitializer);
    }

    private static object? Resolves(ServiceDescriptor descriptor, IServiceProvider provider)
    {
        try
        {
            return descriptor.ImplementationFactory?.Invoke(provider) ?? descriptor.ImplementationInstance;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
