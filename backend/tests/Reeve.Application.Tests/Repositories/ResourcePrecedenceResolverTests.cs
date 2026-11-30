using AwesomeAssertions;
using Reeve.Application.Repositories;
using Xunit;

namespace Reeve.Application.Tests.Repositories;

public class ResourcePrecedenceResolverTests
{
    private static ResourceIdentity Id(string id) => ResourceIdentity.Of("plugin", id);

    [Fact]
    public void Standalone_wins_when_no_index_covers_it()
    {
        var resolved = ResourcePrecedenceResolver.Resolve(
            [new StandaloneResource(Id("a"), "1.0.0")],
            []);

        resolved.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new { Origin = "standalone", Version = "1.0.0", Yanked = false });
    }

    [Fact]
    public void Index_beats_standalone_for_same_identity()
    {
        var resolved = ResourcePrecedenceResolver.Resolve(
            [new StandaloneResource(Id("a"), "1.0.0")],
            [new IndexedResource(Id("a"), "acme", Priority: 0, Version: "1.2.0", Yanked: false)]);

        var r = resolved.Should().ContainSingle().Subject;
        r.Origin.Should().Be("index:acme");
        r.Version.Should().Be("1.2.0");
    }

    [Fact]
    public void Higher_priority_index_wins()
    {
        var resolved = ResourcePrecedenceResolver.Resolve(
            [],
            [
                new IndexedResource(Id("a"), "low", Priority: 1, Version: "1.0.0", Yanked: false),
                new IndexedResource(Id("a"), "high", Priority: 5, Version: "2.0.0", Yanked: false),
            ]);

        var r = resolved.Should().ContainSingle().Subject;
        r.Origin.Should().Be("index:high");
        r.Version.Should().Be("2.0.0");
    }

    [Fact]
    public void Equal_priority_breaks_deterministically_by_name()
    {
        var resolved = ResourcePrecedenceResolver.Resolve(
            [],
            [
                new IndexedResource(Id("a"), "bbb", Priority: 1, Version: "1", Yanked: false),
                new IndexedResource(Id("a"), "aaa", Priority: 1, Version: "2", Yanked: false),
            ]);

        resolved.Should().ContainSingle().Which.Origin.Should().Be("index:aaa");
    }

    [Fact]
    public void Yanked_winning_entry_is_surfaced_as_yanked()
    {
        var resolved = ResourcePrecedenceResolver.Resolve(
            [],
            [new IndexedResource(Id("a"), "acme", Priority: 0, Version: null, Yanked: true)]);

        resolved.Should().ContainSingle().Which.Yanked.Should().BeTrue();
    }

    [Fact]
    public void Distinct_identities_are_all_returned()
    {
        var resolved = ResourcePrecedenceResolver.Resolve(
            [new StandaloneResource(Id("a"), "1.0.0")],
            [new IndexedResource(Id("b"), "acme", 0, "2.0.0", false)]);

        resolved.Should().HaveCount(2);
    }
}
