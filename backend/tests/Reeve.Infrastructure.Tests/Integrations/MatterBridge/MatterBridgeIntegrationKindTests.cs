using AwesomeAssertions;
using Reeve.Domain.Entities;
using Xunit;

namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge;

public sealed class MatterBridgeIntegrationKindTests
{
    [Fact]
    public void MatterBridge_takes_the_next_fresh_ordinal_five_without_disturbing_the_existing_ones()
    {
        ((int)IntegrationKind.Oidc).Should().Be(2);
        Enum.IsDefined(typeof(IntegrationKind), 3).Should().BeFalse();
        Enum.IsDefined(typeof(IntegrationKind), 4).Should().BeFalse();
        ((int)IntegrationKind.MatterBridge).Should().Be(5);
    }
}
