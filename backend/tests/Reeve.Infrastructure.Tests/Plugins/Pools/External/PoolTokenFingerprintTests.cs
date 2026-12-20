using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.PluginHost.Grains.PoolCluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.External;

public sealed class PoolTokenFingerprintTests
{
    [Fact]
    public void The_fingerprint_a_pool_computes_from_its_token_is_the_one_the_backend_derives_from_the_stored_hash()
    {
        var token = PoolTokens.Generate();

        PoolTokenFingerprint.OfToken(token.Raw).Should().Be(PoolTokenFingerprint.OfHash(PoolTokens.Hash(token.Raw)));
        PoolTokenFingerprint.OfToken(token.Raw).Should().Be(PoolTokenFingerprint.OfHash(token.Hash));
    }

    [Fact]
    public void Two_tokens_have_different_fingerprints()
    {
        PoolTokenFingerprint.OfToken(PoolTokens.Generate().Raw).Should().NotBe(PoolTokenFingerprint.OfToken(PoolTokens.Generate().Raw));
    }
}
