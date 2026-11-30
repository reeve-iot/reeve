using AwesomeAssertions;
using Reeve.Mobile.Core.Models;

namespace Reeve.Mobile.Tests;

public sealed class ApiServerDefaultsTests
{
    [Fact]
    public void The_shipped_server_address_is_a_usable_absolute_url()
    {
        Uri.TryCreate(ApiServerDefaults.DefaultBaseUrl, UriKind.Absolute, out var uri).Should().BeTrue();
        uri!.Scheme.Should().Be(Uri.UriSchemeHttps);
    }
}
