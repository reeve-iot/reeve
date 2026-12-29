using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Cluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster;

public sealed class PluginPoolStateTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    private static PluginPool Row(string id, string hash) => new(id, $"Pool {id}", hash, Now);

    [Fact]
    public void Every_row_is_in_the_state_under_its_id_with_its_hash()
    {
        var state = PluginPoolState.Build([Row("edge", "hash-edge"), Row("garage", "hash-garage")], null);

        state.TokenHashes.Should().BeEquivalentTo(new Dictionary<string, string> { ["edge"] = "hash-edge", ["garage"] = "hash-garage" });
    }

    [Fact]
    public void Only_a_pool_that_Reeve_deployed_owns_its_token()
    {
        var deployed = PluginPool.ForApplication("edge", "Edge", "hash-edge", "protected", Guid.NewGuid(), Now);

        var state = PluginPoolState.Build([deployed, Row("garage", "hash-garage")], null);

        state.OwnerOf("hash-edge").Should().Be("edge");
        state.OwnerOf("hash-garage").Should().BeNull();
        state.OwnerOf("hash-unknown").Should().BeNull();
    }

    [Fact]
    public void No_rows_make_an_empty_state()
    {
        PluginPoolState.Build([], null).TokenHashes.Should().BeEmpty();
    }

    [Fact]
    public void A_pool_id_is_kept_as_stored_and_not_folded()
    {
        var state = PluginPoolState.Build([Row("edge", "hash-edge")], null);

        state.TokenHashes.Should().ContainKey("edge").And.NotContainKey("EDGE");
    }

    [Fact]
    public void The_same_rows_return_the_previous_state_object()
    {
        var previous = PluginPoolState.Build([Row("edge", "hash-edge"), Row("garage", "hash-garage")], null);

        var next = PluginPoolState.Build([Row("garage", "hash-garage"), Row("edge", "hash-edge")], previous);

        next.Should().BeSameAs(previous);
    }

    [Fact]
    public void A_replaced_hash_makes_a_new_state()
    {
        var previous = PluginPoolState.Build([Row("edge", "hash-edge")], null);

        var next = PluginPoolState.Build([Row("edge", "hash-rotated")], previous);

        next.Should().NotBeSameAs(previous);
        next.TokenHashes["edge"].Should().Be("hash-rotated");
    }

    [Fact]
    public void A_removed_or_added_row_makes_a_new_state()
    {
        var previous = PluginPoolState.Build([Row("edge", "hash-edge"), Row("garage", "hash-garage")], null);

        PluginPoolState.Build([Row("edge", "hash-edge")], previous).Should().NotBeSameAs(previous);
        PluginPoolState.Build([Row("edge", "hash-edge"), Row("garage", "hash-garage"), Row("attic", "hash-attic")], previous)
            .Should().NotBeSameAs(previous);
    }

    [Fact]
    public void A_rename_of_a_pool_leaves_the_state_as_it_was()
    {
        var previous = PluginPoolState.Build([Row("edge", "hash-edge")], null);
        var renamed = Row("edge", "hash-edge");
        renamed.Rename("Renamed");

        PluginPoolState.Build([renamed], previous).Should().BeSameAs(previous);
    }

    [Fact]
    public void Printing_the_state_shows_no_hash()
    {
        var state = PluginPoolState.Build([Row("edge", "secret-hash-edge"), Row("garage", "secret-hash-garage")], null);

        var printed = state.ToString();

        printed.Should().NotContain("secret-hash");
        printed.Should().NotContain("edge");
    }
}
