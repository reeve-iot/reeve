using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Plugins.Mqtt;

public sealed class MqttBrokerCaFileTrustTests
{
    [Fact]
    public async Task A_leaf_issued_by_the_ca_file_root_is_accepted()
    {
        using var root = new TestCa("Broker root");
        using var leaf = root.IssueServer();
        await using var broker = new LoopbackTlsServer(leaf);

        (await ConnectsWithCaFile(broker, root)).Should().BeTrue();
    }

    [Fact]
    public async Task An_intermediate_the_broker_presents_completes_the_chain_to_the_ca_file_root()
    {
        using var root = new TestCa("Broker root");
        using var intermediate = root.Intermediate("Broker intermediate");
        using var leaf = intermediate.IssueServer();
        await using var broker = new LoopbackTlsServer(leaf, intermediate.Certificate);

        (await ConnectsWithCaFile(broker, root)).Should().BeTrue();
    }

    [Fact]
    public async Task A_leaf_whose_intermediate_is_neither_presented_nor_in_the_ca_file_is_refused()
    {
        using var root = new TestCa("Broker root");
        using var intermediate = root.Intermediate("Broker intermediate");
        using var leaf = intermediate.IssueServer();
        await using var broker = new LoopbackTlsServer(leaf);

        (await ConnectsWithCaFile(broker, root)).Should().BeFalse();
    }

    [Fact]
    public async Task A_presented_intermediate_of_another_root_is_refused()
    {
        using var root = new TestCa("Broker root");
        using var otherRoot = new TestCa("Other root");
        using var otherIntermediate = otherRoot.Intermediate("Other intermediate");
        using var leaf = otherIntermediate.IssueServer();
        await using var broker = new LoopbackTlsServer(leaf, otherIntermediate.Certificate);

        (await ConnectsWithCaFile(broker, root)).Should().BeFalse();
    }

    [Fact]
    public void A_presented_chain_that_reaches_the_ca_file_root_is_accepted()
    {
        using var root = new TestCa("Broker root");
        using var intermediate = root.Intermediate("Broker intermediate");
        using var leaf = intermediate.IssueServer();
        using var presented = PresentedChain(leaf, root, intermediate);

        MqttConnection.ValidatesAgainstCa(leaf, presented, SslPolicyErrors.RemoteCertificateChainErrors, root.Certificate)
            .Should().BeTrue();
    }

    [Fact]
    public void A_root_in_the_presented_chain_does_not_become_a_trust_anchor()
    {
        using var root = new TestCa("Broker root");
        using var otherRoot = new TestCa("Other root");
        using var otherIntermediate = otherRoot.Intermediate("Other intermediate");
        using var leaf = otherIntermediate.IssueServer();
        using var presented = PresentedChain(leaf, otherRoot, otherIntermediate);

        MqttConnection.ValidatesAgainstCa(leaf, presented, SslPolicyErrors.RemoteCertificateChainErrors, root.Certificate)
            .Should().BeFalse();
    }

    [Fact]
    public async Task A_presented_chain_to_the_ca_file_root_does_not_rescue_a_host_name_mismatch()
    {
        using var root = new TestCa("Broker root");
        using var intermediate = root.Intermediate("Broker intermediate");
        using var leaf = intermediate.IssueServer();
        await using var broker = new LoopbackTlsServer(leaf, intermediate.Certificate);

        (await ConnectsWithCaFile(broker, root, "broker.invalid")).Should().BeFalse();
    }

    private static X509Chain PresentedChain(X509Certificate2 leaf, TestCa root, TestCa intermediate)
    {
        var presented = new X509Chain();
        presented.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        presented.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        presented.ChainPolicy.CustomTrustStore.Add(root.Certificate);
        presented.ChainPolicy.ExtraStore.Add(intermediate.Certificate);
        presented.ChainPolicy.ExtraStore.Add(root.Certificate);
        presented.Build(leaf).Should().BeTrue("the presented chain must itself carry the root up to which it leads");
        return presented;
    }

    private static Task<bool> ConnectsWithCaFile(LoopbackTlsServer broker, TestCa caFile, string targetHost = "localhost") =>
        broker.ConnectAsync(targetHost, (_, certificate, chain, errors) =>
            MqttConnection.ValidatesAgainstCa(certificate, chain, errors, caFile.Certificate));
}
