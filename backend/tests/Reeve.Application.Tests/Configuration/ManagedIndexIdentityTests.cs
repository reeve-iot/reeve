using AwesomeAssertions;
using Reeve.Application.Configuration;
using Xunit;

namespace Reeve.Application.Tests.Configuration;

public sealed class ManagedIndexIdentityTests
{
    [Theory]
    [InlineData("acme", "acme")]
    [InlineData("  acme  ", "acme")]
    [InlineData("ACME-One", "acme-one")]
    [InlineData("\t Mixed-Case \n", "mixed-case")]
    public void A_key_is_normalised_by_trimming_and_lowercasing(string key, string expected)
    {
        ManagedIndexIdentity.Normalise(key).Should().Be(expected);
    }

    [Fact]
    public void The_row_id_of_a_key_never_changes_between_releases()
    {
        ManagedIndexIdentity.RowId("acme").Should().Be(Guid.Parse("1b36ddf8-93d6-5688-ab37-2b14bb671679"));
    }

    [Fact]
    public void The_credential_id_of_a_key_never_changes_between_releases()
    {
        ManagedIndexIdentity.CredentialId("acme").Should().Be(Guid.Parse("dc8fb048-634d-52e2-b5a4-bfc52bb7a560"));
    }

    [Theory]
    [InlineData("ACME")]
    [InlineData("  acme ")]
    public void Spellings_of_a_key_that_normalise_alike_share_the_row_id_and_the_credential_id(string spelling)
    {
        ManagedIndexIdentity.RowId(spelling).Should().Be(ManagedIndexIdentity.RowId("acme"));
        ManagedIndexIdentity.CredentialId(spelling).Should().Be(ManagedIndexIdentity.CredentialId("acme"));
    }

    [Fact]
    public void Different_keys_get_different_ids()
    {
        ManagedIndexIdentity.RowId("acme").Should().NotBe(ManagedIndexIdentity.RowId("globex"));
        ManagedIndexIdentity.CredentialId("acme").Should().NotBe(ManagedIndexIdentity.CredentialId("globex"));
    }

    [Fact]
    public void The_row_and_the_credential_of_one_key_never_share_an_id()
    {
        ManagedIndexIdentity.RowId("acme").Should().NotBe(ManagedIndexIdentity.CredentialId("acme"));
    }

    [Fact]
    public void Name_based_ids_follow_RFC_4122_for_version_5()
    {
        var dns = Guid.Parse("6ba7b810-9dad-11d1-80b4-00c04fd430c8");

        ManagedIndexIdentity.NameBased(dns, "www.example.com").Should().Be(Guid.Parse("2ed6657d-e927-568b-95e1-2665a8aea6a2"));
    }

    [Fact]
    public void A_name_based_id_depends_on_its_namespace_and_on_its_name()
    {
        var dns = Guid.Parse("6ba7b810-9dad-11d1-80b4-00c04fd430c8");
        var url = Guid.Parse("6ba7b811-9dad-11d1-80b4-00c04fd430c8");

        ManagedIndexIdentity.NameBased(dns, "a").Should().NotBe(ManagedIndexIdentity.NameBased(url, "a"));
        ManagedIndexIdentity.NameBased(dns, "a").Should().NotBe(ManagedIndexIdentity.NameBased(dns, "b"));
        ManagedIndexIdentity.NameBased(dns, "a").Should().Be(ManagedIndexIdentity.NameBased(dns, "a"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("a-key-that-is-rather-longer-than-the-others-0123456789")]
    [InlineData("ünïcode")]
    public void Every_id_carries_the_version_5_and_the_RFC_4122_variant_bits(string name)
    {
        var text = ManagedIndexIdentity.NameBased(Guid.NewGuid(), name).ToString("D");

        text[14].Should().Be('5');
        "89ab".Should().Contain(text[19].ToString());
    }

    [Fact]
    public void A_name_with_non_ascii_characters_is_hashed_as_its_utf8_bytes()
    {
        var namespaceId = Guid.Parse("6ba7b810-9dad-11d1-80b4-00c04fd430c8");

        ManagedIndexIdentity.NameBased(namespaceId, "zażółć").Should().Be(Guid.Parse("cc2ba7e9-8a4f-5e28-a1e6-5bdbf89dcc60"));
    }

    [Fact]
    public void A_name_based_v8_id_is_stable_for_a_namespace_and_name_and_carries_version_8_and_the_rfc_variant()
    {
        var namespaceId = Guid.Parse("6f1d3c52-9a47-4e0b-8c61-5b2e7d94a1c3");

        var id = ManagedIndexIdentity.NameBasedV8(namespaceId, "example");

        id.Should().Be(ManagedIndexIdentity.NameBasedV8(namespaceId, "example"));
        var text = id.ToString("D");
        text[14].Should().Be('8');
        "89ab".Should().Contain(text[19].ToString());
    }

    [Fact]
    public void A_name_based_v8_id_differs_by_namespace_and_by_name()
    {
        var first = Guid.Parse("6f1d3c52-9a47-4e0b-8c61-5b2e7d94a1c3");
        var second = Guid.Parse("3b7e5a14-62c9-4d08-9f3a-8e1d0c4b7a26");

        ManagedIndexIdentity.NameBasedV8(first, "a").Should().NotBe(ManagedIndexIdentity.NameBasedV8(second, "a"));
        ManagedIndexIdentity.NameBasedV8(first, "a").Should().NotBe(ManagedIndexIdentity.NameBasedV8(first, "b"));
    }
}
