using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PoolAssignmentsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    private static (string, object) Held(params (string Type, string Pool)[] rows) =>
        (PluginPoolAssignmentState.AggregateType,
            PluginPoolAssignmentState.Build([.. rows.Select(row => new PluginPoolAssignment(row.Type, row.Pool, Now))], null));

    [Fact]
    public void Before_the_first_generation_every_type_is_in_the_default_pool()
    {
        var assignments = new PoolAssignments(new FakeGenerationStore());

        assignments.PoolOf("acme.driver").Should().Be(PoolIds.Default);
    }

    [Fact]
    public void A_type_with_a_row_is_in_the_pool_of_the_row()
    {
        var generations = new FakeGenerationStore();
        generations.Publish(Held(("acme.driver", "edge")));

        new PoolAssignments(generations).PoolOf("Acme.Driver").Should().Be("edge");
    }

    [Fact]
    public void A_type_with_no_row_is_in_the_default_pool()
    {
        var generations = new FakeGenerationStore();
        generations.Publish(Held(("acme.driver", "edge")));

        new PoolAssignments(generations).PoolOf("acme.other").Should().Be(PoolIds.Default);
    }

    [Fact]
    public void A_later_generation_is_read_at_the_next_question()
    {
        var generations = new FakeGenerationStore();
        generations.Publish(Held(("acme.driver", "edge")));
        var assignments = new PoolAssignments(generations);
        assignments.PoolOf("acme.driver").Should().Be("edge");

        generations.Publish(Held(("acme.driver", "far")));

        assignments.PoolOf("acme.driver").Should().Be("far");
    }
}
