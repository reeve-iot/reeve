using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using AwesomeAssertions;
using Reeve.Egress;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class ListedRootTrustTests
{
    private sealed record Verdict(bool Trusted, IReadOnlyList<string>? Refused);

    private static async Task<Verdict> JudgeAsync(X509Certificate2 leaf, string host, X509Certificate2Collection roots)
    {
        await using var server = new LoopbackTlsServer(leaf);
        Verdict? verdict = null;
        var handshake = server.ConnectAsync(host, (_, certificate, chain, errors) =>
        {
            var trusted = ListedRootTrust.IsTrusted(roots, certificate as X509Certificate2, chain, errors);
            verdict = new Verdict(trusted, chain is null ? null : ListedRootTrust.RefusedStatus(chain));
            return trusted;
        });
        try
        {
            await handshake.WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The TLS handshake to '{host}' did not finish within 30 seconds.");
        }
        return verdict ?? throw new InvalidOperationException("The handshake never reached the validation callback.");
    }

    [Fact]
    public void A_chain_the_platform_accepts_is_trusted_without_roots()
    {
        ListedRootTrust.IsTrusted(new X509Certificate2Collection(), null, null, SslPolicyErrors.None).Should().BeTrue();
    }

    [Fact]
    public async Task A_leaf_signed_by_a_listed_root_is_trusted()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();

        var verdict = await JudgeAsync(leaf, "localhost", ca.AsCollection());

        verdict.Trusted.Should().BeTrue();
    }

    [Fact]
    public async Task A_leaf_signed_by_an_unlisted_root_is_refused_and_the_reason_is_kept_for_the_chain()
    {
        using var ca = new TestCa();
        using var other = new TestCa("Reeve other CA");
        using var leaf = ca.IssueServer();

        var verdict = await JudgeAsync(leaf, "localhost", other.AsCollection());

        verdict.Trusted.Should().BeFalse();
        verdict.Refused.Should().Contain(status => status == "PartialChain" || status == "UntrustedRoot");
    }

    [Fact]
    public async Task A_name_mismatch_is_refused_even_under_a_listed_root()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer("other.example");

        var matching = await JudgeAsync(leaf, "other.example", ca.AsCollection());
        var mismatched = await JudgeAsync(leaf, "localhost", ca.AsCollection());

        matching.Trusted.Should().BeTrue("the name matches here");
        mismatched.Trusted.Should().BeFalse("the certificate names another host");
    }
}
