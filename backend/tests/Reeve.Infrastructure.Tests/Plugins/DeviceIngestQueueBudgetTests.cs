using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class DeviceIngestQueueBudgetTests
{
    [Fact]
    public void Shared_budget_refuses_reservations_that_would_exceed_its_limit()
    {
        var processBudget = new DeviceIngestQueueBudget();

        processBudget.TryReserve(70, 100).Should().BeTrue();
        processBudget.TryReserve(40, 100).Should().BeFalse();
        processBudget.ReservedBytes.Should().Be(70);

        processBudget.Release(70);
        processBudget.TryReserve(40, 100).Should().BeTrue();
    }


}
