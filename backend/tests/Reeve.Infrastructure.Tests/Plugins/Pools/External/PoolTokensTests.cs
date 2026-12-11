using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools.External;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.External;

public sealed class PoolTokensTests
{
    [Fact]
    public void A_generated_token_is_the_prefix_and_forty_three_url_safe_characters()
    {
        var token = PoolTokens.Generate();

        token.Raw.StartsWith(PoolTokens.Prefix, StringComparison.Ordinal).Should().BeTrue("a pool token starts with its prefix");
        (token.Raw.Length - PoolTokens.Prefix.Length).Should().Be(43);
        token.Raw[PoolTokens.Prefix.Length..].All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_').Should().BeTrue("the body is URL-safe");
    }

    [Fact]
    public void A_generated_token_parses_and_its_hash_is_the_hash_of_its_raw_form()
    {
        var token = PoolTokens.Generate();

        PoolTokens.TryParse(token.Raw).Should().BeTrue("a generated token parses");
        (token.Hash == PoolTokens.Hash(token.Raw)).Should().BeTrue("the generated hash is the hash of the raw token");
    }

    [Fact]
    public void Two_spellings_of_one_token_are_the_same_and_two_tokens_are_not()
    {
        var token = PoolTokens.Generate();

        PoolTokens.Same(token.Raw, new string(token.Raw)).Should().BeTrue();
        PoolTokens.Same(token.Raw, PoolTokens.Generate().Raw).Should().BeFalse();
    }

    [Fact]
    public void Two_generated_tokens_differ_in_raw_form_and_in_hash()
    {
        var first = PoolTokens.Generate();
        var second = PoolTokens.Generate();

        (first.Raw != second.Raw).Should().BeTrue("two tokens are drawn independently");
        (first.Hash != second.Hash).Should().BeTrue("two tokens hash differently");
    }

    [Fact]
    public void The_hash_is_the_lowercase_hex_sha256_of_the_utf8_text()
    {
        PoolTokens.Hash("abc").Should().Be("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");
    }

    [Fact]
    public void A_generated_token_hash_is_sixty_four_lowercase_hex_characters()
    {
        var hash = PoolTokens.Generate().Hash;

        hash.Length.Should().Be(64);
        hash.All(ch => char.IsAsciiHexDigitLower(ch)).Should().BeTrue("the hash is lowercase hex");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void An_absent_or_blank_token_does_not_parse(string? raw)
    {
        PoolTokens.TryParse(raw).Should().BeFalse();
    }

    [Fact]
    public void A_token_of_another_prefix_does_not_parse()
    {
        PoolTokens.TryParse("rwt_" + new string('a', 43)).Should().BeFalse();
        PoolTokens.TryParse(new string('a', 47)).Should().BeFalse();
    }

    [Theory]
    [InlineData(42)]
    [InlineData(44)]
    [InlineData(0)]
    public void A_body_that_is_not_forty_three_characters_does_not_parse(int length)
    {
        PoolTokens.TryParse(PoolTokens.Prefix + new string('a', length)).Should().BeFalse();
    }

    [Theory]
    [InlineData('+')]
    [InlineData('/')]
    [InlineData('=')]
    [InlineData(' ')]
    [InlineData('.')]
    public void A_body_with_a_character_outside_the_url_safe_alphabet_does_not_parse(char bad)
    {
        PoolTokens.TryParse(PoolTokens.Prefix + new string('a', 42) + bad).Should().BeFalse();
    }

    [Fact]
    public void A_generated_token_prints_neither_itself_nor_its_hash()
    {
        var token = PoolTokens.Generate();
        var printed = token.ToString() ?? string.Empty;

        printed.Contains(token.Raw, StringComparison.Ordinal).Should().BeFalse("the token does not print its raw form");
        printed.Contains(token.Hash, StringComparison.Ordinal).Should().BeFalse("the token does not print its hash");
    }
}
