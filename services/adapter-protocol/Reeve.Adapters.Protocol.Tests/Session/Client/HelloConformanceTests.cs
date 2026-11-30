using AwesomeAssertions;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Protocol.MockGateway;
using Xunit;

namespace Reeve.Adapters.Protocol.Tests.Session.Client;

public class HelloConformanceTests
{
    private static HelloFrame ValidHello(string? instanceId = null) => new(
        InstanceId: instanceId ?? Guid.NewGuid().ToString(),
        AppVersion: "2.1.2",
        SpecHash: "sha256:abc",
        Protocol: new ProtocolRange("1", "1"),
        ApiSchema: "canonical-v3");

    [Fact]
    public void WellFormedHello_IsValid()
    {
        HelloConformance.Verify(ValidHello()).IsValid.Should().BeTrue();
    }

    [Fact]
    public void ApiSchema_IsOptional()
    {
        var hello = ValidHello() with { ApiSchema = null };
        HelloConformance.Verify(hello).IsValid.Should().BeTrue();
    }

    [Fact]
    public void MissingSpecHash_IsRejected()
    {
        var hello = ValidHello() with { SpecHash = "" };
        var result = HelloConformance.Verify(hello);
        result.IsValid.Should().BeFalse();
        result.Error.Should().Be(HelloConformanceError.MissingSpecHash);
    }

    [Fact]
    public void MissingAppVersion_IsRejected()
    {
        var hello = ValidHello() with { AppVersion = "  " };
        HelloConformance.Verify(hello).Error.Should().Be(HelloConformanceError.MissingAppVersion);
    }

    [Fact]
    public void NonGuidInstanceId_IsRejected()
    {
        var hello = ValidHello("not-a-guid");
        HelloConformance.Verify(hello).Error.Should().Be(HelloConformanceError.InstanceIdNotAGuid);
    }

    [Fact]
    public void InstanceIdMismatch_AgainstExpected_IsRejected()
    {
        var hello = ValidHello();
        var somethingElse = Guid.NewGuid();
        HelloConformance.Verify(hello, expectedInstanceId: somethingElse).Error
            .Should().Be(HelloConformanceError.InstanceIdMismatch);
    }

    [Fact]
    public void ProtocolWithBlankVersion_IsRejected()
    {
        var hello = ValidHello() with { Protocol = new ProtocolRange("", "1") };
        HelloConformance.Verify(hello).Error.Should().Be(HelloConformanceError.MissingProtocolVersion);
    }
}
