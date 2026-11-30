using AwesomeAssertions;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

public class MediaPlaneSourceTests
{
    [Fact]
    public void A_host_served_ingest_carries_its_credential_in_the_url()
    {
        var source = new MediaPlaneSource(
            new Uri("whep://reeve-backend:8080/api/camera-plane/ingest/abc"),
            "reeve-abc",
            "p@ss word/x");

        source.ToPullAddress().ToString()
            .Should().Be("whep://reeve-abc:p%40ss%20word%2Fx@reeve-backend:8080/api/camera-plane/ingest/abc");
    }

    [Fact]
    public void An_ingest_with_no_credential_is_the_address_itself()
    {
        var address = new Uri("whep://reeve-backend:8080/api/camera-plane/ingest/abc");

        new MediaPlaneSource(address).ToPullAddress().Should().Be(address);
    }
}
