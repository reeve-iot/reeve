using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Infrastructure.DependencyInjection;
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
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-10-23T08:15:00Z"));
        await using var provider = CooldownGateRegistrationTests.BuildProvider(
            clustered: false, CooldownGateRegistrationTests.UnreachableRedis(), lifetime, clock);

        var hosted = provider.GetServices<IHostedService>().OfType<HostStartMoment>().Single();
        await hosted.StartAsync(CancellationToken.None);
        provider.GetRequiredService<HostStartMoment>().At.Should().BeNull();
        await applicationStarted.CancelAsync();

        provider.GetRequiredService<HostStartMoment>().Should().BeSameAs(hosted);
        hosted.At.Should().Be(clock.GetUtcNow());
    }
}
