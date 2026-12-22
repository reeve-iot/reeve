using AwesomeAssertions;
using Reeve.Application.Configuration;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Repositories.Reconciling;
using Xunit;

namespace Reeve.Infrastructure.Tests.Repositories;

public sealed class IndexesConfigTests
{
    private static ResourceIndex Row(string name, int priority, bool enabled = true, Guid? credential = null)
    {
        var row = new ResourceIndex(Guid.NewGuid(), name, $"https://{name}.example.org/index.json", "main", priority, credential, Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        if (!enabled) row.UpdateSettings(name, priority, credential, enabled: false);
        return row;
    }

    [Fact]
    public void The_record_carries_the_configuration_of_every_row_and_nothing_of_its_sync_state()
    {
        var credential = Guid.NewGuid();
        var row = Row("acme", 7, enabled: false, credential);
        row.MarkSyncSuccess("etag", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

        var config = IndexesConfigGroup.Build([row]);

        config.Indexes.Should().ContainSingle().Which.Should().Be(
            new IndexConfig(row.Id, "acme", "https://acme.example.org/index.json", "main", 7, false, credential));
    }

    [Fact]
    public void Enabled_indexes_come_by_priority_descending_then_name()
    {
        var config = IndexesConfigGroup.Build([Row("b", 1), Row("a", 1), Row("top", 9), Row("off", 50, enabled: false)]);

        config.EnabledByPriority().Select(i => i.Name).Should().Equal("top", "a", "b");
    }

    [Fact]
    public void Names_at_one_priority_are_ordered_regardless_of_case()
    {
        var config = IndexesConfigGroup.Build([Row("Beta", 1), Row("acme", 1), Row("Cora", 1)]);

        config.EnabledByPriority().Select(i => i.Name).Should().Equal("acme", "Beta", "Cora");
    }
}
