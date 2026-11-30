using AwesomeAssertions;
using Reeve.Adapters.Protocol.Session;
using Reeve.Infrastructure.Workloads.Gateway;

namespace Reeve.Infrastructure.Tests.Plugins.Workloads;

public sealed class WorkloadHandshakeVerifierTests
{
    private static readonly Guid A = new("11111111-1111-1111-1111-111111111111");
    private static readonly Guid B = new("22222222-2222-2222-2222-222222222222");

    private static readonly ProtocolRange Protocol = new("1", "1");

    private static HelloFrame Hello(Guid instanceId, string appVersion = "1.0.0", string specHash = "abc123") =>
        new(instanceId.ToString(), appVersion, specHash, Protocol);

    [Fact]
    public void All_three_identities_agree_is_accepted()
    {
        var result = WorkloadHandshakeVerifier.VerifyBinding(A, A, Hello(A));

        result.IsAccepted.Should().BeTrue();
        result.Rejection.Should().Be(WorkloadHandshakeRejection.None);
    }

    [Fact]
    public void Hello_instance_differs_from_route_and_token_is_binding_mismatch()
    {
        var result = WorkloadHandshakeVerifier.VerifyBinding(routeInstanceId: A, tokenInstanceId: A, Hello(B));

        result.IsAccepted.Should().BeFalse();
        result.Rejection.Should().Be(WorkloadHandshakeRejection.InstanceBindingMismatch);
    }

    [Fact]
    public void Token_instance_differs_from_route_is_binding_mismatch()
    {
        var result = WorkloadHandshakeVerifier.VerifyBinding(routeInstanceId: A, tokenInstanceId: B, Hello(A));

        result.IsAccepted.Should().BeFalse();
        result.Rejection.Should().Be(WorkloadHandshakeRejection.InstanceBindingMismatch);
    }

    [Fact]
    public void Route_differs_from_token_and_hello_is_binding_mismatch()
    {
        var result = WorkloadHandshakeVerifier.VerifyBinding(routeInstanceId: A, tokenInstanceId: B, Hello(B));

        result.IsAccepted.Should().BeFalse();
        result.Rejection.Should().Be(WorkloadHandshakeRejection.InstanceBindingMismatch);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void Malformed_or_empty_hello_instance_is_missing_hello(string helloInstance)
    {
        var hello = new HelloFrame(helloInstance, "1.0.0", "abc123", Protocol);

        var result = WorkloadHandshakeVerifier.VerifyBinding(A, A, hello);

        result.IsAccepted.Should().BeFalse();
        result.Rejection.Should().Be(WorkloadHandshakeRejection.MissingHello);
    }

    [Fact]
    public void Empty_route_or_token_guid_is_binding_mismatch_not_accepted()
    {
        WorkloadHandshakeVerifier.VerifyBinding(Guid.Empty, A, Hello(A)).Rejection
            .Should().Be(WorkloadHandshakeRejection.InstanceBindingMismatch);
        WorkloadHandshakeVerifier.VerifyBinding(A, Guid.Empty, Hello(A)).Rejection
            .Should().Be(WorkloadHandshakeRejection.InstanceBindingMismatch);
    }

    [Fact]
    public void VerifyHello_accepts_a_well_formed_compatible_bound_hello()
    {
        WorkloadHandshakeVerifier.VerifyHello(A, A, Hello(A)).IsAccepted.Should().BeTrue();
    }

    [Fact]
    public void VerifyHello_never_throws_on_a_null_frame_it_is_malformed_hello()
    {
        WorkloadHandshakeResult result = default;
        var act = () => result = WorkloadHandshakeVerifier.VerifyHello(A, A, null);

        act.Should().NotThrow();
        result.Rejection.Should().Be(WorkloadHandshakeRejection.MalformedHello);
    }

    [Fact]
    public void VerifyHello_rejects_a_hello_with_a_null_protocol_as_malformed()
    {
        var hello = new HelloFrame(A.ToString(), "1.0.0", "abc123", Protocol: null!);

        WorkloadHandshakeVerifier.VerifyHello(A, A, hello).Rejection
            .Should().Be(WorkloadHandshakeRejection.MalformedHello);
    }

    [Theory]
    [InlineData("", "1.0.0", "abc")]
    [InlineData("1", "", "abc")]
    [InlineData("1", "1.0.0", "")]
    public void VerifyHello_rejects_missing_required_fields(string protoVer, string appVersion, string specHash)
    {
        var hello = new HelloFrame(A.ToString(), appVersion, specHash, new ProtocolRange(protoVer, protoVer == "" ? "" : "1"));

        WorkloadHandshakeVerifier.VerifyHello(A, A, hello).Rejection
            .Should().Be(WorkloadHandshakeRejection.MalformedHello);
    }

    [Fact]
    public void VerifyHello_rejects_a_binding_mismatch()
    {
        WorkloadHandshakeVerifier.VerifyHello(routeInstanceId: A, tokenInstanceId: A, Hello(B)).Rejection
            .Should().Be(WorkloadHandshakeRejection.InstanceBindingMismatch);
    }

    [Fact]
    public void VerifyHello_rejects_an_incompatible_protocol_range()
    {
        var hello = new HelloFrame(A.ToString(), "1.0.0", "abc123", new ProtocolRange("2", "2"));

        WorkloadHandshakeVerifier.VerifyHello(A, A, hello).Rejection
            .Should().Be(WorkloadHandshakeRejection.ProtocolIncompatible);
    }
}
