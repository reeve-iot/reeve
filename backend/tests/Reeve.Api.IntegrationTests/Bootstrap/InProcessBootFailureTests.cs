using AwesomeAssertions;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Reeve.Api.IntegrationTests.Bootstrap;

[Collection("IntegrationTests")]
public sealed class InProcessBootFailureTests(ReeveApiFactory factory)
{
    private const string InjectedFailure = "Injected: this host's boot fails its options validation.";

    [Fact]
    public void An_in_process_host_whose_boot_fails_throws_to_its_caller()
    {
        using var failing = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddOptions<BootProbe>().Validate(_ => false, InjectedFailure).ValidateOnStart()));

        var start = () => failing.CreateClient();

        start.Should().Throw<Exception>().Where(exception => exception.ToString().Contains(InjectedFailure));
    }

    private sealed class BootProbe;
}
