using AwesomeAssertions;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Plugins;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Xunit;

namespace Reeve.Infrastructure.Tests.Applications;

public sealed class MediaPlaneApplicationTests
{
    [Fact]
    public void The_media_plane_is_a_singleton_application_whose_media_port_alone_can_be_published()
    {
        var type = new ApplicationTypeCatalog("1.0.0").Find(MediaPlaneApplication.TypeId)!;

        type.Singleton.Should().BeTrue();
        var workload = type.Deployment.Workloads.Should().ContainSingle().Subject;
        workload.Id.Should().Be(MediaPlaneApplication.WorkloadId);
        workload.Network!.Ports.Where(port => port.External).Select(port => port.Name)
            .Should().BeEquivalentTo("media-udp", "media-tcp");
        workload.Network.Ports.Select(port => port.Port).Should().Contain(
            [MediaPlaneApplication.SignallingPort, MediaPlaneApplication.ControlPort, MediaPlaneApplication.RemuxPort]);
    }

    [Fact]
    public void Without_configuration_the_plane_runs_the_image_of_this_host_version()
    {
        var options = new ProductImageOptions();

        ApplicationProductImages.Apply(options);

        var entry = options.Get(ApplicationProductImages.MediaPlaneComponent)!;
        entry.Ref.Should().Be(ApplicationProductImages.MediaPlaneRef);
        entry.Tag.Should().Be(HostVersion.Current);
    }

    [Theory]
    [InlineData("lanHost", "192.0.2.10")]
    [InlineData("lanHost", "2001:db8::1")]
    [InlineData("publicHost", "cameras.example.org")]
    [InlineData("stunUrls", "stun:192.0.2.1:3478,stun:[2001:db8::1],stun:stun.example.org")]
    [InlineData("readTimeout", "10")]
    [InlineData("readTimeout", "16")]
    [InlineData("trackGatherTimeout", "60")]
    [InlineData("stunGatherTimeout", "1")]
    [InlineData("stunGatherTimeout", "6")]
    [InlineData("readTimeout", "")]
    [InlineData("encoder", "anything the manifest checks itself")]
    public void A_value_the_plane_can_use_is_accepted(string name, string value)
    {
        MediaPlaneParameterRules.Refusal(new Dictionary<string, string?> { [name] = value }).Should().BeNull();
    }

    [Theory]
    [InlineData("lanHost", "https://cameras.example.org", "not a bare host")]
    [InlineData("publicHost", "cameras.example.org:8189", "not a bare host")]
    [InlineData("publicHost", "[2001:db8::1]", "not a bare host")]
    [InlineData("lanHost", "a,b", "not a bare host")]
    [InlineData("stunUrls", "stun:192.0.2.1:3478, stun:192.0.2.2", "' stun:192.0.2.2'")]
    [InlineData("stunUrls", "turn:192.0.2.1", "stun:<host or IP>")]
    [InlineData("stunUrls", "stun:192.0.2.1:70000", "stun:<host or IP>")]
    [InlineData("readTimeout", "9", "from 10 to 16 seconds")]
    [InlineData("readTimeout", "17", "from 10 to 16 seconds")]
    [InlineData("readTimeout", "014", "not a whole number")]
    [InlineData("trackGatherTimeout", "2", "at least 10 seconds")]
    [InlineData("stunGatherTimeout", "7", "from 1 to 6 seconds")]
    [InlineData("stunGatherTimeout", "0", "from 1 to 6 seconds")]
    public void A_value_the_plane_cannot_use_is_refused_by_name(string name, string value, string reason)
    {
        var refusal = MediaPlaneParameterRules.Refusal(new Dictionary<string, string?> { [name] = value });

        refusal.Should().Contain($"'{name}'").And.Contain(reason);
    }

    [Theory]
    [InlineData("matter-bridge")]
    [InlineData(MediaPlaneApplication.TypeId)]
    public void No_application_runs_more_than_one_copy_of_a_workload(string typeId)
    {
        ApplicationParameterRules.Refusal(typeId, new Dictionary<string, string?> { ["workload.replicas"] = "2" })
            .Should().Contain("'workload.replicas'");
        ApplicationParameterRules.Refusal(typeId, new Dictionary<string, string?> { ["workload.replicas"] = "1" })
            .Should().BeNull();
        ApplicationParameterRules.Refusal(typeId, new Dictionary<string, string?> { ["workload.replicas"] = "" })
            .Should().BeNull();
    }

    [Fact]
    public void Only_the_media_plane_type_has_these_rules()
    {
        var values = new Dictionary<string, string?> { ["readTimeout"] = "99" };

        ApplicationParameterRules.Refusal("matter-bridge", values).Should().BeNull();
        ApplicationParameterRules.Refusal(MediaPlaneApplication.TypeId, values).Should().NotBeNull();
    }
}
