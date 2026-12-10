using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.DependencyInjection;

public sealed class HostStartMomentRegistrationTests
{
    [Fact]
    public async Task The_start_moment_is_taken_when_the_application_has_started()
    {
        using var applicationStarted = new CancellationTokenSource();
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStarted.Returns(applicationStarted.Token);
        var services = CooldownGateRegistrationTests.BuildServices(
            clustered: false, CooldownGateRegistrationTests.UnreachableRedis(), lifetime);
        await using var provider = services.BuildServiceProvider();

        var hosted = HostedStartMoments(services, provider).Single();
        await hosted.StartAsync(CancellationToken.None);
        provider.GetRequiredService<HostStartMoment>().At.Should().BeNull();
        await applicationStarted.CancelAsync();

        provider.GetRequiredService<HostStartMoment>().Should().BeSameAs(hosted);
        hosted.At.Should().NotBeNull();
    }

    private static IEnumerable<HostStartMoment> HostedStartMoments(IServiceCollection services, IServiceProvider provider)
    {
        foreach (var descriptor in services.Where(d => d.ServiceType == typeof(IHostedService) && d.ImplementationFactory is not null))
        {
            IHostedService? built;
            try
            {
                built = descriptor.ImplementationFactory!(provider) as IHostedService;
            }
            catch (InvalidOperationException)
            {
                continue;
            }

            if (built is HostStartMoment moment)
                yield return moment;
        }
    }
}
