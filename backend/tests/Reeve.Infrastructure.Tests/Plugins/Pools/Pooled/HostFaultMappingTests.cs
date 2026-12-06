using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class HostFaultMappingTests
{
    [Fact]
    public void A_permission_denial_maps_to_permission_denied_with_the_permission()
    {
        var original = new PluginPermissionDeniedException("devices.read");

        var mapped = HostFaultMapping.ToCallException(original);

        mapped.Code.Should().Be(HostFaultCodes.PermissionDenied);
        mapped.Message.Should().Be(original.Message);
        mapped.Data.Should().Equal(new Dictionary<string, string> { [HostFaultData.Permission] = "devices.read" });
    }

    [Fact]
    public void A_cryptographic_failure_maps_to_cryptography_failed_with_its_message_and_no_data()
    {
        var mapped = HostFaultMapping.ToCallException(new System.Security.Cryptography.CryptographicException("The key ring was lost."));

        mapped.Code.Should().Be(HostFaultCodes.CryptographyFailed);
        mapped.Message.Should().Be("The key ring was lost.");
        mapped.Data.Should().BeEmpty();
    }

    [Fact]
    public void A_permission_denial_carries_no_detail_text()
    {
        var mapped = HostFaultMapping.ToCallException(new PluginPermissionDeniedException("devices.read", "device 4711 is out of scope"));

        mapped.Data.Keys.Should().Equal(HostFaultData.Permission);
        mapped.Data.Values.Should().NotContain(value => value.Contains("4711"));
    }

    [Fact]
    public void A_peer_that_is_not_available_maps_with_its_type_id()
    {
        var original = new PeerPluginNotAvailableException("acme.peer");

        var mapped = HostFaultMapping.ToCallException(original);

        mapped.Code.Should().Be(HostFaultCodes.PeerNotAvailable);
        mapped.Message.Should().Be(original.Message);
        mapped.Data.Should().Equal(new Dictionary<string, string> { [HostFaultData.PluginTypeId] = "acme.peer" });
    }

    [Fact]
    public void A_peer_that_is_not_available_maps_its_detail_when_it_has_one()
    {
        var original = new PeerPluginNotAvailableException("acme.peer", "No instance is running.");

        var mapped = HostFaultMapping.ToCallException(original);

        mapped.Code.Should().Be(HostFaultCodes.PeerNotAvailable);
        mapped.Data.Should().Equal(new Dictionary<string, string>
        {
            [HostFaultData.PluginTypeId] = "acme.peer",
            [HostFaultData.Detail] = "No instance is running.",
        });
    }

    [Fact]
    public void An_ambiguous_peer_maps_with_its_type_id_and_match_count()
    {
        var original = new PeerPluginAmbiguousException("acme.peer", 3);

        var mapped = HostFaultMapping.ToCallException(original);

        mapped.Code.Should().Be(HostFaultCodes.PeerAmbiguous);
        mapped.Message.Should().Be(original.Message);
        mapped.Data.Should().Equal(new Dictionary<string, string>
        {
            [HostFaultData.PluginTypeId] = "acme.peer",
            [HostFaultData.MatchCount] = "3",
        });
    }

    [Fact]
    public void A_failed_peer_call_maps_to_peer_failed_with_its_message_and_no_data()
    {
        var mapped = HostFaultMapping.ToCallException(new PeerInvokeException("The call depth limit was exceeded."));

        mapped.Code.Should().Be(HostFaultCodes.PeerFailed);
        mapped.Message.Should().Be("The call depth limit was exceeded.");
        mapped.Data.Should().BeEmpty();
    }

    [Fact]
    public void An_argument_exception_maps_to_argument_invalid()
    {
        var original = new ArgumentException("The value is wrong.", "value");

        var mapped = HostFaultMapping.ToCallException(original);

        mapped.Code.Should().Be(HostFaultCodes.ArgumentInvalid);
        mapped.Message.Should().Be(original.Message);
        mapped.Data.Should().BeEmpty();
    }

    [Fact]
    public void A_type_derived_from_argument_exception_maps_to_argument_invalid()
    {
        var mapped = HostFaultMapping.ToCallException(new ArgumentNullException("value"));

        mapped.Code.Should().Be(HostFaultCodes.ArgumentInvalid);
    }

    [Fact]
    public void A_not_supported_exception_maps_to_not_supported()
    {
        var mapped = HostFaultMapping.ToCallException(new NotSupportedException("Not here."));

        mapped.Code.Should().Be(HostFaultCodes.NotSupported);
        mapped.Message.Should().Be("Not here.");
        mapped.Data.Should().BeEmpty();
    }

    [Fact]
    public void A_type_derived_from_not_supported_exception_is_a_host_failure()
    {
        var mapped = HostFaultMapping.ToCallException(new PlatformNotSupportedException("Not on this platform."));

        mapped.Code.Should().Be(HostFaultCodes.HostFailed);
        mapped.Message.Should().Be("PlatformNotSupportedException: Not on this platform.");
    }

    [Fact]
    public void An_invalid_operation_maps_to_invalid_operation()
    {
        var mapped = HostFaultMapping.ToCallException(new InvalidOperationException("Not now."));

        mapped.Code.Should().Be(HostFaultCodes.InvalidOperation);
        mapped.Message.Should().Be("Not now.");
        mapped.Data.Should().BeEmpty();
    }

    [Fact]
    public void A_type_derived_from_invalid_operation_is_a_host_failure()
    {
        var mapped = HostFaultMapping.ToCallException(new ObjectDisposedException("registry"));

        mapped.Code.Should().Be(HostFaultCodes.HostFailed);
        mapped.Message.Should().StartWith("ObjectDisposedException: ");
    }

    [Fact]
    public void A_pool_call_exception_passes_with_its_code_and_data()
    {
        var original = new PoolCallException("some_code", "Some message.", new Dictionary<string, string> { ["key"] = "value" });

        var mapped = HostFaultMapping.ToCallException(original);

        mapped.Should().BeSameAs(original);
        mapped.Code.Should().Be("some_code");
        mapped.Data.Should().Equal(new Dictionary<string, string> { ["key"] = "value" });
    }

    [Fact]
    public void Any_other_exception_is_a_host_failure_with_its_type_and_message_and_no_more()
    {
        var original = new IOException("The disk is gone.", new InvalidOperationException("inner secret"));

        var mapped = HostFaultMapping.ToCallException(original);

        mapped.Code.Should().Be(HostFaultCodes.HostFailed);
        mapped.Message.Should().Be("IOException: The disk is gone.");
        mapped.Data.Should().BeEmpty();
        mapped.ToString().Should().NotContain("inner secret");
    }
}
