using AwesomeAssertions;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Plugins;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Xunit;

namespace Reeve.Infrastructure.Tests.Applications;

public sealed class ApplicationProductImagesTests
{
    [Fact]
    public void Without_configuration_the_bridge_runs_the_image_of_this_host_version()
    {
        var options = new ProductImageOptions();

        ApplicationProductImages.Apply(options);

        var entry = options.Get("matter-bridge")!;
        entry.Ref.Should().Be(ApplicationProductImages.MatterBridgeRef);
        entry.Tag.Should().Be(HostVersion.Current);
        entry.Digest.Should().BeNull();
    }

    [Fact]
    public void A_configured_mirror_and_digest_are_kept()
    {
        var options = new ProductImageOptions();
        options.Components["matter-bridge"] = new ProductImageEntry { Ref = "mirror.example/bridge", Digest = "sha256:abc" };

        ApplicationProductImages.Apply(options);

        var entry = options.Get("matter-bridge")!;
        entry.Ref.Should().Be("mirror.example/bridge");
        entry.Digest.Should().Be("sha256:abc");
        entry.Tag.Should().BeNull();
    }
}
