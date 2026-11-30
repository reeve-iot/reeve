using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.Tests.Persistence;

public sealed class PrimaryConnectionStringAutoPrepareTests
{
    private static readonly IConfiguration Empty = new ConfigurationBuilder().Build();

    [Fact]
    public void An_operator_supplied_auto_prepare_setting_survives_the_bounds()
    {
        var bound = PrimaryConnectionString.Bound(Empty, "Host=localhost;Max Auto Prepare=12;Auto Prepare Min Usages=3");

        bound.MaxAutoPrepare.Should().Be(12);
        bound.AutoPrepareMinUsages.Should().Be(3);
    }
}
