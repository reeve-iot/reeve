using AwesomeAssertions;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.PluginAbstractions.Cameras;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

public class SdpCandidateSpliceTests
{
    private const string Answer =
        "v=0\r\no=- 0 0 IN IP4 0.0.0.0\r\ns=-\r\nt=0 0\r\na=group:BUNDLE 0 1\r\n"
        + "m=video 9 UDP/TLS/RTP/SAVPF 96\r\nc=IN IP4 0.0.0.0\r\na=mid:0\r\na=sendonly\r\n"
        + "m=audio 0 UDP/TLS/RTP/SAVPF 111\r\nc=IN IP4 0.0.0.0\r\na=mid:1\r\na=inactive\r\n";

    private static CameraSignal Candidate(string candidate, string? mid = null, int? index = null) =>
        new(CameraSignalKind.Candidate, Candidate: candidate, SdpMid: mid, SdpMLineIndex: index);

    private static string[] SectionOf(string sdp, string mid)
    {
        var sections = sdp.Split("\r\nm=").Select(s => s.Split("\r\n")).ToArray();
        return sections.First(s => s.Any(l => l == $"a=mid:{mid}"));
    }

    [Fact]
    public void An_answer_with_nothing_to_add_comes_back_unchanged()
    {
        SdpCandidateSplice.Merge(Answer, []).Should().Be(Answer);
    }

    [Fact]
    public void A_candidate_lands_in_the_section_its_mid_names()
    {
        var spliced = SdpCandidateSplice.Merge(
            Answer, [Candidate("candidate:1 1 udp 2130706431 192.0.2.7 41000 typ host", mid: "1")]);

        SectionOf(spliced, "1").Should().Contain("a=candidate:1 1 udp 2130706431 192.0.2.7 41000 typ host");
        SectionOf(spliced, "0").Should().NotContain(l => l.StartsWith("a=candidate:", StringComparison.Ordinal));
    }

    [Fact]
    public void A_candidate_with_only_an_index_lands_in_that_section()
    {
        var spliced = SdpCandidateSplice.Merge(
            Answer, [Candidate("candidate:1 1 udp 2130706431 192.0.2.7 41000 typ host", index: 1)]);

        SectionOf(spliced, "1").Should().Contain(l => l.StartsWith("a=candidate:", StringComparison.Ordinal));
    }

    [Fact]
    public void A_candidate_that_names_no_section_lands_in_the_first_one()
    {
        var spliced = SdpCandidateSplice.Merge(
            Answer, [Candidate("candidate:1 1 udp 2130706431 192.0.2.7 41000 typ host")]);

        SectionOf(spliced, "0").Should().Contain(l => l.StartsWith("a=candidate:", StringComparison.Ordinal));
    }

    [Fact]
    public void A_candidate_naming_a_section_the_answer_does_not_have_is_still_carried()
    {
        var spliced = SdpCandidateSplice.Merge(
            Answer, [Candidate("candidate:1 1 udp 2130706431 192.0.2.7 41000 typ host", mid: "9")]);

        spliced.Should().Contain("a=candidate:1 1 udp 2130706431 192.0.2.7 41000 typ host");
    }

    [Theory]
    [InlineData("candidate:1 1 udp 2130706431 192.0.2.7 41000 typ host")]
    [InlineData("a=candidate:1 1 udp 2130706431 192.0.2.7 41000 typ host")]
    public void A_candidate_becomes_one_attribute_line_however_the_camera_spelled_it(string candidate)
    {
        var spliced = SdpCandidateSplice.Merge(Answer, [Candidate(candidate, mid: "0")]);

        spliced.Should().NotContain("a=a=candidate");
        SectionOf(spliced, "0").Count(l => l.StartsWith("a=candidate:", StringComparison.Ordinal)).Should().Be(1);
    }

    [Fact]
    public void An_empty_candidate_adds_no_line()
    {
        SdpCandidateSplice.Merge(Answer, [Candidate("  ", mid: "0")]).Should().Be(Answer);
    }

    [Fact]
    public void The_answers_own_line_endings_survive()
    {
        var spliced = SdpCandidateSplice.Merge(
            Answer, [Candidate("candidate:1 1 udp 2130706431 192.0.2.7 41000 typ host", mid: "0")]);

        spliced.Replace("\r\n", string.Empty).Should().NotContain("\n");
        spliced.Should().EndWith("\r\n");
    }

    [Fact]
    public void Nothing_is_added_above_the_first_media_section()
    {
        var spliced = SdpCandidateSplice.Merge(
            Answer, [Candidate("candidate:1 1 udp 2130706431 192.0.2.7 41000 typ host", mid: "0")]);

        spliced.Split("\r\nm=")[0].Should().Be("v=0\r\no=- 0 0 IN IP4 0.0.0.0\r\ns=-\r\nt=0 0\r\na=group:BUNDLE 0 1");
    }

    [Fact]
    public void An_answer_with_no_media_section_is_left_alone()
    {
        const string sessionOnly = "v=0\r\no=- 0 0 IN IP4 0.0.0.0\r\ns=-\r\nt=0 0\r\n";

        SdpCandidateSplice.Merge(sessionOnly, [Candidate("candidate:1 1 udp 1 192.0.2.7 41000 typ host")])
            .Should().Be(sessionOnly);
    }
}
