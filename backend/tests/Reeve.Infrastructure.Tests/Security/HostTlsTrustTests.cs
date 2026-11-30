using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using AwesomeAssertions;
using Reeve.Infrastructure.Security;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class HostTlsTrustTests
{
    private static HostTlsTrust Listing(params TestCa[] authorities)
    {
        var roots = new X509Certificate2Collection();
        foreach (var authority in authorities)
        {
            roots.AddRange(authority.AsCollection());
        }

        return HostTlsTrust.FromRoots(roots);
    }

    [Fact]
    public async Task An_empty_list_refuses_a_certificate_the_platform_does_not_trust()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();
        await using var server = new LoopbackTlsServer(leaf);

        var accepted = await server.ConnectAsync("localhost", Listing().ValidationCallback);

        accepted.Should().BeFalse();
    }

    [Fact]
    public async Task A_listed_ca_is_accepted()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();
        await using var server = new LoopbackTlsServer(leaf);

        var accepted = await server.ConnectAsync("localhost", Listing(ca).ValidationCallback);

        accepted.Should().BeTrue();
    }

    [Fact]
    public async Task A_wrong_host_name_is_refused_even_when_its_ca_is_listed()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer("other.example");
        await using var server = new LoopbackTlsServer(leaf);
        var trust = Listing(ca);

        (await server.ConnectAsync("other.example", trust.ValidationCallback)).Should().BeTrue("the name matches here");
        (await server.ConnectAsync("localhost", trust.ValidationCallback)).Should().BeFalse("the certificate names another host");
    }

    [Fact]
    public async Task An_expired_leaf_is_refused_even_when_its_ca_is_listed()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer(expired: true);
        await using var server = new LoopbackTlsServer(leaf);

        var accepted = await server.ConnectAsync("localhost", Listing(ca).ValidationCallback);

        accepted.Should().BeFalse();
    }

    [Fact]
    public async Task A_different_listed_ca_is_refused()
    {
        using var signer = new TestCa("Signer");
        using var listed = new TestCa("Listed but not the signer");
        using var leaf = signer.IssueServer();
        await using var server = new LoopbackTlsServer(leaf);

        var accepted = await server.ConnectAsync("localhost", Listing(listed).ValidationCallback);

        accepted.Should().BeFalse();
    }

    [Fact]
    public async Task Any_of_several_listed_cas_is_enough()
    {
        using var other = new TestCa("Other");
        using var signer = new TestCa("Signer");
        using var leaf = signer.IssueServer();
        await using var server = new LoopbackTlsServer(leaf);

        var accepted = await server.ConnectAsync("localhost", Listing(other, signer).ValidationCallback);

        accepted.Should().BeTrue();
    }

    [Fact]
    public void Intermediates_the_peer_sent_are_used_even_when_the_platform_path_does_not_contain_them()
    {
        using var root = new TestCa();
        using var intermediate = root.Intermediate();
        using var leaf = intermediate.IssueServer();
        using var withSent = new X509Chain();
        withSent.ChainPolicy.ExtraStore.Add(intermediate.Certificate);
        using var withoutSent = new X509Chain();
        var trust = Listing(root);

        trust.IsTrusted(leaf, withSent, SslPolicyErrors.RemoteCertificateChainErrors).Should().BeTrue();
        trust.IsTrusted(leaf, withoutSent, SslPolicyErrors.RemoteCertificateChainErrors).Should().BeFalse(
            "without the intermediate the leaf cannot be chained to the listed root");
    }

    [Fact]
    public async Task An_intermediate_the_server_sent_links_the_leaf_to_the_listed_root()
    {
        using var root = new TestCa("Root");
        using var intermediate = root.Intermediate();
        using var leaf = intermediate.IssueServer();
        await using var sending = new LoopbackTlsServer(leaf, intermediate.Certificate);
        await using var silent = new LoopbackTlsServer(leaf);
        var trust = Listing(root);

        (await sending.ConnectAsync("localhost", trust.ValidationCallback)).Should().BeTrue();
        (await silent.ConnectAsync("localhost", trust.ValidationCallback)).Should().BeFalse(
            "without the intermediate the leaf cannot be chained to the listed root");
    }

    [Fact]
    public async Task A_leaf_that_is_not_for_server_authentication_is_refused()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer(clientAuthOnly: true);
        await using var server = new LoopbackTlsServer(leaf);

        var accepted = await server.ConnectAsync("localhost", Listing(ca).ValidationCallback);

        accepted.Should().BeFalse();
    }

    [Fact]
    public void A_clean_platform_verdict_is_accepted_whatever_the_list_holds()
    {
        Listing().IsTrusted(null, null, SslPolicyErrors.None).Should().BeTrue();
    }

    [Fact]
    public void A_missing_certificate_is_refused_even_with_a_list()
    {
        using var ca = new TestCa();
        var trust = Listing(ca);

        trust.IsTrusted(null, null, SslPolicyErrors.RemoteCertificateNotAvailable).Should().BeFalse();
        trust.IsTrusted(null, null, SslPolicyErrors.RemoteCertificateChainErrors).Should().BeFalse();
    }

    [Fact]
    public void A_name_mismatch_combined_with_chain_errors_is_refused_even_when_the_chain_is_listed()
    {
        using var ca = new TestCa();
        using var leaf = ca.IssueServer();

        Listing(ca).IsTrusted(leaf, null,
            SslPolicyErrors.RemoteCertificateChainErrors | SslPolicyErrors.RemoteCertificateNameMismatch).Should().BeFalse();
        Listing(ca).IsTrusted(leaf, null, SslPolicyErrors.RemoteCertificateChainErrors).Should().BeTrue();
    }

    [Fact]
    public async Task Extra_roots_widen_a_trust_without_changing_the_one_they_came_from()
    {
        using var hostCa = new TestCa("Host");
        using var providerCa = new TestCa("Provider");
        using var hostLeaf = hostCa.IssueServer();
        using var providerLeaf = providerCa.IssueServer();
        await using var hostServer = new LoopbackTlsServer(hostLeaf);
        await using var providerServer = new LoopbackTlsServer(providerLeaf);
        var hostOnly = Listing(hostCa);

        var both = hostOnly.WithRoots(providerCa.AsCollection());

        (await hostServer.ConnectAsync("localhost", both.ValidationCallback)).Should().BeTrue();
        (await providerServer.ConnectAsync("localhost", both.ValidationCallback)).Should().BeTrue();
        (await providerServer.ConnectAsync("localhost", hostOnly.ValidationCallback)).Should().BeFalse();
    }
}
