using AwesomeAssertions;
using Reeve.Application.Cameras.MediaPlane;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

public class ViewerNetworkClassifierTests
{
    [Fact]
    public void Matches_viewer_srflx_to_plane_srflx_as_home()
    {
        var result = ViewerNetworkClassifier.Classify(
            Sdp("1 udp 100 8.8.8.8 5000 typ srflx"),
            Sdp("1 udp 100 8.8.8.8 6000 typ srflx"));

        result.Should().Be(ViewerNetwork.Home);
    }

    [Fact]
    public void A_viewer_with_a_nonmatching_srflx_in_a_plane_address_family_is_outside()
    {
        var result = ViewerNetworkClassifier.Classify(
            Sdp("1 udp 100 1.1.1.1 5000 typ srflx"),
            Sdp("1 udp 100 8.8.8.8 6000 typ srflx"));

        result.Should().Be(ViewerNetwork.Outside);
    }

    [Fact]
    public void A_viewer_without_srflx_in_a_plane_family_is_unknown()
    {
        var result = ViewerNetworkClassifier.Classify(
            Sdp("1 udp 100 2001:4860:4860::8888 5000 typ srflx"),
            Sdp("1 udp 100 8.8.8.8 6000 typ srflx"));

        result.Should().Be(ViewerNetwork.Unknown);
    }

    [Fact]
    public void A_public_host_candidate_is_a_plane_address_for_classification()
    {
        var result = ViewerNetworkClassifier.Classify(
            Sdp("1 udp 100 8.8.4.4 5000 typ srflx"),
            Sdp("1 udp 100 8.8.8.8 6000 typ host"));

        result.Should().Be(ViewerNetwork.Outside);
    }

    [Fact]
    public void A_private_plane_host_is_not_a_public_plane_address()
    {
        var result = ViewerNetworkClassifier.Classify(
            Sdp("1 udp 100 8.8.4.4 5000 typ srflx"),
            Sdp("1 udp 100 192.168.1.10 6000 typ host"));

        result.Should().Be(ViewerNetwork.Unknown);
    }

    [Fact]
    public void A_carrier_grade_nat_plane_host_is_not_a_public_plane_address()
    {
        var result = ViewerNetworkClassifier.Classify(
            Sdp("1 udp 100 8.8.4.4 5000 typ srflx"),
            Sdp("1 udp 100 100.64.0.1 6000 typ host"));

        result.Should().Be(ViewerNetwork.Unknown);
    }

    [Fact]
    public void A_viewer_host_candidate_does_not_stand_in_for_a_viewer_srflx_candidate()
    {
        var result = ViewerNetworkClassifier.Classify(
            Sdp("1 udp 100 8.8.4.4 5000 typ host"),
            Sdp("1 udp 100 8.8.8.8 6000 typ srflx"));

        result.Should().Be(ViewerNetwork.Unknown);
    }

    private static string Sdp(string candidate) =>
        $"v=0\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\na=mid:0\r\na=candidate:{candidate}\r\n";
}
