using AwesomeAssertions;
using Reeve.Domain.Entities;
using Xunit;

namespace Reeve.Domain.Tests;

public sealed class ResourceIndexPublisherKeyTests
{
    private static readonly string Key = Convert.ToBase64String(Enumerable.Repeat((byte)3, 1952).ToArray());

    private static ResourceIndex Index() => new(
        Guid.NewGuid(), "Official", "https://example.com/index.json", "main", 0,
        null, Guid.NewGuid(), DateTimeOffset.UnixEpoch);

    [Fact]
    public void An_index_declares_no_publisher_key_by_default()
    {
        var index = Index();

        index.PublisherPublicKeyMlDsa65.Should().BeNull();
        index.PublisherSignedByIdentifier.Should().BeNull();
    }

    [Fact]
    public void Records_the_declared_publisher_key()
    {
        var index = Index();

        index.SetPublisherKey(Key, "reeve");

        index.PublisherPublicKeyMlDsa65.Should().Be(Key);
        index.PublisherSignedByIdentifier.Should().Be("reeve");
    }

    [Fact]
    public void Clears_the_key_when_the_index_stops_declaring_a_publisher()
    {
        var index = Index();
        index.SetPublisherKey(Key, "reeve");

        index.SetPublisherKey(null, null);

        index.PublisherPublicKeyMlDsa65.Should().BeNull();
        index.PublisherSignedByIdentifier.Should().BeNull(
            "an identity without a key would leave a stale label attached to nothing");
    }

    [Fact]
    public void Trims_and_normalizes_blank_to_null()
    {
        var index = Index();

        index.SetPublisherKey($"  {Key} ", "  reeve  ");
        index.PublisherPublicKeyMlDsa65.Should().Be(Key);
        index.PublisherSignedByIdentifier.Should().Be("reeve");

        index.SetPublisherKey("   ", "reeve");
        index.PublisherPublicKeyMlDsa65.Should().BeNull();
        index.PublisherSignedByIdentifier.Should().BeNull();
    }
}
