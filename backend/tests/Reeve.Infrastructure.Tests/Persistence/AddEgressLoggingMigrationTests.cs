using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Tests.Persistence;

public sealed class AddEgressLoggingMigrationTests
{
    private const string ModelOnlyConnection =
        "Host=model-only;Database=model-only;Username=model-only;Password=model-only";

    private static IModel Model()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(ModelOnlyConnection)
            .Options;
        using var context = new ReeveDbContext(options);
        return context.Model;
    }

    private static IEntityType Entity<T>() =>
        Model().FindEntityType(typeof(T)) ?? throw new InvalidOperationException($"{typeof(T).Name} is not mapped.");

    [Fact]
    public void Egress_tables_live_in_the_integration_schema()
    {
        var allowlist = Entity<EgressAllowlistEntry>();
        allowlist.GetTableName().Should().Be("egress_allowlist_entry");
        allowlist.GetSchema().Should().Be("integration");

        var blocked = Entity<BlockedEgressEvent>();
        blocked.GetTableName().Should().Be("blocked_egress_event");
        blocked.GetSchema().Should().Be("integration");
    }

    [Fact]
    public void Allowlist_kind_and_pattern_is_uniquely_indexed()
    {
        var index = Entity<EgressAllowlistEntry>().GetIndexes()
            .SingleOrDefault(candidate => candidate.GetDatabaseName() == "ix_egress_allowlist_entry_kind_pattern");

        index.Should().NotBeNull("one allowlist entry per (kind, pattern)");
        index!.IsUnique.Should().BeTrue();
        index.Properties.Cast<IReadOnlyProperty>().Select(property => property.GetColumnName())
            .Should().ContainInOrder("kind", "pattern");
    }

    [Fact]
    public void Blocked_event_carries_its_three_lookup_indexes()
    {
        var names = Entity<BlockedEgressEvent>().GetIndexes()
            .Select(index => index.GetDatabaseName())
            .ToList();

        names.Should().Contain("ix_blocked_egress_event_last_seen_utc");
        names.Should().Contain("ix_blocked_egress_event_host");
        names.Should().Contain("ix_blocked_egress_event_reason");
    }

    [Fact]
    public void Blocked_event_last_seen_index_is_descending()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(ModelOnlyConnection)
            .Options;
        using var context = new ReeveDbContext(options);
        var entityType = context.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(BlockedEgressEvent));
        entityType.Should().NotBeNull();

        var lastSeenIndex = entityType!.GetIndexes()
            .Single(index => index.Properties.Count == 1 && index.Properties[0].Name == "LastSeenUtc");

        lastSeenIndex.IsDescending.Should().NotBeNull("newest blocked-egress rows must be read first");
        lastSeenIndex.IsDescending!.Should().NotContain(false);
    }
}
