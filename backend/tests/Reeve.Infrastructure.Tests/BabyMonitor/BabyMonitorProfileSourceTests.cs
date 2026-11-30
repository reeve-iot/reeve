using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Infrastructure.Tests.BabyMonitor;

public sealed class BabyMonitorProfileSourceTests
{
    [Fact]
    public async Task With_the_deployment_option_off_the_source_answers_disabled_without_opening_a_scope()
    {
        var scopes = Substitute.For<IServiceScopeFactory>();
        scopes.CreateScope().Returns(_ => throw new InvalidOperationException("The disabled source must not reach the database."));
        var source = new BabyMonitorProfileSource(scopes, Options.Create(new BabyMonitorOptions { Enabled = false }));

        var household = await source.LoadAsync(CancellationToken.None);

        household.Enabled.Should().BeFalse();
        household.Profiles.Should().BeEmpty();
    }
}
