using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Infrastructure.Tests.Cluster;

public sealed class OwnershipCoordinationModeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Explicit_setting_decides_the_mode(bool clustered)
    {
        new OwnershipCoordinationMode(Options.Create(new CoordinationOptions { Clustered = clustered }))
            .IsClustered.Should().Be(clustered);
    }

    [Fact]
    public void Unset_setting_is_not_clustered()
    {
        new OwnershipCoordinationMode(Options.Create(new CoordinationOptions())).IsClustered.Should().BeFalse();
    }

    [Fact]
    public void Empty_clustered_configuration_binds_as_unset()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Coordination:Clustered"] = "" })
            .Build();

        configuration.GetSection(CoordinationOptions.SectionName).Get<CoordinationOptions>()!
            .Clustered.Should().BeNull();
    }
}
