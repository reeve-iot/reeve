using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Workflows.Grains;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Debugging;

public sealed class ExpiringEntriesTests
{
    [Fact]
    public void A_removed_entry_is_gone_and_the_others_stay()
    {
        var entries = new ExpiringEntries<string, int>(new FakeTimeProvider());
        entries.Set("a", 1, TimeSpan.FromHours(1));
        entries.Set("b", 2, TimeSpan.FromHours(1));

        entries.Remove("a");

        entries.TryGet("a", out _).Should().BeFalse();
        entries.TryGet("b", out var kept).Should().BeTrue();
        kept.Should().Be(2);
    }
}
