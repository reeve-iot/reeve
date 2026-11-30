using System.Net;
using AwesomeAssertions;
using Reeve.Infrastructure.Security;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class SsrfBlockedExceptionTests
{
    [Fact]
    public void Structured_ctor_carries_reason_host_port_and_resolved_ip()
    {
        var ip = IPAddress.Parse("169.254.169.254");

        var ex = new SsrfBlockedException(
            SsrfBlockReason.BlockedPrivateIp,
            host: "metadata.internal",
            port: 8080,
            resolvedIp: ip,
            message: "blocked");

        ex.Reason.Should().Be(SsrfBlockReason.BlockedPrivateIp);
        ex.Host.Should().Be("metadata.internal");
        ex.Port.Should().Be(8080);
        ex.ResolvedIp.Should().Be(ip);
        ex.Message.Should().Be("blocked");
    }

    [Fact]
    public void Message_ctor_leaves_the_host_empty()
    {
        var ex = new SsrfBlockedException("scheme not allowed");

        ex.Message.Should().Be("scheme not allowed");
        ex.Host.Should().BeEmpty();
        ex.Port.Should().BeNull();
        ex.ResolvedIp.Should().BeNull();
    }
}
