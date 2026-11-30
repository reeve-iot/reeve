using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Contracts;
using Reeve.Infrastructure.Authentication;

namespace Reeve.Api.IntegrationTests.Authentication;

[Collection("IntegrationTests")]
public sealed class SessionCookieClockTests(ReeveApiFactory factory)
{
    [Fact]
    public void Session_scheme_reads_the_wall_clock_not_the_workflow_clock()
    {
        var options = factory.Services
            .GetRequiredService<IOptionsMonitor<SessionCookieAuthenticationOptions>>()
            .Get(SessionCookieDefaults.SchemeName);

        factory.Services.GetRequiredService<TimeProvider>().Should().NotBeSameAs(TimeProvider.System,
            "the premise: the container's TimeProvider is the host's controllable clock");
        options.TimeProvider.Should().BeSameAs(TimeProvider.System,
            "cookie expiry is for the browser, and a test clock set to May would expire the session on the spot");
    }
}
