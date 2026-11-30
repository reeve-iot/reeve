using AwesomeAssertions;
using Reeve.Application.Repositories;
using Xunit;

namespace Reeve.Application.Tests.Repositories;

public class IndexManifestPublisherTests
{
    private const string ValidKey = "cBRVRW8USjsP1GEff8x7fynepDJlyamt4Y05VY2//I8=";

    private static string Index(string? publisherBlock) => $$"""
    {
      "schemaVersion": 1,
      {{(publisherBlock is null ? "" : $"\"publisher\": {publisherBlock},")}}
      "entries": [
        { "type": "plugin", "id": "matter", "source": "oci", "ref": "registry.example/matter:1.0.0", "version": "1.0.0" }
      ]
    }
    """;

    [Fact]
    public void Parses_an_index_level_publisher_block()
    {
        var manifest = IndexManifestParser.Parse(
            Index($$"""{ "name": "reeve", "publicKeyEd25519": "{{ValidKey}}", "signedBy": "reeve" }"""));

        manifest.Publisher.Should().NotBeNull();
        manifest.Publisher!.Name.Should().Be("reeve");
        manifest.Publisher.PublicKeyEd25519.Should().Be(ValidKey);
        manifest.Publisher.SignedBy.Should().Be("reeve");
        manifest.PublisherWarning.Should().BeNull();
    }

    [Fact]
    public void An_index_without_the_block_parses_exactly_as_before()
    {
        var manifest = IndexManifestParser.Parse(Index(null));

        manifest.Publisher.Should().BeNull("an older index must keep working unchanged");
        manifest.PublisherWarning.Should().BeNull("absence is not a problem worth reporting");
        manifest.Entries.Should().HaveCount(1);
    }

    [Theory]
    [InlineData("""{ "name": "reeve" }""", "publicKeyEd25519")]
    [InlineData("""{ "publicKeyEd25519": "not base64 at all!!" }""", "base64")]
    [InlineData("""{ "publicKeyEd25519": "c2hvcnQ=" }""", "32 bytes")]
    [InlineData("\"a string, not an object\"", "object")]
    public void A_malformed_block_is_reported_and_treated_as_absent(string block, string expectedHint)
    {
        var manifest = IndexManifestParser.Parse(Index(block));

        manifest.Publisher.Should().BeNull();
        manifest.PublisherWarning.Should().NotBeNull().And.Subject.As<string>()
            .Should().Contain(expectedHint);
        manifest.Entries.Should().HaveCount(1,
            "one bad publisher block must never abort an otherwise valid index");
    }

    [Fact]
    public void A_malformed_block_never_throws()
    {
        var act = () => IndexManifestParser.Parse(Index("""{ "publicKeyEd25519": 42 }"""));

        act.Should().NotThrow("the parser tolerates unknown entry types the same way — a forward-looking " +
                              "or broken block must degrade, not take the whole index down");
    }

    [Fact]
    public void Surrounding_whitespace_in_the_key_is_trimmed()
    {
        var manifest = IndexManifestParser.Parse(
            Index($$"""{ "publicKeyEd25519": "  {{ValidKey}}  " }"""));

        manifest.Publisher.Should().NotBeNull();
        manifest.Publisher!.PublicKeyEd25519.Should().Be(ValidKey);
    }
}
