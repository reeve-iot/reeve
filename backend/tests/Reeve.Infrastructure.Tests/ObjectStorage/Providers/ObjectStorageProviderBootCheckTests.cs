using AwesomeAssertions;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage.Providers;

public sealed class ObjectStorageProviderBootCheckTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("5")]
    [InlineData("null")]
    [InlineData("[\"cold\"]")]
    [InlineData("\"\"")]
    public void The_active_provider_is_the_database_when_the_recorded_value_is_not_a_provider_name(string? recorded)
    {
        ObjectStorageProviderBootCheck.ActiveName(recorded).Should().Be("db");
    }

    [Fact]
    public void The_active_provider_is_the_recorded_name()
    {
        ObjectStorageProviderBootCheck.ActiveName("\"cold\"").Should().Be("cold");
    }
}
