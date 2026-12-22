using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IdentityModel.Tokens;
using Reeve.Infrastructure.Authentication;
using Reeve.Tests.Shared.Fakes;

namespace Reeve.Infrastructure.Tests.Authentication;

public sealed class ChallengeBindingTests
{
    [Fact]
    public void Compute_agrees_with_the_PKCE_code_challenge_this_repo_already_emits()
    {
        const string verifier = "IIL2gCG3iJ4mHFPqvVXcW9Bs0Nn7dRkT1oAuZyXbEqM";
        var expected = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.UTF8.GetBytes(verifier)));

        ChallengeBinding.Compute(verifier).Should().Be(expected);
        ChallengeBinding.Compute(verifier).Should().HaveLength(43, "base64url SHA-256 is 43 chars unpadded");
    }

    [Fact]
    public void Matches_accepts_only_the_exact_verifier()
    {
        const string verifier = "IIL2gCG3iJ4mHFPqvVXcW9Bs0Nn7dRkT1oAuZyXbEqM";
        var commitment = ChallengeBinding.Compute(verifier);

        ChallengeBinding.Matches(verifier, commitment).Should().BeTrue();
        ChallengeBinding.Matches(verifier + "x", commitment).Should().BeFalse();
        ChallengeBinding.Matches("completely-different", commitment).Should().BeFalse();
    }

    [Theory]
    [InlineData(null, "some-commitment")]
    [InlineData("", "some-commitment")]
    [InlineData("some-verifier", null)]
    [InlineData("some-verifier", "")]
    [InlineData(null, null)]
    public void Matches_fails_CLOSED_when_either_side_is_absent(string? verifier, string? commitment)
    {
        ChallengeBinding.Matches(verifier, commitment).Should().BeFalse();
    }

    [Fact]
    public void A_malformed_verifier_is_rejected_rather_than_throwing()
    {
        ChallengeBinding.Matches("!!! not base64 at all \u0000", ChallengeBinding.Compute("x"))
            .Should().BeFalse();
    }

    [Fact]
    public async Task The_in_memory_store_round_trips_the_commitment_and_Peek_surfaces_it()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var store = new InMemoryTotpChallengeStore(cache);
        var commitment = ChallengeBinding.Compute("verifier-abc");

        var token = await store.CreateChallengeAsync(Guid.NewGuid(), "password", commitment);

        (await store.PeekAsync(token))!.BindingChallenge.Should().Be(commitment);
        (await store.ResolveAsync(token))!.BindingChallenge.Should().Be(commitment,
            "a wrong-code attempt must not strip the binding off the entry it rewrites");
    }

    [Fact]
    public async Task A_challenge_minted_without_a_commitment_is_readable_but_unbindable()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var store = new InMemoryTotpChallengeStore(cache);

        var token = await store.CreateChallengeAsync(Guid.NewGuid(), "password");

        (await store.PeekAsync(token))!.BindingChallenge.Should().BeNull();
        ChallengeBinding.Matches("anything", (await store.PeekAsync(token))!.BindingChallenge).Should().BeFalse();
    }
}
