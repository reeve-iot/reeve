using System.Reflection;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Reeve.Mobile.Core.Services;

namespace Reeve.Mobile.Tests;

public sealed class ChallengeBindingTests
{
    private const string Base64UrlVerifierPattern = "^[A-Za-z0-9_-]{43}$";

    [Fact]
    public void A_fresh_binding_holds_nothing()
    {
        new ChallengeBinding().Verifier.Should().BeNull(
            "an app that has not started a sign-in has no authority over any challenge");
    }

    [Fact]
    public void Mint_produces_a_43_character_base64url_verifier_and_hands_it_back()
    {
        var binding = new ChallengeBinding();

        var minted = binding.Mint();

        minted.Should().MatchRegex(Base64UrlVerifierPattern);
        binding.Verifier.Should().Be(
            minted,
            "the caller sends the returned value on the login request and the reader presents it again at "
            + "verify — if those two ever differ, every second factor 401s with challenge_expired");
    }

    [Fact]
    public void Mint_never_produces_the_same_verifier_twice()
    {
        var binding = new ChallengeBinding();

        var minted = Enumerable.Range(0, 64).Select(_ => binding.Mint()).ToList();

        minted.Distinct(StringComparer.Ordinal).Should().HaveCount(64);
    }

    [Fact]
    public void A_second_mint_replaces_the_first()
    {
        var binding = new ChallengeBinding();
        var first = binding.Mint();

        var second = binding.Mint();

        second.Should().NotBe(first);
        binding.Verifier.Should().Be(second);
    }

    [Fact]
    public void Clear_drops_the_verifier_and_is_idempotent()
    {
        var binding = new ChallengeBinding();
        binding.Mint();

        var act = () => { binding.Clear(); binding.Clear(); };

        act.Should().NotThrow();
        binding.Verifier.Should().BeNull();
    }

    [Fact]
    public void Nothing_can_put_a_verifier_into_the_binding_except_minting_it()
    {
        var type = typeof(ChallengeBinding);

        type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.CanWrite)
            .Should().BeEmpty("a settable property is a way in that is not Mint()");

        type.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
            .SelectMany(constructor => constructor.GetParameters())
            .Should().BeEmpty("a constructor argument is a way in that is not Mint()");

        type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(method => !method.IsSpecialName)
            .SelectMany(method => method.GetParameters())
            .Should().BeEmpty(
                "no public method declared on this type may take an argument — Mint() and Clear() take none, and "
                + "anything that did would be accepting a verifier this process did not generate");

        type.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(field => !field.IsLiteral)
            .Should().BeEmpty("a public field is a way in that is not Mint()");

        type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(method => !method.IsSpecialName)
            .SelectMany(method => method.GetParameters())
            .Should().BeEmpty("a static method taking an argument is a way in that is not Mint()");
    }
}
